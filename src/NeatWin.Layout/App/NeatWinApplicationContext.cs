using System.Windows.Threading;
using static NeatWin.App.LayoutStrings;
using System.Diagnostics;
using NeatWin.Reference;
using NeatWin.Recording;
using NeatWin.Core;
using NeatWin.Windows;

namespace NeatWin.App;

internal sealed class NeatWinApplicationContext : IDisposable
{
    private readonly WindowManager _windowManager = new();
    private readonly VisibilityAnalyzer _visibilityAnalyzer = new();
    private readonly SettingsStore _settingsStore;
    private readonly CancellationToken _stopping;
    private readonly BrowserObservations _browser;
    private readonly BrowserVideoBlackBarDetector _videoBlackBarDetector;
    private readonly Dispatcher _dispatch = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _manualArrangeTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly DispatcherTimer _placementShadowTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(PlacementShadowReplay.IntervalMs) };
    private readonly DispatcherTimer _browserTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(425) };
    private int _savedTimingRevision;
    private LayoutScheduleEvent? _manualRetry;
    private LayerReturnObservation? _lastLayerPlacement;
    private readonly SolverFeedbackSession _solverFeedback = new();
    private readonly PlacementShadowReplay _placementShadow = new();
    private PlacementShadowReplay.Example[]? _placementShadowBatch;
    private int _placementShadowEpoch;
    private readonly Action<string> _report;
    private readonly Action<bool>? _undoChanged;
    private readonly Action<RecorderStatus>? _recorderChanged;
    private readonly ReversibleVerticalFillManager _verticalFillManager;
    private readonly AutoTidyManager _autoTidyManager;
    private readonly RecorderSession _recorder;
    private readonly WindowBehaviorMonitor _behaviorMonitor;
    private bool _useImportedPlacement;
    private TidyOptions _tidyOptions;
    private SmartBehaviorOptions _smartBehaviorOptions;
    private readonly IntentReferenceStore _referenceStore;
    private bool _undoReclaim;
    private string? _undoRequest;
    private IReadOnlyList<TidyMove> _undoPlan = [];
    private IReadOnlyList<WindowLayerOrder> _undoLayers = [];
    private readonly LayoutRunJournal _journal;
    private bool _placementRetryPending;
    private CompiledLayoutRules? _lastRules;
    private LayoutFocus? _lastFocus;
    private WorkingPairRule[] _lastPairs = [];
    private WindowSizeFloor[] _lastFloors = [];
    private PlacementPreference[] _lastPlacements = [];
    private TaskWindowHint[] _lastLiveHints = [];
    private readonly TaskLayoutSession _taskSession = new();
    private readonly GesturePreviewCache _gesturePreview = new();
    private readonly PointerApproach _pointerApproach = new();
    private readonly MouseStroke _mouseStroke = new();
    private (IReadOnlyList<WindowSnapshot> Desktop, long? Tick) _pointerDesktop = ([], null);
    private WindowSnapshot? _mouseOrigin;
    private (long Tick, MouseMotionFeatures Features)? _settledMotion;
    private bool _useTimingPersonalization;
    // 旧 human-factors.json 只留给旧版本。实时布局不再从隐藏开关恢复出屏上限或观看距离。
    private static readonly TaskLayoutProfile LayoutDefaults = new(AdaptiveEdges: true);
    private readonly ReturnMemory _returnMemory = new();
    private readonly CompanionReturn _companionReturn = new();
    private AutomaticLayoutMode _automaticMode;
    private readonly WorkspaceAutoTidyMonitor _workspaceMonitor;
    private readonly TaskSurfaces _surfaces;
    private CompiledLayoutRules _surfaceRuleSource;
    private bool _tidyRunning, _warmupStarted;
    private readonly ForegroundHistory _focus;

    internal NeatWinApplicationContext(string directory, Action<string> report, Action<RecorderStatus>? recorderChanged,
        Action<bool>? undoChanged, CancellationToken stopping, ForegroundHistory? focus = null,
        Action<LayoutRunObservation>? snapshotObserver = null, Action<string, GestureEvent>? gestureObserver = null,
        Func<bool>? snapshotWantsGestures = null, Func<nint, uint, long, string, bool>? keepRunning = null,
        Action<SurfaceEvent>? surfaceObserver = null, Func<bool>? snapshotWantsSurfaces = null,
        Action<DesktopInteraction>? interactionObserver = null, Action<SolverFeedback>? feedbackObserver = null,
        Action<LayoutDiagnostic>? diagnosticObserver = null)
    {
        _stopping = stopping;
        _focus = focus ?? new();
        _report = report;
        _undoChanged = undoChanged;
        _recorderChanged = recorderChanged;
        _browser = new(directory);
        _videoBlackBarDetector = new(_browser.PageKey, _browser.PlayerViewport);
        _settingsStore = new SettingsStore(Path.Combine(directory, "settings.json"));
        _referenceStore = new IntentReferenceStore(Path.Combine(directory, "Recorder"));
        _useTimingPersonalization = _referenceStore.Enabled;
        _referenceStore.BeginSession();
        _tidyOptions = _settingsStore.LoadTidyOptions();
        _smartBehaviorOptions = _settingsStore.LoadSmartBehaviorOptions();
        _autoTidyManager = new AutoTidyManager();
        _verticalFillManager = new(_autoTidyManager, handle => _lastLiveHints.Any(h => h.Handle == handle && h.TextFocus));
        _recorder = new RecorderSession(_referenceStore, _settingsStore.RecordingEnabled) {
            VisualSampling = _settingsStore.VisualSampling, GestureObserver = gestureObserver, SnapshotWantsGestures = snapshotWantsGestures,
            InteractionObserver = interactionObserver, SurfaceObserver = surfaceObserver, SnapshotWantsSurfaces = snapshotWantsSurfaces,
            ReadPlacementFocus = (windows, tick) => _focus.Resolve(windows, tick)
        };
        _recorder.WindowRetired = handle =>
        {
            if (_placementShadowBatch?.Any(example => example.Scope.Includes(handle)) == true) _placementShadowEpoch++;
            if (_lastLayerPlacement?.ChangedGroups.Any(g => g.Handles.Contains(handle)) == true) _lastLayerPlacement = null;
            _journal?.ObserveFollowup("window-retired", handle);
            _solverFeedback.Retire(handle);
            _placementShadow.Retire(handle);
            _taskSession.Retire(handle);
            _verticalFillManager.Retire(handle);
        };
        _journal = new LayoutRunJournal(_windowManager.Capture, _referenceStore, _recorder, snapshotObserver, diagnosticObserver);
        _behaviorMonitor = new(_windowManager, _referenceStore, _settingsStore, _recorder,
            () => _stopping.IsCancellationRequested || _tidyRunning || NativeWindowActivity.PointerBusy, _focus, keepRunning,
            () => AutomaticLayoutPolicy.AllowsAutomaticDismissal(_automaticMode),
            (stage, detail) => _journal.Note(stage, detail: detail));
        _useImportedPlacement = _settingsStore.UseImportedPlacement;
        _surfaceRuleSource = _referenceStore.Rules.Read();
        _pointerApproach.Profile = _useImportedPlacement ? _surfaceRuleSource.Mouse : null;
        _surfaces = new TaskSurfaces { CaptureOverlay = _recorder.CaptureOverlay, IgnoreVisit = _focus.IgnoreLocalVisit, Role = w => _recorder.SemanticRole(w, default), ChatPurpose = NativeWindowActivity.ChatSurface, AppKey = w => _useImportedPlacement && _surfaceRuleSource.SurfaceRules is { Length: > 0 }
                ? _recorder.RuleAppKey(w, _surfaceRuleSource) : _recorder.TryReadAppKey(w),
            ParentProcessId = WindowManager.ResolveParentProcessId,
            Rules = () => _useImportedPlacement ? _surfaceRuleSource.SurfaceRules : null,
            ReadContextPress = () => _recorder.InputHistory.ContextAt(Environment.TickCount64),
            JustClicked = w => _focus.RecentlyClicked(w, Environment.TickCount64), Changed = _recorder.SurfaceChanged,
            ResetObserved = _recorder.ResetSurfaceObservations };
        _recorder.IsLocalSurface = w => _surfaces.IsLocal(w) || _recorder.CaptureOverlay(w);
        _workspaceMonitor = new WorkspaceAutoTidyMonitor(fresh => fresh ? _windowManager.Capture() : _windowManager.CaptureCoalesced(),
            () => _tidyRunning || _autoTidyManager.IsGestureInProgress, _focus, _surfaces, _recorder.WorkspaceChanged, () => _useTimingPersonalization, _journal.Schedule,
            sample => _journal.Note("timing-sample", detail: sample, tick: sample.Ended));
        _workspaceMonitor.DesktopSwitched += ClearPointerApproach;
        _workspaceMonitor.DesktopSwitched += _returnMemory.Clear;
        _workspaceMonitor.DesktopSwitched += _companionReturn.Clear;
        _workspaceMonitor.DesktopSwitched += _verticalFillManager.Clear;
        _workspaceMonitor.ReadMousePhase = (tick, desk) =>
            ReadMouseMotion(tick, desk)?.Evaluate(_pointerApproach.Profile);
        _workspaceMonitor.ForegroundObserved += (handle, tick) => _journal.ObserveFollowup("focus", handle, tick: tick);
        _workspaceMonitor.Timing.Restore(_referenceStore.ReadTiming());
        _savedTimingRevision = _workspaceMonitor.Timing.Revision;
        _autoTidyManager.PointerObserved += _recorder.PointerObserved;
        _autoTidyManager.PointerSampled += (point, tick) =>
        {
            bool started = _mouseStroke.Started;
            _mouseStroke.Observe(point, tick);
            if (started || _mouseStroke.First is not { } first) return;
            _settledMotion = null;
            _pointerDesktop = PointerDesktop();
            var source = PointerAim.Hit(_pointerDesktop.Desktop, first.Point);
            _mouseOrigin = source?.IsForeground == true ? source : null;
        };
        _autoTidyManager.PointerMoved += (point, tick) =>
        {
            var desktop = _workspaceMonitor.ObservedDesktop;
            if (_recorder.TracksPointerStrokes)
            {
                _pointerDesktop = PointerDesktop();
                if (!AutomaticLayoutPolicy.UsesMouseTiming(_automaticMode))
                    desktop = _pointerDesktop.Desktop;
            }
            // 仅录制也需要同一份接近证据。几何提交仍由自动档位授权。
            _pointerApproach.Update(point, tick, desktop);
        };
        _autoTidyManager.PointerApproachReset += ClearPointerApproach;
        _autoTidyManager.PointerSettled += tick =>
        {
            var observed = ReadMouseMotion(tick, _pointerDesktop.Desktop);
            _recorder.RecordPointerSettled(_mouseStroke, tick, _pointerDesktop.Desktop, _pointerDesktop.Tick, _mouseOrigin, observed);
            if (observed is { } features) _settledMotion = (tick, features);
            _mouseStroke.Complete();
            _pointerApproach.Clear();
            _mouseOrigin = null;
        };
        _autoTidyManager.PointerPressed += (window, pid, point, tick) =>
        {
            if (_referenceStore.Enabled && _pointerDesktop.Tick is long sample && tick - sample is >= 0 and <= 300 &&
                PointerAim.Hit(_pointerDesktop.Desktop, point) is { } target && target.Handle == window && target.ProcessId == pid)
                _returnMemory.Click(target, _recorder.Identity.Id(target), point, tick);
            var aim = _pointerApproach.BeforePress(tick, out var issued);
            _recorder.RecordPointerPrediction(aim, window, pid, point, tick, issued,
                _mouseStroke, _pointerDesktop.Desktop, _pointerDesktop.Tick, _mouseOrigin,
                ReadMouseMotion(tick, _pointerDesktop.Desktop, beforePress: true));
            if (AutomaticLayoutPolicy.UsesMouseTiming(_automaticMode))
                _workspaceMonitor.InputResumed(tick);
        };
        _autoTidyManager.TaskInput += (target, pid, now, click, clientHandoffClick) =>
        {
            // 点击和滚动可以更新任务关系。桌面几何只由独立的空间变化或松手调度，持续操作同一窗口不能再次授权搬动它。
            _focus.Interact(target, pid, now, click, clientHandoffClick);
            _workspaceMonitor.Timing.Interact(target, now);
            _recorder.RecordPointer(target, pid);
            _journal.ObserveFollowup(click ? "click" : "scroll", target, new { ProcessId = pid }, now);
        };
        _autoTidyManager.ClipboardChanged += (source, pid, seq, now) =>
        {
            _focus.ClipboardChanged(source, pid, now);
            _recorder.RecordHandoffSignal("clipboard-change", source, pid, now, $"seq={seq}");
        };
        _autoTidyManager.CrossWindowGesture += (source, pid, target, targetPid, point, now) =>
        {
            _focus.CrossWindowGesture(source, pid, target, targetPid, now);
            _recorder.RecordHandoffSignal("cross-window-gesture", target, targetPid, now, $"from=0x{source:X};pid={pid}", point);
        };
        _autoTidyManager.KeyboardObserved += _recorder.KeyboardObserved;
        _autoTidyManager.KeyboardObservationReset += _recorder.InputHistory.ResetKeyboardInput;
        _manualArrangeTimer.Tick += OnManualArrangeTick;
        _placementShadowTimer.Tick += OnPlacementShadowTick;
        _placementShadowTimer.Start();
        _browserTimer.Tick += OnBrowserTick;
        _browserTimer.Start();
        _autoTidyManager.GestureStarted += handle =>
        {
            _lastLayerPlacement = null;
            _journal.MarkGesture(handle);
            _workspaceMonitor.GestureStarted(handle);
            if (_automaticMode != AutomaticLayoutMode.Off)
            {
                bool full = AutomaticLayoutPolicy.WatchesWorkspace(_automaticMode);
                bool rescue = _tidyOptions.RescueOffscreenWindows;
                _gesturePreview.Begin(() => new(new WindowManager().Capture(), full, rescue));
            }
        };
        _autoTidyManager.GesturePointerReleased += _workspaceMonitor.PointerReleased;
        _autoTidyManager.GestureProgress += gesture => _gesturePreview.Offer(gesture, Environment.TickCount64);
        _autoTidyManager.GestureObserved += (gesture, receipt) =>
        {
            _journal.MarkGesture(gesture.WindowHandle);
            if (gesture.StartRect.Width != gesture.EndRect.Width || gesture.StartRect.Height != gesture.EndRect.Height)
                _videoBlackBarDetector.Forget(gesture.WindowHandle);
            try
            {
                long captureStarted = Stopwatch.GetTimestamp();
                var releasedDesktop = _windowManager.Capture();
                long captured = Stopwatch.GetTimestamp();
                if (releasedDesktop.Any(w => w.Handle == gesture.WindowHandle && _surfaces.IsLocal(w)))
                { _solverFeedback.Clear(); _workspaceMonitor.CancelLocalGesture(); return; }
                if (_verticalFillManager.Complete(gesture) is { } restored)
                {
                    // 原生拖动期间改变的高度属于系统。不要把它教成用户偏好，也不要用同一笔松手再次排版。
                    _journal.ObserveFollowup(restored.Confirmed ? "vertical-restore" : "vertical-restore-requested", gesture.WindowHandle,
                        new { gesture.StartRect, gesture.EndRect, restored.Target, restored.Cause }, gesture.ReleasedTick);
                    _taskSession.ConsumeGesture(gesture.WindowHandle);
                    _videoBlackBarDetector.Forget(gesture.WindowHandle);
                    _gesturePreview.Clear();
                    _solverFeedback.Clear();
                    _workspaceMonitor.CancelLocalGesture();
                    if (releasedDesktop.FirstOrDefault(w => w.Handle == gesture.WindowHandle && w.ProcessId == gesture.ProcessId) is { } source)
                        _workspaceMonitor.ApplicationRequested(releasedDesktop, new([new(source, restored.Target)], [], []));
                    return;
                }
                _journal.ObserveFollowup("manual-release", gesture.WindowHandle, new { gesture.Kind, gesture.ProcessId,
                    gesture.StartRect, gesture.EndRect, gesture.DurationMilliseconds }, gesture.ReleasedTick);
                if (releasedDesktop.FirstOrDefault(w => w.Handle == gesture.WindowHandle && w.ProcessId == gesture.ProcessId &&
                    w.IsForeground && w.IsManageable && !w.IsTopmost) is { } moved)
                {
                    _taskSession.Gesture(gesture, DateTimeOffset.UtcNow);
                    _focus.Placed(moved, gesture, Environment.TickCount64, releasedDesktop);
                    if (_referenceStore.Enabled && gesture.StartRect != gesture.EndRect && moved.VisualRect == gesture.EndRect)
                    {
                        long release = gesture.ReleasedTick ?? Environment.TickCount64;
                        int instance = _recorder.Identity.Id(moved);
                        _returnMemory.Place(moved, instance, release);
                        if (_behaviorMonitor.Learning && AutomaticLayoutPolicy.WatchesWorkspace(_automaticMode))
                            _companionReturn.Manual(moved, instance, gesture.StartRect, releasedDesktop, release, _recorder.Identity.Id, _recorder.CompanionKey);
                    }
                    if (_referenceStore.Enabled)
                    {
                        // 手势比已在后台计算的历史规则更新。旧批次不能覆盖已经发生的纠正。
                        if (_placementShadowBatch?.Any(example => example.Axes.Any(axis => PlacementShadowReplay.Contradicts(axis, gesture))) == true)
                            _placementShadowEpoch++;
                        if (_solverFeedback.Observe(gesture, releasedDesktop, Environment.TickCount64, DateTimeOffset.UtcNow,
                            desktop => _surfaces.PrepareForLayout(desktop)) is { } feedback)
                        {
                            feedbackObserver?.Invoke(feedback);
                            _referenceStore.Placement.LearnFeedback(feedback, _recorder.CanWriteDiagnostics);
                        }
                        _placementShadow.Observe(gesture, moved, releasedDesktop, Environment.TickCount64,
                            w => w.Handle == moved.Handle || !_surfaces.IsLocal(w));
                    }
                }
                else _solverFeedback.Clear();
                _workspaceMonitor.GestureCompleted(gesture, releasedDesktop, new(receipt.EventToCallbackMs,
                    receipt.CallbackToMessageMs, Stopwatch.GetElapsedTime(receipt.MessageStamp, captureStarted).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(captureStarted, captured).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(captured).TotalMilliseconds));
            }
            catch (Exception ex)
            {
                _workspaceMonitor.CancelLocalGesture();
                Trace.TraceWarning($"Gesture snapshot failed: {ex.Message}");
            }
        };
        _automaticMode = _settingsStore.LoadAutomaticLayoutMode();
        if (!ConfigureAutomation(_automaticMode, arrangeNow: true)) _automaticMode = AutomaticLayoutMode.Off;
        _recorder.SetLiveSensing(_automaticMode);
        _workspaceMonitor.Requested += OnAutomaticLayoutRequested;
        _journal.Completed += OnLayoutVerified;
        _journal.ReplanAroundBlockedWindow += () =>
        {
            if (!AutomaticLayoutPolicy.WatchesWorkspace(_automaticMode)) return;
            _placementRetryPending = true;
            _workspaceMonitor.RequestCurrent();
        };
        _workspaceMonitor.Failed += ex => _report(LayoutText.Format("ObservationFailed", ex.Message));
        _recorder.StatusChanged += OnRecorderStatusChanged;


    }

    private (IReadOnlyList<WindowSnapshot> Desktop, long? Tick) PointerDesktop()
    {
        var live = _workspaceMonitor.ObservedDesktop;
        return live.Count != 0 ? (live, _workspaceMonitor.ObservedDesktopTick) : _recorder.ObservePointerDesktop();
    }

    private MouseMotionFeatures? ReadMouseMotion(long tick, IReadOnlyList<WindowSnapshot> desktop, bool beforePress = false)
    {
        if (!AutomaticLayoutPolicy.UsesMouseTiming(_automaticMode) && !_recorder.TracksPointerStrokes) return null;
        var dpi = _mouseOrigin?.Dpi ?? desktop.FirstOrDefault(w => w.IsForeground)?.Dpi ?? 96;
        double near = 0;
        var forecast = beforePress ? _pointerApproach.BeforePress(tick, out _) : _pointerApproach.Current(tick);
        if (forecast is { } aim && PointerAim.Hit(desktop, aim.Point) is { } target &&
            target.Handle == aim.Window && target.ProcessId == aim.ProcessId)
            near = 1;
        return _mouseStroke.Features(tick, dpi, near, beforePress)
            ?? (_settledMotion is { } done && tick - done.Tick is >= 0 and <= MouseStroke.QuietMs ? done.Features : null);
    }

    private void ClearPointerApproach()
    {
        _pointerApproach.Clear();
        _mouseStroke.Clear();
        _pointerDesktop = ([], null);
        _mouseOrigin = null;
        _settledMotion = null;
    }

    public void Dispose()
    {
        _gesturePreview.Clear();
        _manualArrangeTimer.Stop();
        _placementShadowTimer.Stop();
        _browserTimer.Stop();
        _manualArrangeTimer.Tick -= OnManualArrangeTick;
        _placementShadowTimer.Tick -= OnPlacementShadowTick;
        _browserTimer.Tick -= OnBrowserTick;
        _browser.Dispose();
        ClearPlacementShadow();
        SaveWorkspaceTiming();
        _workspaceMonitor.Dispose(); _verticalFillManager.Dispose(); _autoTidyManager.Dispose(); _journal.Dispose(); _behaviorMonitor.Dispose();
        _referenceStore.Placement.FlushFeedback();
        _recorder.StatusChanged -= OnRecorderStatusChanged; _recorder.Dispose();
    }

    internal Task DispatchAsync(Action action) => _dispatch.InvokeAsync(action).Task;
    internal Task<T> ReadAsync<T>(Func<T> read) => _dispatch.InvokeAsync(read).Task;
    internal Task StopAsync() => DispatchAsync(Dispatcher.ExitAllFrames);

    private void OnManualArrangeTick(object? sender, EventArgs e) => RunTidy();
    private void OnBrowserTick(object? sender, EventArgs e) => _browser.ObserveForeground();

    internal LayoutPreferences Preferences => new(_automaticMode, _tidyOptions, _smartBehaviorOptions,
        _referenceStore.Enabled, _recorder.VisualSampling, _useImportedPlacement);
    internal LearningCoverage Coverage
    {
        get
        {
            var fit = _recorder.SessionLearning;
            return new(fit.Opportunities, fit.VerifiedCount, fit.Corrections, fit.Accepted,
                fit.Corrections - fit.Comparable, fit.SameChoice, fit.Unmatched, _companionReturn.Opportunities,
                _companionReturn.Ambiguous, _companionReturn.Confirmations, _companionReturn.Proposals, _companionReturn.Applied);
        }
    }
    internal LayoutScene[] Suggestions => _recorder.SessionLearning.Suggestions;
    internal RecorderStatus Recorder => _recorder.Status;
    internal BehaviorSettings Behavior => _behaviorMonitor.Status;
    internal void SetBehaviorLearning(bool enabled)
    {
        _behaviorMonitor.SetLearning(enabled);
        if (!enabled) _companionReturn.Clear();
    }
    internal void SetAutoEnableBehavior(bool enabled) => _behaviorMonitor.SetAutoEnableNewRules(enabled);
    internal void SetBehaviorEnabled(string id, bool enabled) => _behaviorMonitor.SetEnabled(id, enabled);
    internal void ImportBehaviorRules(string path) => _behaviorMonitor.ImportRules(path);
    internal (WindowBehaviorRule[] Rules, int Skipped) BehaviorExport => _behaviorMonitor.ExportableRules();
    internal void ExportBehaviorRules(string path, WindowBehaviorRule[] rules) =>
        _referenceStore.ExportBehaviorRules(path, new(Rules: rules));
    internal void ImportPlacementRules(string path)
    {
        _referenceStore.ImportPlacementRules(path);
        ClearPlacementShadow();
        _settingsStore.UseImportedPlacement = _useImportedPlacement = true;
        _surfaceRuleSource = _referenceStore.Rules.Read();
        _pointerApproach.Profile = _surfaceRuleSource.Mouse;
        _surfaces.Reset();
        _taskSession.Invalidate();
    }

    internal void ApplyPreferences(LayoutPreferences value)
    {
        if (value.Options != _tidyOptions || value.Behavior != _smartBehaviorOptions)
        {
            if (!_settingsStore.SaveLayoutOptions(value.Options, value.Behavior))
                throw new IOException("Unable to read the existing layout settings.");
            _tidyOptions = value.Options;
            _smartBehaviorOptions = value.Behavior;
            if (!_smartBehaviorOptions.RemoveVideoBlackBars) _videoBlackBarDetector.Reset();
            if (!_smartBehaviorOptions.PreferReversibleVerticalFill) _verticalFillManager.Track([], false);
        }
        if (value.VisualSampling != _recorder.VisualSampling)
        {
            _settingsStore.VisualSampling = value.VisualSampling;
            _recorder.VisualSampling = value.VisualSampling;
        }
        if (value.UseReference != _useTimingPersonalization)
        {
            _workspaceMonitor.Timing.Cancel(Environment.TickCount64);
            if (!value.UseReference) SaveWorkspaceTiming();
            _referenceStore.SetEnabled(value.UseReference);
            _recorder.SessionLearning.Reset();
            if (value.UseReference) _recorder.SessionLearning.Load(_referenceStore.ReadFit());
            _returnMemory.Clear();
            _companionReturn.Clear();
            _useTimingPersonalization = value.UseReference;
            if (value.UseReference && AutomaticLayoutPolicy.UsesFullPlanner(value.Mode))
                _ = _referenceStore.Placement.Warmup();
        }
        if (value.UseImportedPlacement != _useImportedPlacement)
        {
            _settingsStore.UseImportedPlacement = value.UseImportedPlacement;
            _useImportedPlacement = value.UseImportedPlacement;
            _pointerApproach.Profile = _useImportedPlacement ? _referenceStore.Rules.Read().Mouse : null;
            _surfaces.Reset();
        }
        _taskSession.Invalidate();
        ClearPlacementShadow();
        _gesturePreview.Clear();
        if (value.Mode == _automaticMode) return;
        var previous = _automaticMode;
        if (!ConfigureAutomation(value.Mode, arrangeNow: true))
        {
            if (!ConfigureAutomation(previous)) _automaticMode = AutomaticLayoutMode.Off;
            throw new InvalidOperationException(LayoutText.Get("MonitorUnavailable"));
        }
        try { _settingsStore.SaveAutomaticLayoutMode(value.Mode); }
        catch
        {
            if (!ConfigureAutomation(previous)) _automaticMode = AutomaticLayoutMode.Off;
            throw;
        }
        _behaviorMonitor.ResetIdleHistory();
        _companionReturn.Clear();
        _automaticMode = value.Mode;
        _recorder.SetLiveSensing(_automaticMode);
    }

    internal void SetRecording(bool enabled)
    {
        if (!_recorder.Status.IsAvailable) throw new InvalidOperationException(_recorder.Status.Error ?? LayoutText.Get("RecorderUnavailable"));
        if (enabled == !_recorder.Status.IsPaused) return;
        _settingsStore.RecordingEnabled = enabled;
        _workspaceMonitor.Timing.Cancel(Environment.TickCount64);
        _journal.EndFollowup("recording-toggle");
        _journal.Note("recording-boundary", detail: new { Recording = enabled, Epoch = _recorder.RecordingEpoch + 1 });
        _recorder.TogglePause();
        ClearPointerApproach();
        if (enabled) _journal.Note("recording-resumed", detail: new { Epoch = _recorder.RecordingEpoch });
        ConfigureTaskInput(_automaticMode);
        _behaviorMonitor.RecordingChanged();
    }

    internal void OpenRecorderData() => _recorder.OpenDataDirectory();
    internal void ExportRecorderData(string path)
    {
        SaveWorkspaceTiming();
        _recorder.ExportRecords(path, _journal.FlushDiagnostics());
    }

    private void SaveWorkspaceTiming()
    {
        var timing = _workspaceMonitor.Timing;
        if (_savedTimingRevision == timing.Revision || !_referenceStore.Enabled) return;
        if (_journal.SaveTiming(timing.Snapshot())) _savedTimingRevision = timing.Revision;
    }
    internal void ClearRecorderData()
    {
        _recorder.RequireOwner();
        _journal.EndFollowup("clear-records");
        _journal.ResetDiagnostics();
        _recorder.ClearRecords();
        _behaviorMonitor.RecordingChanged();
    }

    internal void ClearPersonalizationData()
    {
        _recorder.RequireOwner();
        // 旧的后台拟合任务不得在清空后发布结果；已提交窗口的位置及恢复许可不属于学习档案。
        ClearPlacementShadow();
        // 时机画像与原始诊断共用后台写入者。先把待写内容落盘，再删除时机画像，
        // 不能为了重置学习把待写日志也丢掉，也不能让旧时机画像在清空后复活。
        _ = _journal.FlushDiagnostics();
        _recorder.ClearPersonalization();
        _workspaceMonitor.Timing.Restore(null);
        _savedTimingRevision = _workspaceMonitor.Timing.Revision;
        _behaviorMonitor.ClearLearning();
        _companionReturn.Clear();
        _returnMemory.Clear();
        _taskSession.Invalidate();
    }
    private void ClearPlacementShadow()
    {
        _lastLayerPlacement = null;
        _solverFeedback.Clear();
        _placementShadowEpoch++;
        _placementShadow.Clear();
    }

    private async void OnPlacementShadowTick(object? sender, EventArgs args)
    {
        SaveWorkspaceTiming();
        _referenceStore.Placement.Writes?.Retry();
        if (_placementShadowBatch != null || _stopping.IsCancellationRequested || !_referenceStore.Enabled) return;
        var batch = _placementShadow.Take();
        if (batch.Length == 0) return;
        int epoch = _placementShadowEpoch;
        _placementShadowBatch = batch;
        var batchId = Guid.NewGuid();
        long enqueued = Stopwatch.GetTimestamp(), workerStart = enqueued;
        var sources = batch.Select(example => new { example.RequestId, example.ReleaseTick }).ToArray();
        var recordingEpoch = _recorder.RecordingEpoch;
        _journal.Note("shadow-queued", detail: new { BatchId = batchId, Sources = sources });
        try
        {
            // 线程池只处理已捕获的快照。结束时仅发布规则，不调用窗口或自动整理入口。
            var (findings, elapsed) = await Task.Run(() =>
            {
                workerStart = Stopwatch.GetTimestamp();
                var results = PlacementShadowReplay.Analyze(batch, _stopping);
                return (results, Stopwatch.GetElapsedTime(workerStart).TotalMilliseconds);
            }, _stopping);
            bool publish = epoch == _placementShadowEpoch && !_stopping.IsCancellationRequested && _referenceStore.Enabled;
            var rules = publish ? _placementShadow.Publish(findings, Environment.TickCount64, batchId) : [];
            if (recordingEpoch == _recorder.RecordingEpoch)
                _journal.Note(publish ? "shadow-published" : "shadow-discarded", detail: new { BatchId = batchId, Sources = sources,
                    QueueMs = Stopwatch.GetElapsedTime(enqueued, workerStart).TotalMilliseconds, ComputeMs = elapsed,
                    Results = findings.Select(f => new { f.RequestId, f.ReleaseTick, Window = f.Axis.Window.ToInt64(), f.Axis.Axis,
                        f.Axis.Value, f.Axis.Change, f.Diagnosis, f.Won, f.Baseline, f.Alternative }).ToArray(),
                    ActiveRules = rules.Select(r => new { Window = r.Window.ToInt64(), r.Axis, r.Value, r.BatchId }).ToArray() });
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception ex) { Trace.TraceWarning($"Placement shadow replay unavailable: {ex.Message}"); }
        finally { _placementShadowBatch = null; }
    }

    private void OnRecorderStatusChanged(RecorderStatus status) => _recorderChanged?.Invoke(status);

    private bool ConfigureAutomation(AutomaticLayoutMode mode, bool arrangeNow = false)
    {
        if (mode == AutomaticLayoutMode.Standard && !_autoTidyManager.IsAvailable) return false;
        _placementRetryPending = false;
        _gesturePreview.Clear();
        if (!_workspaceMonitor.SetMode(mode, arrangeNow))
        {
            _autoTidyManager.SetGesturePreview(false);
            _autoTidyManager.SetAttentionInput(false);
            _autoTidyManager.SetPointerPrediction(false);
            return false;
        }
        if (AutomaticLayoutPolicy.UsesFullPlanner(mode))
        {
            if (_useTimingPersonalization) _ = _referenceStore.Placement.Warmup();
            if (!_warmupStarted)
            {
                _warmupStarted = true;
                var initial = _workspaceMonitor.CapturedDesktop;
                var options = _tidyOptions;
                var stopping = _stopping;
                _ = Task.Run(() =>
                {
                    if (stopping.IsCancellationRequested) return;
                    try { LayoutDispatch.Warmup(initial, options); }
                    catch (Exception ex) { Trace.TraceWarning($"Layout warmup unavailable: {ex.Message}"); }
                });
            }
        }
        _autoTidyManager.SetGesturePreview(mode != AutomaticLayoutMode.Off);
        ConfigureTaskInput(mode, resetPointer: true);
        return true;
    }

    internal void RefreshPointerObservation() => RefreshPointerObservation(_automaticMode);

    private void RefreshPointerObservation(AutomaticLayoutMode mode, bool resetPointer = false)
    {
        _autoTidyManager.SetPointerObservation(_recorder.SnapshotWantsSurfaces?.Invoke() == true);
        _autoTidyManager.SetPointerPrediction(AutomaticLayoutPolicy.UsesMouseTiming(mode) || _recorder.TracksPointerStrokes, resetPointer);
        _recorder.ReportInteractionCoverage(_autoTidyManager.PointerHookAvailable);
    }
    private void ConfigureTaskInput(AutomaticLayoutMode mode, bool resetPointer = false)
    {
        _autoTidyManager.SetAttentionInput(AutomaticLayoutPolicy.UsesFullPlanner(mode) ||
            AutomaticLayoutPolicy.WatchesOpenings(mode) || _recorder.CanWriteDiagnostics);
        RefreshPointerObservation(mode, resetPointer);
        _recorder.PointerCaptureAvailable = _autoTidyManager.TaskInputAvailable;
    }

    private void OnAutomaticLayoutRequested(AutomaticLayoutRequest request, IReadOnlyList<WindowSnapshot> observed)
    {
        if (request.Mode != _automaticMode) { _journal.Note("mode-changed", request.Schedule); return; }
        if (request.Trigger == LayoutTrigger.NewTaskOpening && request.Schedule is { } openingSchedule)
            _journal.Schedule(openingSchedule);
        var route = AutomaticLayoutPolicy.Route(request.Mode, request.Trigger);
        bool retryPointer = request.Schedule?.PointerRetries is not > 0;
        if (route == LayoutRoute.LocalOpening && request.LocalOpening is { } local)
        {
            var opened = _recorder.WorkspaceChanged(local.Incoming, "confirmed-opening");
            _journal.Note("opening-confirmed", request.Schedule, new { local.Visit, ChangeEvent = opened,
                Window = local.Incoming.Handle.ToInt64(), local.Incoming.ProcessId });
            RunTidy(showActivity: false, LayoutRoute.LocalOpening, "automatic-opening", cause: request.Cause, localOpening: local, changeEvents: opened is long id ? [id] : null, retryPointer: retryPointer, schedule: request.Schedule, observed: observed, observationMs: request.ObservationMs);
            return;
        }
        if (route != LayoutRoute.Smart) { _journal.Note("no-route", request.Schedule); return; }
        var trigger = request.Trigger == LayoutTrigger.AfterGesture ? "automatic-gesture" : "automatic-workspace";
        bool mayReplan = !_placementRetryPending;
        _placementRetryPending = false;
        try
        {
            RunTidy(showActivity: false, route.Value, trigger, mayReplan, request.Opening, request.Cause,
                changeEvents: request.ChangeEvents, omittedChanges: request.OmittedChanges, retryPointer: retryPointer,
                schedule: request.Schedule, observed: observed, observationMs: request.ObservationMs);
        }
        finally
        {
            // 切焦点、混合增减或输入保护都可能提前退出，仍须结束已经离场的那一轮。
            _companionReturn.FinishRequest(observed, _recorder.Identity.Id);
        }
    }

    private bool AllowsCurrentReturn(TidyMove move) =>
        _focus.LimitLiveReturn(move.Window, move.TargetVisualRect, Environment.TickCount64) == move.TargetVisualRect;

    internal void RunTidy() => RunTidy(showActivity: true, LayoutRoute.ManualAlgorithm);

    // 一轮内只解析一次当前应用身份。自动学习和个人配置分开保留，回放替换规则时无需猜测原始偏好。
    private sealed record PlacementInputs(LayoutFocus Focus, IReadOnlyDictionary<nint, string>? Uses,
        WorkingPairRule[] Pairs, PlacementPreference[] History, PlacementPreference[] Slots,
        IReadOnlyDictionary<nint, string?>? AppKeys, Dictionary<nint, double[]>? RuleCells);

    private PlacementInputs BindPlacement(IReadOnlyList<WindowSnapshot> snapshot, IReadOnlyList<VisibleWindow> visible,
        PlacementUseObservation? usage, LayoutFocus focus, TaskLayoutContext evidence, CompiledLayoutRules rules,
        bool useReference)
    {
        if (!evidence.UseWorkingPairs) return new(focus, null, [], [], [], null, null);
        var uses = _recorder.LiveInstanceUses(snapshot, usage);
        // 只在本轮共享按实际窗口解析出的标识。重用句柄、改规则或下一轮切窗都要重新匹配。
        bool needsKeys = _useImportedPlacement &&
            (rules.Scenes is { Length: > 0 } || rules.AppSlots is { Length: > 0 } || rules.Pairs is { Length: > 0 });
        var keys = needsKeys ? snapshot.Where(w => w.IsManageable || w.SurfaceState != null)
            .ToDictionary(w => w.Handle, w => _recorder.RuleAppKey(w, rules)) : null;
        var plannerRules = evidence.Rules!;
        var entries = needsKeys || plannerRules.RolePairs is { Length: > 0 }
            ? snapshot.Where(w => w.IsManageable).Select(w => (w, keys?.GetValueOrDefault(w.Handle))).ToArray() : [];
        WorkingPairRule[] PairsFor(LayoutFocus current) =>
            plannerRules.Pairs is { Length: > 0 } || plannerRules.RolePairs is { Length: > 0 }
                ? plannerRules.Bind(entries, evidence.WindowHints, evidence.Activities, current, uses) : [];
        PlacementPreference[] HistoryFor(LayoutFocus current) =>
            useReference ? _recorder.Preferences(snapshot, current, usage) : [];
        var history = HistoryFor(focus);
        var pairs = PairsFor(focus);
        if ((evidence.AllowGestureAssist || evidence.ExplicitArrange) && focus.Main != 0 && focus.Companion == 0)
        {
            // 先独立识别搭档，再绑定该搭档的宽高。尺寸历史本身无法确认搭档。
            var eligible = evidence.StandardWorkspace ? VisibilityAnalyzer.SelectStandardWorkspace(visible) : visible;
            var resolved = IntentLayoutPlanner.ResolveWorkingPair(eligible.ToArray(),
                evidence with { Focus = focus, Placement = history, RulePairs = pairs }).Focus!;
            if (resolved.Companion != 0)
            {
                focus = resolved;
                history = HistoryFor(focus);
                pairs = PairsFor(focus);
            }
        }
        return new(focus, uses, pairs, history,
            needsKeys ? rules.BindSlots(entries, focus, uses) : [], keys,
            needsKeys ? rules.BindCellWeights(entries, focus, uses) : null);
    }

    private void RunTidy(bool showActivity, LayoutRoute route = LayoutRoute.ManualAlgorithm, string? source = null,
        bool allowPlacementReplan = false, ForegroundHistory.Opening? opening = null, WorkspaceChangeCause cause = WorkspaceChangeCause.None,
        ForegroundHistory.NewTaskOpening? localOpening = null, long[]? changeEvents = null, int omittedChanges = 0, bool retryPointer = true,
        LayoutScheduleEvent? schedule = null, IReadOnlyList<WindowSnapshot>? observed = null, double? observationMs = null)
    {
        long startTick = Environment.TickCount64;
        if (showActivity && _manualRetry is { } retry)
        {
            schedule = retry with { Attempt = retry.Attempt + 1, Tick = startTick, Stage = "manual-retry" };
            _manualRetry = null;
        }
        schedule ??= new(Guid.NewGuid(), 1, startTick, startTick, "requested", cause);
        if (source == null) _journal.Schedule(schedule.Value);
        if (_stopping.IsCancellationRequested) { _journal.Note("shutdown", schedule); return; }
        if (_tidyRunning || _autoTidyManager.IsGestureInProgress || NativeWindowActivity.IsMoving)
        {
            if (showActivity) { _manualRetry = schedule; _manualArrangeTimer.Start(); }
            else _workspaceMonitor.RequestCurrent(cause, schedule, localOpening?.Visit);
            _journal.Note(showActivity ? "manual-input-busy" : "input-busy-before-capture", schedule);
            return;
        }
        Action? finishOpening = null;
        string outcome = "cancelled";
        double? snapshotMs = observationMs, evidenceMs = null, solveMs = null, submitMs = null;
        List<BrowserLayoutEvidence>? browserEvidence = null;
        RecordedGesturePreview? previewTiming = null;
        long evidenceStart = Stopwatch.GetTimestamp();
        long workspaceReady = 0, identityReady = 0, preferencesReady = 0;
        RecordedEvidenceTiming? evidenceParts = null;
        LayoutStageTiming Timing() => new(snapshotMs, evidenceMs, solveMs, submitMs, null, null,
            schedule.HasValue ? startTick - schedule.Value.Started : null)
            { Preview = previewTiming, Release = schedule?.ReleaseTiming, EvidenceParts = evidenceParts };
        void Retry(string reason, long? due = null)
        {
            outcome = reason;
            _workspaceMonitor.RequestCurrent(cause, schedule is { } current ? current with { Due = due, PointerRetries = current.PointerRetries + (due.HasValue ? 1 : 0) } : null, localOpening?.Visit);
        }
        IntentLayoutPlan Solve(Func<IntentLayoutPlan> run)
        {
            long started = Stopwatch.GetTimestamp();
            evidenceMs = Stopwatch.GetElapsedTime(evidenceStart, started).TotalMilliseconds;
            if (_journal.WantsDiagnostic)
                evidenceParts = new(Stopwatch.GetElapsedTime(evidenceStart, workspaceReady).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(workspaceReady, identityReady).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(identityReady, preferencesReady).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(preferencesReady, started).TotalMilliseconds);
            try { return run(); }
            finally { solveMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
        }
        if (showActivity) _manualArrangeTimer.Stop();
        _solverFeedback.Clear();
        _tidyRunning = true;
        try
        {
            bool localOnly = route == LayoutRoute.LocalOpening;
            bool standardWorkspace = !showActivity && _automaticMode == AutomaticLayoutMode.Standard;
            if (localOnly && (localOpening == null || !AutomaticLayoutPolicy.WatchesOpenings(_automaticMode))) { outcome = "opening-unavailable"; return; }
            var effectiveOptions = _tidyOptions;
            var explicitSmart = route == LayoutRoute.ManualAlgorithm;
            var fullDesktop = explicitSmart || AutomaticLayoutPolicy.WatchesWorkspace(_automaticMode);
            var trigger = source ?? "explicit";
            bool workspaceObservation = trigger == "automatic-workspace" || localOnly;
            var foreground = NativeMethods.GetForegroundWindow();
            if (!showActivity && !NativeWindowActivity.AllowsAutomaticPlacement(foreground))
            {
                Retry("input-changed-before-capture");
                return;
            }
            long captureStarted = Stopwatch.GetTimestamp();
            // 调度到求解在同一消息回调内。复用刚取的桌面，原生提交仍独立重新核验。
            var snapshot = observed ?? _windowManager.Capture();
            if (observed == null) snapshotMs = Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds;
            evidenceStart = Stopwatch.GetTimestamp();
            if (showActivity) _surfaces.Update(snapshot, null);
            var physicalFront = snapshot.FirstOrDefault(w => w.IsForeground);
            bool throughCapture = trigger == "automatic-workspace" && physicalFront != null &&
                physicalFront.Handle == foreground && _surfaces.IsCaptureOverlay(physicalFront);
            bool localForeground = physicalFront != null && _surfaces.IsLocal(physicalFront);
            // 截图事件本身从未发起这次请求。与此同时发生的独立变化仍可依据原工作窗求解，
            // 下发时继续核验真正的前台 HWND，原生移动使用非激活路径。
            var taskForeground = throughCapture ? _workspaceMonitor.WorkingForeground : foreground;
            // 调度器取样之后可能又展开了一层菜单。保留真实请求，等菜单收起再用新的窗口几何。
            if (workspaceObservation && _surfaces.HasOpenMenu(snapshot, localForeground ? _workspaceMonitor.WorkingForeground : taskForeground))
            {
                Retry("menu-open-before-solve");
                return;
            }
            if (!showActivity && !throughCapture && localForeground) { outcome = "local-foreground"; return; }
            var priorPlacement = _lastLayerPlacement;
            _lastLayerPlacement = null;
            // 取景框遮住的是截图画面。求解和提交前的可见性检查都使用原工作区，原生前台仍用于核验输入。
            IReadOnlyList<WindowSnapshot> WorkingView(IReadOnlyList<WindowSnapshot> current) =>
                _surfaces.PrepareForLayout(current, taskForeground);
            var capturedDesktop = snapshot;
            snapshot = throughCapture ? WorkingView(snapshot) : _surfaces.PrepareForLayout(snapshot);
            const WorkspaceChangeCause activation = WorkspaceChangeCause.Focus | WorkspaceChangeCause.Order;
            if (!throughCapture && trigger == "automatic-workspace" && (cause & activation) != 0 &&
                (cause & ~(activation | WorkspaceChangeCause.Requested)) == 0 && physicalFront != null &&
                priorPlacement?.Observe(snapshot, physicalFront, Environment.TickCount64) is { } evidence)
                _recorder.RecordLayerReturn(physicalFront, evidence);
            if (workspaceObservation && !snapshot.Any(w => w.IsForeground && w.Handle == taskForeground)) { outcome = "foreground-unobserved"; return; }
            if (trigger == "automatic-gesture" &&
                (_autoTidyManager.IsGestureInProgress || _autoTidyManager.LastGesture is not { } ended ||
                 foreground != ended.WindowHandle || !snapshot.Any(w => w.IsForeground && w.Handle == ended.WindowHandle &&
                     w.ProcessId == ended.ProcessId && w.IsManageable && w.VisualRect == ended.EndRect && w.WorkArea == ended.WorkArea)))
            {
                Retry("gesture-focus-changed");
                return;
            }
            long capturedAt = Environment.TickCount64;
            // 本次整理立即使用已有证据，新页面读完后供下次真实请求使用。
            _browser.Prepare(snapshot, explicitSmart);
            var mouseFeatures = workspaceObservation ? ReadMouseMotion(capturedAt, snapshot) : null;
            if (workspaceObservation && _workspaceMonitor.NavigationDue(_focus.NavigationFor(snapshot, capturedAt), capturedAt) > capturedAt)
            {
                Retry("navigation-before-solve");
                return;
            }
            if (_smartBehaviorOptions.RemoveVideoBlackBars && trigger == "automatic-workspace" &&
                _videoBlackBarDetector.Fits.AwaitingGeometry(snapshot, _videoBlackBarDetector.ReadPage, capturedAt))
            {
                Retry("video-geometry-pending");
                return;
            }
            var preview = trigger == "automatic-gesture" && _autoTidyManager.LastGesture is { } release
                ? _gesturePreview.Take(release, snapshot, foreground, capturedAt) : null;
            var visibleWorkingSet = (preview != null && _autoTidyManager.LastGesture is { } frame
                ? preview.WorkingSet(frame, snapshot, fullDesktop, effectiveOptions.RescueOffscreenWindows) : null) ?? (fullDesktop
                ? _visibilityAnalyzer.SelectForManualArrange(snapshot, effectiveOptions.RescueOffscreenWindows)
                : _visibilityAnalyzer.SelectVisibleWorkingSet(snapshot, includeStackAccess: true));
            bool reusedPreview = preview?.Used == true;
            if (trigger == "automatic-gesture")
                previewTiming = _gesturePreview.LastTake with { Reused = reusedPreview };
            VideoBlackBarHint? videoHint = null;
            (nint Window, BrowserBarObservation Detail)? browserBars = null;
            // 点击后开窗和拖动松手都对延迟敏感。这两条路径只复用已有视频测量，让窗口落位先于下一轮采样。
            if (!localOnly && _smartBehaviorOptions.RemoveVideoBlackBars)
            {
                videoHint = _videoBlackBarDetector.TryDetect(visibleWorkingSet, cachedOnly: opening != null || trigger == "automatic-gesture");
                if (_videoBlackBarDetector.LastObservation is { } observation)
                    browserBars = (_videoBlackBarDetector.ObservationWindow, observation);
            }
            workspaceReady = Stopwatch.GetTimestamp();
            Func<IntentLayoutPlan>? diagnosticBaseline = null;
            ForegroundReading? initialReading = null, workspaceReading = null;
            _recorder.SetLiveSensing(_automaticMode, manualRequest: explicitSmart);
            bool useReference = _referenceStore.Enabled;
            var rules = _referenceStore.Rules.Read();
            var plannerRules = _useImportedPlacement ? rules :
                rules with { Pairs = [], RolePairs = [], AppSlots = [], Scenes = null, SurfaceRules = null, Mouse = null };
            if (useReference && workspaceObservation)
                plannerRules = _recorder.SessionLearning.ApplyPairs(plannerRules);
            _surfaceRuleSource = rules;
            _pointerApproach.Profile = _useImportedPlacement ? rules.Mouse : null;
            var activities = _recorder.LiveActivities(snapshot);
            var focusObservedAt = DateTimeOffset.UtcNow;
            var focus = _focus.Resolve(snapshot, Environment.TickCount64, out var attention, out var handoffScorePeer);
            var liveHints = _recorder.LiveHints(snapshot);
            liveHints = _journal.Feedback.Bind(snapshot, liveHints, Environment.TickCount64);
            bool pairSmart = explicitSmart || workspaceObservation || trigger == "automatic-gesture";
            var floors = _recorder.BindSizeFloors(snapshot);
            var observedFocus = focus;
            var front = snapshot.FirstOrDefault(w => w.IsForeground);
            var reading = ForegroundReading.Read(front);
            if ((workspaceObservation || trigger == "automatic-gesture") && reading.LastInput.HasValue) workspaceReading = reading;
            var frontRole = front == null ? WindowUseRole.Unknown : _recorder.SemanticRole(front, reading);
            if (workspaceObservation && !reading.Caret && _recorder.AwaitingOfficeSurface(reading.Root))
            {
                Retry("office-surface-pending");
                return;
            }
            if (localOpening != null)
            {
                long checkedAt = Environment.TickCount64;
                if (front == null || reading.Root != front.Handle || focus.Main != front.Handle ||
                    !_focus.CheckLocalOpening(localOpening, snapshot, checkedAt, reading.LastInput, consume: false)) { outcome = "opening-expired-or-input"; return; }
                // 只有因指向保护而排队的重试可以再次使用这次开窗。重试仍须重新检查输入、焦点和生命期。
                finishOpening = () => _focus.CheckLocalOpening(localOpening, snapshot, checkedAt, reading.LastInput, consume: true);
                if (frontRole == WindowUseRole.Note || WindowUseRoles.IsFloating(frontRole) ||
                    liveHints.Any(h => h.Anchor && h.Handle == front.Handle)) { outcome = "opening-role-protected"; return; }
            }
            else if (opening != null)
            {
                var incoming = opening.Incoming;
                var resident = opening.Resident;
                bool matches = front?.Handle == incoming.Handle && front.ProcessId == incoming.ProcessId &&
                    front.VisualRect == incoming.VisualRect && front.WorkArea == incoming.WorkArea &&
                    snapshot.Any(w => w.Handle == resident.Handle && w.ProcessId == resident.ProcessId && w.IsManageable &&
                        w.VisualRect == resident.VisualRect && w.MonitorHandle == front.MonitorHandle && w.WorkArea == front.WorkArea);
                // 指向保护可能在提交前推迟本轮。届时保留配对，下次仍须从现场重新识别。
                finishOpening = () => _focus.Dispatched(opening);
                if (!matches || focus.Main != incoming.Handle || focus.Navigation != null ||
                    focus.Companion != 0 && focus.Companion != resident.Handle)
                {
                    Retry("opening-context-changed");
                    return;
                }
                if (frontRole == WindowUseRole.Note || WindowUseRoles.IsFloating(frontRole) ||
                    attention.GetValueOrDefault(incoming.Handle)?.ManualFloatPreference > 0 ||
                    liveHints.Any(h => h.Anchor && (h.Handle == incoming.Handle || h.Handle == resident.Handle)))
                {
                    Retry("opening-role-protected");
                    return;
                }
                focus = new(incoming.Handle, resident.Handle, focus.Switches,
                    opening.ResidentLeft ? "opening-resident-left" : "opening-resident-right");
            }
            if (trigger == "automatic-gesture" && focus.Main != foreground)
            {
                // 往返关联以观测时的主窗为基准；松手换了主窗，只能沿用各窗自身的输入与停留。
                focus = new(foreground, 0, 0, "manual-gesture");
                attention = attention.ToDictionary(p => p.Key, p => p.Value with { Association = 0 });
            }
            identityReady = Stopwatch.GetTimestamp();
            var usage = pairSmart ? _recorder.ObservePlacementUse(snapshot, capturedAt, observedFocus) : null;
            var bindingEvidence = new TaskLayoutContext(Attention: attention, WindowHints: liveHints, Activities: activities,
                Rules: plannerRules, UseWorkingPairs: pairSmart, ExplicitArrange: explicitSmart,
                GestureAnchor: trigger == "automatic-gesture" ? foreground : 0)
                { StandardWorkspace = standardWorkspace, AllowGestureAssist = trigger == "automatic-gesture" };
            var inputs = BindPlacement(snapshot, visibleWorkingSet, usage, focus, bindingEvidence, rules, useReference);
            focus = inputs.Focus;
            var (instanceUses, pairs, learned, slots) = (inputs.Uses, inputs.Pairs, inputs.History, inputs.Slots);
            var placements = CompiledLayoutRules.ApplySlots(learned, slots);
            var liveCells = _recorder.InputHistory.ReadCellWeights(snapshot, capturedAt);
            // An interrupted opening may still expose the resident by adjusting it on
            // its own side. Only an idle input queue authorizes moving the incoming frame.
            bool firstPlacement = localOnly;
            if (trigger == "automatic-workspace" && !cause.HasFlag(WorkspaceChangeCause.Restored) &&
                front != null && reading.Root == front.Handle && reading.LastInput.HasValue)
            {
                if (opening != null) firstPlacement = _focus.OpeningStillIdle(opening, Environment.TickCount64, reading.LastInput);
                else
                {
                    finishOpening = _focus.PrepareInitialPlacement(front, focus, Environment.TickCount64, reading.LastInput);
                    firstPlacement = finishOpening != null;
                }
            }
            liveHints = WindowUseRoles.Bind(snapshot, liveHints, focus, attention, placements,
                window => window.Handle == front?.Handle ? frontRole : _recorder.SemanticRole(window, reading), reading.Caret ? reading.Root : 0, activities,
                reading.Root, firstPlacement ? front!.Handle : 0, LayoutDefaults, instanceUses);
            if (_journal.WantsDiagnostic) browserEvidence = [];
            liveHints = _browser.Bind(snapshot, liveHints, firstPlacement ? front!.Handle : 0, browserEvidence);
            if (liveHints.Any(h => h.InitialTextPlacement)) initialReading = reading;
            if (_useImportedPlacement && _lastRules != null && !ReferenceEquals(rules, _lastRules))
                _taskSession.Invalidate();
            else if (!_lastPairs.SequenceEqual(pairs) || !_lastFloors.SequenceEqual(floors) ||
                !_lastPlacements.SequenceEqual(placements) ||
                focus.Main != _lastFocus?.Main || focus.Companion != _lastFocus?.Companion || focus.Evidence != _lastFocus?.Evidence ||
                !(focus.NavigationAncestors ?? []).SequenceEqual(_lastFocus?.NavigationAncestors ?? []) ||
                !ActivityHints.Equivalent(_lastLiveHints, liveHints))
                _taskSession.InvalidateExactRepeat();
            _lastPairs = pairs; _lastFloors = floors; _lastPlacements = placements;
            _lastRules = rules;
            _lastFocus = focus;
            _lastLiveHints = liveHints;
            preferencesReady = Stopwatch.GetTimestamp();
            var taskContext = _taskSession.Capture(snapshot, LayoutDefaults, Displays(),
                null, DateTimeOffset.UtcNow, explicitSmart) with
            {
                PreferReversibleVerticalFill = _smartBehaviorOptions.PreferReversibleVerticalFill,
                DetachedHeights = explicitSmart ? null : _verticalFillManager.Detached(snapshot, capturedAt),
                Focus = focus,
                BehaviorHints = _behaviorMonitor.LayoutHints(snapshot),
                ReturnAnchors = useReference ? _returnMemory.Bind(snapshot, w => _recorder.Identity.Id(w), capturedAt) : null,
                HandoffScorePeer = focus.Main == observedFocus.Main ? handoffScorePeer : 0,
                AllowGestureAssist = trigger == "automatic-gesture",
                IsWorkspaceObservation = workspaceObservation,
                MouseFeatures = mouseFeatures,
                MousePoint = workspaceObservation ? _mouseStroke.CursorAt(capturedAt) : null,
                MouseProfile = (workspaceObservation || explicitSmart) && _useImportedPlacement ? rules.Mouse : null,
                WorkspaceCause = cause,
                Diagnostics = new(TraceCandidateAxes: _recorder.CanWriteDiagnostics || _recorder.SnapshotWantsGestures?.Invoke() == true),
                ObservedChangeEvents = changeEvents, OmittedChanges = omittedChanges,
                ReadingInput = _recorder.InputHistory.Read(snapshot, capturedAt),
                InteractionCells = CompiledLayoutRules.MergeCellWeights(inputs.RuleCells, liveCells),
                OriginSide = workspaceObservation ? _focus.ObserveWorkingSide(snapshot, capturedAt) : 0,
                FirstPlacementWindow = firstPlacement && opening == null ? front!.Handle : 0,
                StandardWorkspace = standardWorkspace,
                NavigationObservedAt = focus.Navigation is { Length: > 0 } ? focusObservedAt : null,
                ShadowTime = focusObservedAt,
                Attention = attention,
                WindowHints = liveHints,
                VideoHint = videoHint is { Confidence: >= .82 } ? videoHint with { Tendency = _smartBehaviorOptions.VideoBlackBarTendency } : null,
                BrowserBarSample = browserBars,
                VideoFits = _smartBehaviorOptions.RemoveVideoBlackBars
                    ? _videoBlackBarDetector.Fits.Read(snapshot, _videoBlackBarDetector.ReadPage) : null,
                Rules = plannerRules, Activities = activities, InstanceUses = instanceUses,
                AppKeys = inputs.AppKeys,
                UseWorkingPairs = pairSmart,
                RulePairs = pairs,
                SizeFloors = floors,
            };
            taskContext = taskContext with { MousePhase = taskContext.MouseFeatures?.Evaluate(taskContext.MouseProfile) };
            if (trigger == "automatic-gesture" && taskContext.GestureAnchor == 0) { outcome = "gesture-unavailable"; return; }
            var reference = _referenceStore.ForLayout(useReference);
            // 搭档解析和手势权限留给统一派发层。实时执行和回放都从同一份未放宽权限的输入开始。
            taskContext = taskContext with { Placement = placements };
            taskContext = _taskSession.PreserveVerifiedTask(snapshot, taskContext);
            if (useReference && workspaceObservation && taskContext.WorkspaceEvent != null)
            {
                var members = WorkspacePriority.Participants(visibleWorkingSet, taskContext);
                taskContext = taskContext with { LearningMembers = members,
                    Rules = _recorder.SessionLearning.ApplyScenes(plannerRules, members.Length) };
            }
            if (useReference && _behaviorMonitor.Learning && AutomaticLayoutPolicy.WatchesWorkspace(_automaticMode) &&
                taskContext.Decision.Occasion == LayoutOccasion.Departure && front != null && focus.Main == front.Handle &&
                _companionReturn.Depart(front, _recorder.Identity.Id(front), observed ?? snapshot, capturedAt) is { } home &&
                taskContext.ReturnAnchors?.GetValueOrDefault(front.Handle) is { } anchor && anchor.Placed == front.VisualRect &&
                !taskContext.HoldsTextView(front))
            {
                var anchors = new Dictionary<nint, ReturnAnchor>(taskContext.ReturnAnchors!) { [front.Handle] = anchor with { Restore = home } };
                taskContext = taskContext with { ReturnAnchors = anchors, LocalPlacementWindow = front.Handle,
                    VerifiedRepeat = false, VerifiedTaskRepeat = false };
            }
            // Save the learned inputs separately so an offline rule edit can replace an old slot.
            if (useReference)
                taskContext = taskContext with { SolverRatings = _referenceStore.Placement.Ratings(), ShadowTime = focusObservedAt };
            var recordedContext = taskContext with { Placement = learned, InteractionCells = liveCells };
            if (placements.Length > 0 || taskContext.SolverRatings is { Length: > 0 })
            {
                if (_recorder.CanWriteDiagnostics)
                {
                    var defaultContext = taskContext with { Placement = slots, SolverRatings = null };
                    diagnosticBaseline = () => LayoutDispatch.Create(route, visibleWorkingSet, effectiveOptions, reference, snapshot, defaultContext);
                }
            }
            // 普通点击、滚动和因应用拒绝位置而重试的调用不能消费后台结果。
            bool shadowEligible = useReference && (explicitSmart || trigger == "automatic-gesture" ||
                trigger == "automatic-workspace" && allowPlacementReplan && (cause & ~WorkspaceChangeCause.Requested) != 0);
            if (shadowEligible)
            {
                var axes = _placementShadow.Bind(snapshot, taskContext.Focus, capturedAt);
                taskContext = taskContext with { ShadowAxes = axes, ShadowTime = focusObservedAt };
                recordedContext = recordedContext with { ShadowAxes = axes };
            }
            var scored = Solve(() => LayoutDispatch.Create(route, visibleWorkingSet, effectiveOptions, reference, snapshot, taskContext));
            var detailed = scored;
            var plan = detailed.Moves;
            RecordedLayoutInput? CaptureInput() => !_journal.WantsDiagnostic ? null :
                RecordedLayoutInput.Capture(route, effectiveOptions, reference, snapshot, visibleWorkingSet, taskContext)
                    with { BrowserEvidence = browserEvidence?.ToArray() };

            if (_stopping.IsCancellationRequested) { outcome = "shutdown-after-solve"; return; }
            PointerAim? deferredAim = null;
            PointerAim? CurrentAim() => _autoTidyManager.RefreshPointerPrediction()
                ? _pointerApproach.Current(Environment.TickCount64) : null;
            bool DeferForPointer(IReadOnlyList<WindowSnapshot> current, IntentLayoutPlan candidate)
            {
                if (CurrentAim() is not { } aim || !aim.Conflicts(current, candidate)) return false;
                deferredAim = aim;
                return true;
            }
            bool ProtectReclaim(WindowSnapshot window) =>
                CurrentAim() is { } aim && aim.Window == window.Handle && aim.ProcessId == window.ProcessId;
            var proposed = detailed;
            var releaseInput = trigger == "automatic-gesture" ? recordedContext.RecentGesture : null;
            long submitStarted = Stopwatch.GetTimestamp();
            var application = _windowManager.ApplyLayout(detailed, showActivity ? null : foreground, taskContext,
                releaseInput?.WindowHandle ?? 0, initialReading, workspaceReading, showActivity ? null : AllowsCurrentReturn,
                layoutView: throughCapture ? WorkingView : null, deferForPointer: workspaceObservation ? DeferForPointer : null);
            submitMs = Stopwatch.GetElapsedTime(submitStarted).TotalMilliseconds;
            if (deferredAim != null)
            {
                _recorder.RecordPointerDeferral(deferredAim);
                if (retryPointer)
                {
                    finishOpening = null;
                    Retry("pointer-retry", _pointerApproach.Expires(deferredAim));
                }
                else outcome = "pointer-retry-exhausted";
                if (_journal.WantsDiagnostic)
                    _journal.Record(snapshot, application, trigger, proposal: proposed, scored: scored, context: recordedContext,
                        strength: effectiveOptions.SmartStrength, fullDesktop: fullDesktop, schedule: schedule, input: CaptureInput(),
                        stageTiming: Timing(), deferred: true);
                _journal.Note("pointer-conflict", schedule, new { Window = deferredAim.Window.ToInt64(), deferredAim.ProcessId,
                    deferredAim.Point, deferredAim.Tick, Retry = retryPointer });
                return;
            }
            _workspaceMonitor.ApplicationRequested(throughCapture ? capturedDesktop : snapshot, application.Plan);
            // 刚输入或开始手动操作时放弃旧方案；新手势、焦点或窗口结构变化有自己的调度入口。
            detailed = application.Plan; plan = detailed.Moves;
            _videoBlackBarDetector.Fits.Follow(plan, Environment.TickCount64);
            // 分栏也可能恰好消掉黑边。按实际提交的尺寸认领比例，候选名称不能证明视口是否达标。
            if (videoHint != null && plan.FirstOrDefault(m => m.Window.Handle == videoHint.WindowHandle &&
                (m.TargetVisualRect.Width != m.Window.VisualRect.Width || m.TargetVisualRect.Height != m.Window.VisualRect.Height)) is { } videoMove)
                _videoBlackBarDetector.RecordApplied(videoMove);
            _verticalFillManager.Track(plan, _smartBehaviorOptions.PreferReversibleVerticalFill, trigger);
            var layerOrders = detailed.Layers;
            IReadOnlyList<WindowSnapshot> requestedDesktop = snapshot;
            nint reclaimed = 0;
            if ((explicitSmart || AutomaticLayoutPolicy.AllowsAutomaticDismissal(_automaticMode)) &&
                taskContext.Decision.CanReclaim(proposed) &&
                !throughCapture && !application.Interrupted && application.Failures.Count == 0 &&
                proposed.Moves.Count == plan.Count && proposed.Layers.Count == layerOrders.Count)
                reclaimed = _behaviorMonitor.TryReclaim(snapshot, detailed, taskContext, effectiveOptions.SmartStrength, foreground, _focus, workspaceObservation ? ProtectReclaim : null);
            if (reclaimed != 0)
            {
                application = application with { MinimizeRequested = snapshot.First(w => w.Handle == reclaimed) };
                requestedDesktop = snapshot.Where(w => w.Handle != reclaimed).OrderBy(w => w.ZOrder)
                    .Select((w, rank) => w with { ZOrder = rank }).ToArray();
                _workspaceMonitor.ApplicationRequested(requestedDesktop, detailed);
            }
            bool hasUndo = plan.Count > 0 || layerOrders.Count > 0 || reclaimed != 0;
            if (hasUndo)
            {
                _undoReclaim = reclaimed != 0;
                if (!_undoReclaim) _behaviorMonitor.ForgetReclaimUndo();
                _undoPlan = plan; _undoLayers = layerOrders;
                _undoChanged?.Invoke(true);
            }
            _focus.Submitted(detailed, requestedDesktop, Environment.TickCount64);
            bool verifyTaskRequest = (plan.Count != 0 || layerOrders.Count != 0 ||
                reclaimed == 0 && proposed.Moves.Count == 0 && proposed.Layers.Count == 0 &&
                !application.Interrupted && application.Guard == null && application.Failures.Count == 0) &&
                _taskSession.Requested(requestedDesktop, detailed, DateTimeOffset.UtcNow, explicitSmart, taskContext);
            var requestId = _journal.Record(snapshot, application, trigger, scored, proposed, scored, recordedContext,
                effectiveOptions.SmartStrength, fullDesktop, allowPlacementReplan,
                releaseInput: releaseInput, reusedPreview: reusedPreview, openingTick: opening?.Visit ?? localOpening?.Visit,
                shadow: _placementShadow, layoutView: throughCapture ? WorkingView : null,
                schedule: schedule, input: CaptureInput(), stageTiming: Timing(), diagnosticBaseline: diagnosticBaseline);
            // 样本用于之后的回拖归因。只有真正提交且保留完整方案时才复制回放输入。
            bool keepShadowFrame = shadowEligible && (plan.Count != 0 || layerOrders.Count != 0) &&
                !application.Interrupted && application.Failures.Count == 0 && reclaimed == 0 &&
                proposed.Moves.Count == plan.Count && proposed.Layers.Count == layerOrders.Count;
            var shadowFrame = keepShadowFrame ? new PlacementShadowReplay.Frame(route, visibleWorkingSet.ToArray(),
                effectiveOptions, reference, snapshot.ToArray(), taskContext, focusObservedAt) : null;
            _placementShadow.Submitted(shadowFrame, application.Plan,
                application.FirstGeometrySubmittedTick ?? Environment.TickCount64, requestId);
            outcome = application.Guard ?? (hasUndo ? "submitted" : (proposed.Moves.Count > 0 || proposed.Layers.Count > 0) ? "no-submission" : "kept-original");
            _journal.Note(outcome, schedule, new { RequestId = requestId, Timing = Timing() });
            if (!showActivity && _recorder.TracksLayerReturns && !application.Interrupted &&
                application.Failures.Count == 0 && reclaimed == 0 && !throughCapture && !detailed.IsDividerGesture)
                _lastLayerPlacement = LayerReturnObservation.FromSubmission(requestId, application.FirstGeometrySubmittedTick ?? Environment.TickCount64, snapshot, detailed);
            if (useReference && !application.Interrupted && application.Failures.Count == 0 &&
                reclaimed == 0 && taskContext.GeometryOnlyWindow == 0 && !throughCapture && !detailed.IsDividerGesture)
                _solverFeedback.Submitted(requestId, snapshot, detailed, Environment.TickCount64);
            if (verifyTaskRequest) _taskSession.BindRequest(requestId);
            if (hasUndo)
            {
                _undoRequest = requestId;
                _companionReturn.Submitted(detailed.Groups.Any(g => g.Selected == "companion-return") ? requestId : null);
            }
            if (showActivity)
            {
                var kinds = string.Join(TextCatalog.Culture.TwoLetterISOLanguageName == "zh" ? "、" : ", ", detailed.Groups.Select(g => KindName(g.Selected)).Distinct());
                var notes = string.Join(" ", application.Notes.Where(n => n.Contains("未")).Select(DisplayNote)
                    .Concat(application.Failures.Select(f => f.Win32Error).Distinct()
                        .Select(code => LayoutText.Format("PositionRejected", code))));
                if (reclaimed != 0) notes = (notes + " " + LayoutText.Get("IdleMinimizeRequested")).Trim();
                if (plan.Count != 0 || layerOrders.Count != 0)
                    _report(LayoutText.Format("LayoutRequested", kinds.Length > 0 ? kinds : LayoutText.Get("DesktopLayout"),
                        plan.Count, layerOrders.Count, notes).TrimEnd());
                else if (notes.Length > 0) _report(notes);
                else if (visibleWorkingSet.Count == 0)
                    _report(LayoutText.Get("NoWindows"));
                else
                    _report(LayoutText.Get("NoLayoutImprovement"));
            }
        }
        catch (Exception exception)
        {
            outcome = "failed";
            _journal.Note(outcome, schedule, new { Error = exception.GetType().Name, exception.Message });
            _report(LayoutText.Format("ArrangeFailed", exception.Message));
        }
        finally
        {
            if (outcome is not ("failed" or "submitted" or "kept-original" or "no-submission") &&
                outcome != "pointer-conflict")
                _journal.Note("attempt-ended", schedule, new { Reason = outcome, Timing = Timing() });
            _tidyRunning = false;
            finishOpening?.Invoke();
        }
    }

    private static bool SameRect(RectI a, RectI b) =>
        Math.Abs(a.X - b.X) <= 3 && Math.Abs(a.Y - b.Y) <= 3 &&
        Math.Abs(a.Width - b.Width) <= 3 && Math.Abs(a.Height - b.Height) <= 3;

    internal void UndoTidy()
    {
        long tick = Environment.TickCount64;
        var schedule = new LayoutScheduleEvent(Guid.NewGuid(), 1, tick, tick, "dispatch", WorkspaceChangeCause.Requested);
        _journal.Schedule(schedule);
        if (_stopping.IsCancellationRequested || _tidyRunning || NativeWindowActivity.IsMoving || (_undoPlan.Count == 0 && _undoLayers.Count == 0 && !_undoReclaim))
        { _journal.Note("undo-unavailable", schedule); _report(LayoutText.Get("NothingToUndo")); return; }
        try
        {
            _solverFeedback.Clear();
            long started = Stopwatch.GetTimestamp();
            var current = _windowManager.Capture().ToArray();
            double snapshotMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            started = Stopwatch.GetTimestamp();
            var reverse = LayoutUndoPlanner.Create(new(_undoPlan, _undoLayers, []), current);
            double solveMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _workspaceMonitor.ApplicationRequested(current, reverse);
            if (_stopping.IsCancellationRequested) { _journal.Note("shutdown", schedule); return; }
            started = Stopwatch.GetTimestamp();
            var application = _windowManager.ApplyLayout(reverse);
            double submitMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _placementShadow.Submitted(null, application.Plan, Environment.TickCount64);
            foreach (var move in application.Plan.Moves)
            {
                _videoBlackBarDetector.Forget(move.Window.Handle);
                _verticalFillManager.Retire(move.Window.Handle);
            }
            _taskSession.RejectExplicitly(application.Plan.Moves.Select(m => m.Window.Handle)
                .Concat(application.Plan.Layers.SelectMany(l => l.FrontToBack.Select(w => w.Handle))));
            if (application.Plan.Moves.Count == 1 && application.Failures.Count == 0)
                _companionReturn.Undo(_undoRequest);
            _journal.ObserveFollowup("undo", 0, new { UndoOfRequest = _undoRequest });
            _journal.EndFollowup("undo");
            _journal.Record(current, application, "undo", undoOfRequest: _undoRequest, proposal: reverse, schedule: schedule,
                stageTiming: new(snapshotMs, null, solveMs, submitMs, null, null, 0));
            bool restored = _undoReclaim && _behaviorMonitor.UndoReclaim();
            var skipped = _undoPlan.Count - application.Plan.Moves.Count + (_undoReclaim && !restored ? 1 : 0);
            _undoReclaim = false;
            _undoPlan = []; _undoLayers = []; _undoRequest = null;
            _undoChanged?.Invoke(false);
            _journal.Note("undo-ended", schedule, new { RestoredMinimizedWindow = restored, Skipped = skipped });
            _report(LayoutText.Format("UndoRequested", application.Plan.Moves.Count + (restored ? 1 : 0), skipped));
        }
        catch (Exception ex) { _journal.Note("undo-failed", schedule, new { ex.Message }); _report(LayoutText.Format("UndoFailed", ex.Message)); }
    }

    private static string DisplayNote(string note) => note switch
    {
        "桌面在规划后发生变化，本次未执行。" => LayoutText.Get("DesktopChanged"),
        "指定层级未实现，未套用依赖该层级的窗口位置。" => LayoutText.Get("LayerPlacementFailed"),
        "检测到新的手动调整，未覆盖窗口位置。" => LayoutText.Get("ManualMoveDetected"),
        "层级未执行：窗口状态改变或被其他窗口隔开。" => LayoutText.Get("LayerSkipped"),
        "层级调用未全部成功，已在安全条件允许时恢复原顺序。" => LayoutText.Get("LayerIncomplete"),
        "组内层级已核对，未设置永久置顶。" => LayoutText.Get("LayerVerified"),
        _ => note
    };

    private static string KindName(string kind) => kind switch
    {
        "window-access" or "working-pair-access" or "alternate-access" => LayoutText.Get("WindowAccess"), "display-reflow" => LayoutText.Get("DisplayReflow"),
        "video-aspect-shrink" or "video-aspect-expand" => LayoutText.Get("VideoAspectLayout"),
        "video-current" => LayoutText.Get("PreservePlacement"),
        "learned-position" or "shadow-placement" => LayoutText.Get("LearnedPosition"),
        "attention-layout" or "attention-side-stack" => LayoutText.Get("AttentionLayout"),
        "layered-workspace" => LayoutText.Get("LayeredWorkspace"),
        "working-overlap" => LayoutText.Get("WorkingOverlap"),
        "working-pair" => LayoutText.Get("WorkingPair"), "working-region" => LayoutText.Get("WatchedRegion"),
        "task-vertical-fill" => LayoutText.Get("ReversibleFill"),
        "task-edge" => LayoutText.Get("SharedEdge"), "task-fit" or "working-pair-grow" => LayoutText.Get("ContentFit"), "task-bleed" => LayoutText.Get("EdgeBleed"),
        "task-columns" or "ordered-chain" or "weighted-pair-projection" => LayoutText.Get("KeepColumns"), "rescue" => LayoutText.Get("RescueArea"),
        "edge-row" => LayoutText.Get("EdgeRow"), "stack" => LayoutText.Get("Stack"), "restack" => LayoutText.Get("Restack"),
        "columns" => LayoutText.Get("Columns"), "rows" => LayoutText.Get("Rows"), "grid" => LayoutText.Get("Grid"), "local" => LayoutText.Get("LocalAdjust"), _ => LayoutText.Get("PreservePlacement"),
    };

    private void OnLayoutVerified(LayoutRunObservation observation, IReadOnlyList<WindowSnapshot> snapshot)
    {
        if (observation.Trigger is not ("explicit" or "automatic-gesture" or "automatic-workspace" or "automatic-opening")) return;
        if (_referenceStore.Enabled)
        {
            _recorder.SessionLearning.Verified(observation);
            if (_behaviorMonitor.Learning) _companionReturn.Verified(observation);
        }
        _taskSession.CompleteRequest(observation, observation.Outcome is "observed-match" or "kept-original"
            ? _surfaces.PrepareForLayout(snapshot) : []);
        if (observation.Actual is null || observation.Outcome == "intervened") return;
        if (observation.SubmissionFailures is { Length: > 0 } refused)
        {
            var errors = string.Join(", ", refused.Select(f => f.Win32Error).Distinct());
            _report(LayoutText.Format("PositionRejected", errors));
            return;
        }
        // An empty request has no positions to confirm. Keep its original explanation on screen.
        if (observation.MinimizeTarget.HasValue && observation.MinimizeVerified == false)
        {
            _report(LayoutText.Get("IdleMinimizeUnconfirmed")); return;
        }
        if (observation.Targets.Length == 0 && observation.Layers.Length == 0)
        {
            if (observation.MinimizeVerified == true) _report(LayoutText.Get("IdleMinimizeVerified"));
            return;
        }
        var actual = observation.Actual.Windows;
        var matched = observation.Targets.Count(t => actual.Any(w => w.Id == t.Id && SameRect(w.Rect, t.Target)));
        var description = string.Join(TextCatalog.Culture.TwoLetterISOLanguageName == "zh" ? "、" : ", ", observation.Groups.Select(g => KindName(g.Selected)).Distinct());
        _report(observation.Outcome == "observed-match"
            ? LayoutText.Format("PositionsVerified", description, matched)
            : LayoutText.Format("PositionsPartial", description, matched, observation.Targets.Length));
        if (observation.ApplyNotes.Any(n => n.Contains("未执行") || n.Contains("未套用") || n.Contains("未覆盖")))
            _report(string.Join(" ", observation.ApplyNotes.Select(DisplayNote)));
    }

    private static TaskDisplay[] Displays() => NativeMethods.ReadDisplays()
        .Select(display => new TaskDisplay(display.Handle, display.WorkArea, display.Bounds)).ToArray();
}
