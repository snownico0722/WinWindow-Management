using System.Windows.Interop;
using System.Windows.Threading;
using NeatWin.Core;
using NeatWin.Windows;
using Microsoft.Win32;

namespace NeatWin.App;

/// <summary>Cheap native notifications; capture/plan/apply only on the owning UI thread.</summary>
internal sealed class WorkspaceAutoTidyMonitor : IDisposable
{
    private const int WorkspacePollMilliseconds = 150;
    private const int OpeningEvidenceDeliveryMs = 450;
    private const int OpeningEvidenceProbeMs = 64;
    private const int ChangedMessage = 0x8000 + 79;
    private readonly Func<bool, IReadOnlyList<WindowSnapshot>> _capture;
    private readonly Func<bool> _busy;
    private readonly ForegroundHistory _focus;
    private readonly AutomaticLayoutScheduler _scheduler;
    private readonly HwndSource _messages;
    private readonly NativeMethods.WinEventProc _callback;
    private readonly List<nint> _hooks = [];
    private readonly Dictionary<nint, nint> _observedStamps = new();
    private WindowSnapshot[] _lastCapturedSnapshot = [];
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(WorkspacePollMilliseconds) };
    private int _messageQueued, _foregroundChanged;
    private long _modeSince;
    private long _openingProbeUntil;
    private LayoutScheduleEvent? _openingRetry;
    private long? _retryOpeningVisit;
    private (long Visit, nint Window, LayoutScheduleEvent Schedule)? _openingProbe;
    private string? _openingStage;
    private readonly Action<LayoutScheduleEvent>? _recordSchedule;
    private readonly Func<bool>? _personalize;
    internal WorkspaceTiming Timing { get; }
    internal Func<long, IReadOnlyList<WindowSnapshot>, MousePhase?>? ReadMousePhase { get; set; }
    internal long NavigationDue(ForegroundHistory.NavigationState? navigation, long now)
    {
        if (navigation is not { Hops.Length: > 0, SettleUntil: > 0 }) return 0;
        var prediction = Timing.Predict(WorkspaceTimingIntent.Navigation, navigation.Hops.Length, _personalize?.Invoke() == true);
        return Math.Min(navigation.SettleUntil, now - navigation.Hops[^1].AgeMilliseconds + prediction.WaitMs);
    }
    private bool _freshCapture, _disposed;
    internal event Action<AutomaticLayoutRequest, IReadOnlyList<WindowSnapshot>>? Requested;
    internal event Action<Exception>? Failed;
    internal event Action? DesktopSwitched;
    internal event Action<nint, long>? ForegroundObserved;
    internal nint WorkingForeground => _scheduler.WorkingForeground;
    internal bool WatchingWorkspace => _hooks.Count != 0;
    internal AutomaticLayoutMode Mode => _scheduler.Mode;
    // 指针采样只读消息线程上最近一次实测的外框和层序；缺少现场时等待正常观察。
    private IReadOnlyList<WindowSnapshot> _observedDesktop = [];
    internal IReadOnlyList<WindowSnapshot> ObservedDesktop
    {
        get => _observedDesktop;
        private set
        {
            _observedDesktop = value;
            ObservedDesktopTick = value.Count == 0 ? null : Environment.TickCount64;
        }
    }
    internal long? ObservedDesktopTick { get; private set; }

    internal WorkspaceAutoTidyMonitor(Func<bool, IReadOnlyList<WindowSnapshot>> capture, Func<bool> busy, ForegroundHistory focus, TaskSurfaces surfaces,
        Func<WindowSnapshot, string, long?>? recordChange = null, Func<bool>? personalize = null,
        Action<LayoutScheduleEvent>? recordSchedule = null, Action<WorkspaceTimingSample>? recordTiming = null)
    {
        _personalize = personalize; _recordSchedule = recordSchedule;
        Timing = new() { RecordSample = recordTiming };
        _scheduler = new() { Surfaces = surfaces, RecordChange = recordChange, Timing = Timing, Personalize = personalize, RecordSchedule = recordSchedule };
        _capture = capture; _busy = busy; _focus = focus; _callback = OnWinEvent;
        _messages = new HwndSource(new HwndSourceParameters("NeatWin.AutomaticLayout")
        {
            ParentWindow = NativeMethods.HwndMessage,
            WindowStyle = 0
        });
        _messages.AddHook(OnMessage);
        _timer.Tick += OnTick;
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.UserPreferenceChanged += OnPreferencesChanged;
    }

    internal bool SetMode(AutomaticLayoutMode mode, bool arrangeNow = false)
    {
        _timer.Stop(); _timer.Interval = TimeSpan.FromMilliseconds(WorkspacePollMilliseconds);
        RemoveHooks();
        ObservedDesktop = [];
        _focus.ResetRestoreMemory(); // 切档期间可能有未观察到的手摆或换屏。
        var baseline = _capture(true);
        _modeSince = Environment.TickCount64;
        _openingProbeUntil = 0; CancelOpeningRetry("mode-reset");
        _scheduler.Reset(mode, baseline, _modeSince);
        _focus.ObserveWorkingSide(baseline, Environment.TickCount64);
        _lastCapturedSnapshot = baseline.ToArray();
        var initialDesktopId = WindowManager.ResolveActiveVirtualDesktopId(baseline);
        if (initialDesktopId != Guid.Empty) _scheduler.SwitchVirtualDesktop(initialDesktopId, baseline, _modeSince);
        _observedStamps.Clear();
        foreach (var window in baseline) _observedStamps[window.Handle] = AutomationGuard.Stamp(window.Handle);
        if (AutomaticLayoutPolicy.WatchesWorkspace(mode) || AutomaticLayoutPolicy.WatchesOpenings(mode))
        {
            // Top-level create/destroy/show/hide/reorder; state/location; foreground; minimize.
            foreach (var (first, last) in new (uint, uint)[] { (0x8000, 0x8004), (0x800A, 0x800B), (3, 3), (0x16, 0x17) })
            {
                var hook = NativeMethods.SetWinEventHook(first, last, 0, _callback, 0, 0,
                    NativeMethods.WinEventOutOfContext | NativeMethods.WinEventSkipOwnProcess);
                if (hook == 0)
                {
                    RemoveHooks(); _scheduler.Reset(AutomaticLayoutMode.Off, _capture(true), Environment.TickCount64);
                    return false;
                }
                _hooks.Add(hook);
            }
            if (!NativeWindowActivity.SuspendsWorkspace(NativeMethods.GetForegroundWindow())) ObservedDesktop = baseline;
            if (arrangeNow && AutomaticLayoutPolicy.WatchesWorkspace(mode)) { _scheduler.RequestCurrent(Environment.TickCount64); _timer.Start(); }
        }
        return true;
    }

    internal void CancelLocalGesture() => _scheduler.CancelLocalGesture();

    internal void GestureStarted(nint handle)
    {
        ObservedDesktop = [];
        _scheduler.GestureStarted(handle);
    }
    internal void GestureCompleted(ManualWindowGesture gesture, IReadOnlyList<WindowSnapshot> releasedDesktop, double? captureMs = null)
    {
        if (_disposed || !AutomaticLayoutPolicy.UsesFullPlanner(Mode)) return;
        _scheduler.GestureCompleted(gesture, Environment.TickCount64);
        if (_scheduler.PendingRelease != null) ObserveAndDispatch(releasedDesktop, captureMs);
        else
        {
            if (WatchingWorkspace)
                ObservedDesktop = NativeWindowActivity.SuspendsWorkspace(NativeMethods.GetForegroundWindow()) ? [] : releasedDesktop;
            if (_scheduler.HasPending) ScheduleNextObservation();
        }
    }
    internal void PointerReleased()
    {
        if (!_disposed && _scheduler.PendingRelease != null) ObserveAndDispatch();
    }

    internal void ApplicationRequested(IReadOnlyList<WindowSnapshot> before, IntentLayoutPlan plan)
    {
        // 即将提交的移动或层序会使旧命中区域失效；不把计划坐标当作应用已接受的位置。
        if (plan.Moves.Count > 0 || plan.Layers.Count > 0) ObservedDesktop = [];
        _scheduler.ApplicationRequested(before, plan, Environment.TickCount64);
    }

    internal void InputResumed(long now)
    {
        _scheduler.InputResumed(now);
        if (_openingRetry is { } retry) _openingRetry = retry with { Due = now };
        if (_scheduler.HasPending || _openingRetry != null)
        {
            _timer.Interval = TimeSpan.FromMilliseconds(AutomaticLayoutScheduler.ReleaseRetryMilliseconds);
            _timer.Start();
        }
    }

    private void CancelOpeningRetry(string reason)
    {
        if (_openingProbe is { } probe)
            _recordSchedule?.Invoke(probe.Schedule with { Tick = Environment.TickCount64, Stage = reason, Due = null });
        _openingProbe = null;
        _openingStage = null;
        if (_openingRetry is { } retry)
            _recordSchedule?.Invoke(retry with { Attempt = retry.Attempt + 1, Tick = Environment.TickCount64, Stage = reason, Due = null });
        _openingRetry = null;
        _retryOpeningVisit = null;
    }

    internal void RequestCurrent(WorkspaceChangeCause cause = WorkspaceChangeCause.Requested, LayoutScheduleEvent? retry = null,
        long? openingVisit = null)
    {
        if (!_disposed && AutomaticLayoutPolicy.WatchesOpenings(Mode))
        {
            if (retry != null)
            {
                _openingRetry = retry;
                _retryOpeningVisit = openingVisit;
                _recordSchedule?.Invoke(retry.Value with { Attempt = retry.Value.Attempt + 1, Tick = Environment.TickCount64, Stage = "retry-queued" });
            }
            ScheduleNextObservation();
            return;
        }
        if (_disposed || !AutomaticLayoutPolicy.WatchesWorkspace(Mode)) return;
        if (cause == WorkspaceChangeCause.None) cause = WorkspaceChangeCause.Requested;
        if (!_scheduler.HasPending || cause != WorkspaceChangeCause.Requested) _scheduler.RequestCurrent(Environment.TickCount64, cause, retry);
        if (retry?.Due == null) _timer.Interval = TimeSpan.FromMilliseconds(AutomaticLayoutScheduler.ReleaseRetryMilliseconds);
        else _timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(retry.Value.Due.Value - Environment.TickCount64,
            AutomaticLayoutScheduler.ReleaseRetryMilliseconds, WorkspacePollMilliseconds));
        _timer.Start();
    }

    private void OnWinEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // Destruction can invalidate HWND before delivery, so membership changes are confirmed
        // by Capture instead of requiring IsWindow here. Child-control/caret events are noise.
        if (_disposed || hwnd == 0 || eventType >= 0x8000 && (idObject != 0 || idChild != 0)) return;
        if (AutomationGuard.IsUtility(hwnd)) return;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == Environment.ProcessId) return;
        if (eventType == 3) Interlocked.Exchange(ref _foregroundChanged, 1);
        Signal();
    }
    private void OnDisplayChanged(object? sender, EventArgs e) => Signal();
    private void OnPreferencesChanged(object sender, UserPreferenceChangedEventArgs e) => Signal();
    private void Signal()
    {
        if (_disposed || !(AutomaticLayoutPolicy.WatchesWorkspace(Mode) || AutomaticLayoutPolicy.WatchesOpenings(Mode)) ||
            Interlocked.Exchange(ref _messageQueued, 1) != 0) return;
        if (!NativeMethods.PostMessage(_messages.Handle, ChangedMessage, 0, 0)) Interlocked.Exchange(ref _messageQueued, 0);
    }
    private nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == ChangedMessage)
        {
            handled = true;
            Interlocked.Exchange(ref _messageQueued, 0);
            if (!_disposed && (AutomaticLayoutPolicy.WatchesWorkspace(Mode) || AutomaticLayoutPolicy.WatchesOpenings(Mode)))
            {
                // 现有位置或层序可能已变，等下一次合并采样再用于命中判断。
                ObservedDesktop = [];
                if (Interlocked.Exchange(ref _foregroundChanged, 0) != 0)
                {
                    // 前台刚换过，短时缓存仍可能指向上一扇窗。下一次观察直接取现场，让进入的窗口尽早获得正确位置。
                    _freshCapture = true;
                    // 任务历史与本线程的前台事件来自两个消息循环，短暂保留观察以接住稍晚到达的创建凭据。
                    if (AutomaticLayoutPolicy.WatchesOpenings(Mode))
                        _openingProbeUntil = Environment.TickCount64 + OpeningEvidenceDeliveryMs;
                }
                // 总是尽早合并原生事件，后续只为预测截止时刻或输入保护重新取样。
                _timer.Interval = TimeSpan.FromMilliseconds(AutomaticLayoutScheduler.ReleaseRetryMilliseconds);
                _timer.Start();
            }
        }
        return 0;
    }
    private void OnTick(object? sender, EventArgs e) => ObserveAndDispatch();

    private void ScheduleNextObservation(long? openingDue = null)
    {
        long now = Environment.TickCount64;
        long? due = _openingRetry?.Due ?? openingDue ?? _scheduler.NextObservation ?? (!_scheduler.HasPending ? Timing.ObserveUntil : null);
        _timer.Interval = TimeSpan.FromMilliseconds(_scheduler.PendingRelease != null
            ? AutomaticLayoutScheduler.ReleaseRetryMilliseconds
            : Math.Clamp((due ?? (now + WorkspacePollMilliseconds)) - now,
                AutomaticLayoutScheduler.ReleaseRetryMilliseconds, WorkspaceTiming.HorizonMs));
        _timer.Start();
    }

    private static bool SameWindowOnInactiveDesktop(WindowSnapshot old) =>
        NativeMethods.GetWindowThreadProcessId(old.Handle, out var pid) != 0 &&
        pid == old.ProcessId && WindowManager.IsOnInactiveVirtualDesktop(old.Handle);

    private void ObserveAndDispatch(IReadOnlyList<WindowSnapshot>? releasedDesktop = null, double? releaseCaptureMs = null)
    {
        try
        {
            if (NativeWindowActivity.SuspendsWorkspace(NativeMethods.GetForegroundWindow()))
            {
                ObservedDesktop = [];
                _freshCapture = true;
                ForegroundObserved?.Invoke(0, Environment.TickCount64);
                CancelOpeningRetry("desktop-focus");
                long now = Environment.TickCount64;
                if (_lastCapturedSnapshot.Any(old => SameWindowOnInactiveDesktop(old)) &&
                    _scheduler.SwitchVirtualDesktop(Guid.Empty, [], now, shellCloakTransition: true))
                {
                    _lastCapturedSnapshot = [];
                    _modeSince = now;
                    _openingProbeUntil = 0;
                    _focus.ResetRestoreMemory();
                    DesktopSwitched?.Invoke();
                }
                _scheduler.Observe([], now, false, desktopFocused: true);
                _timer.Stop();
                return;
            }
            if (releasedDesktop == null && _scheduler.PendingRelease == null && (_busy() || NativeWindowActivity.PointerBusy))
            {
                // Leave the UI thread to the live gesture. Workspace membership and geometry
                // are captured together after release, including independent window changes.
                _scheduler.DeferWorkspaceWhileBusy(Environment.TickCount64);
                _timer.Interval = TimeSpan.FromMilliseconds(32);
                return;
            }
            // While Windows still owns the pointer, retry the inexpensive release guard.
            // A fresh snapshot and normal planning run only when the gesture can execute.
            if (releasedDesktop == null && _scheduler.PendingRelease is { } pending)
            {
                var foreground = NativeMethods.GetForegroundWindow();
                NativeMethods.GetWindowThreadProcessId(foreground, out var pid);
                if (AutomaticLayoutPolicy.ReleaseState(pending, foreground, pid, Environment.TickCount64,
                    _busy() || NativeWindowActivity.PointerBusy) == GestureReleaseState.Wait)
                {
                    _scheduler.ReportReleaseBusy(Environment.TickCount64);
                    ScheduleNextObservation();
                    return;
                }
            }
            long snapshotStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var snapshot = releasedDesktop ?? _capture(_freshCapture);
            double? snapshotMs = releasedDesktop == null ? System.Diagnostics.Stopwatch.GetElapsedTime(snapshotStarted).TotalMilliseconds : releaseCaptureMs;
            if (WatchingWorkspace) ObservedDesktop = snapshot;
            _freshCapture = false;
            // An unexpired property can belong to an earlier layout, including one before a
            // mode switch. Only a NEW stamp attributes an otherwise unknown change to NeatWin;
            // known requested targets are tracked separately by the scheduler through settling.
            var marked = new HashSet<nint>();
            foreach (var window in snapshot)
            {
                var stamp = AutomationGuard.Stamp(window.Handle);
                if (stamp != _observedStamps.GetValueOrDefault(window.Handle) && AutomationGuard.IsMarked(window.Handle))
                    marked.Add(window.Handle);
                _observedStamps[window.Handle] = stamp;
            }
            var present = snapshot.Select(w => w.Handle).ToHashSet();
            foreach (var handle in _observedStamps.Keys.Where(h => !present.Contains(h)).ToArray()) _observedStamps.Remove(handle);
            long tick = Environment.TickCount64;
            bool shellCloakTransition = _lastCapturedSnapshot.Length > 0 &&
                _lastCapturedSnapshot.Any(old => !present.Contains(old.Handle) && SameWindowOnInactiveDesktop(old));
            var activeDesktopId = WindowManager.ResolveActiveVirtualDesktopId(snapshot);
            if (_scheduler.SwitchVirtualDesktop(activeDesktopId, snapshot, tick, shellCloakTransition))
            {
                CancelOpeningRetry("virtual-desktop-switch");
                _modeSince = tick;
                _openingProbeUntil = 0;
                _focus.ResetRestoreMemory();
                DesktopSwitched?.Invoke();
            }
            _lastCapturedSnapshot = snapshot.ToArray();
            ForegroundObserved?.Invoke(snapshot.FirstOrDefault(w => w.IsForeground)?.Handle ?? 0, tick);
            // Navigation quiet time only gates workspace changes. If a release loses focus,
            // the scheduler defers that new task to its own normal workspace observation.
            var navigation = _scheduler.PendingRelease == null ? _focus.NavigationFor(snapshot, tick) : null;
            var mouse = _scheduler.PendingRelease == null ? ReadMousePhase?.Invoke(tick, snapshot) : null;
            long quiet = NavigationDue(navigation, tick);
            int navigationDepth = navigation is { Hops.Length: > 0 } && navigation.Hops[^1].AgeMilliseconds <= WorkspaceTiming.HorizonMs
                ? navigation.Hops.Length : 0;
            var opening = AutomaticLayoutPolicy.WatchesWorkspace(Mode) && navigation == null && _scheduler.PendingRelease == null
                ? _focus.OpeningFor(snapshot, tick) : null;
            var localOpening = AutomaticLayoutPolicy.WatchesOpenings(Mode) ? _focus.NewTaskOpeningFor(snapshot, tick) : null;
            if (localOpening != null && (localOpening.Visit < _modeSince || marked.Contains(localOpening.Incoming.Handle)))
                localOpening = null;
            if ((_openingRetry != null && (localOpening == null || localOpening.Visit != _retryOpeningVisit)) ||
                (_openingProbe is { } active && (localOpening == null || localOpening.Visit != active.Visit ||
                    localOpening.Incoming.Handle != active.Window)))
                CancelOpeningRetry("opening-changed");
            if (localOpening != null && _openingRetry == null && _openingProbe == null)
            {
                var entry = new LayoutScheduleEvent(Guid.NewGuid(), 1, tick, Math.Min(tick, localOpening.Visit), "queued",
                    WorkspaceChangeCause.Membership);
                _openingProbe = (localOpening.Visit, localOpening.Incoming.Handle, entry);
                _recordSchedule?.Invoke(entry);
            }
            // 独立开窗沿用快速路径。只有提交前能确认会影响预计点击时，才沿用一次指针重试。
            bool openingReady = localOpening != null && (_openingRetry?.Due ?? 0) <= tick;
            var request = _scheduler.Observe(snapshot, tick, _busy() || NativeWindowActivity.PointerBusy, marked,
                navigationSettleUntil: quiet, openingReady: opening != null, newTaskOpeningReady: openingReady, navigationDepth: navigationDepth, mouse: mouse);
            if (!snapshot.Any(w => w.IsForeground && _scheduler.Surfaces.IsLocal(w)))
                _focus.ObserveWorkingSide(snapshot, tick);
            if (request?.Trigger == LayoutTrigger.NewTaskOpening)
            {
                var queued = _openingRetry is { } retry ? retry with { Attempt = retry.Attempt + 1 } : _openingProbe?.Schedule;
                if (queued is { } opened)
                    request = request with { Schedule = opened with { Tick = tick, Stage = "dispatch", Due = null } };
                _openingRetry = null;
                _retryOpeningVisit = null;
                _openingProbe = null;
                _openingStage = null;
            }
            else if (_openingProbe is { } held)
            {
                string reason = quiet > tick ? "navigation" : _scheduler.Surfaces.HasOpenMenu(snapshot, _scheduler.WorkingForeground)
                    ? "menu-open" : "opening-input-or-gesture";
                if (_openingStage != reason)
                {
                    _openingStage = reason;
                    _recordSchedule?.Invoke(held.Schedule with { Tick = tick, Stage = reason, Due = quiet > tick ? quiet : null });
                }
            }
            bool openingProbe = request == null && tick < _openingProbeUntil;
            if (_scheduler.HasPending || Timing.ObserveUntil.HasValue || request == null && localOpening != null || openingProbe)
            {
                // 延迟到达的创建证据比学习采样先到期。一次快速探测不会延后已确认的开窗。
                long? openingDue = request == null && localOpening != null && quiet > tick ? quiet :
                openingProbe ? Math.Min(tick + OpeningEvidenceProbeMs, _openingProbeUntil) : null;
                ScheduleNextObservation(openingDue);
            }
            else { _timer.Stop(); _timer.Interval = TimeSpan.FromMilliseconds(WorkspacePollMilliseconds); }
            if (request is not null) Requested?.Invoke(request with { Opening = opening, LocalOpening = localOpening, ObservationMs = snapshotMs }, snapshot);
        }
        catch (Exception ex)
        {
            CancelOpeningRetry("observation-failed");
            _scheduler.Cancel("observation-failed", Environment.TickCount64);
            ObservedDesktop = []; _timer.Stop(); Failed?.Invoke(ex);
        }
    }
    private void RemoveHooks()
    {
        foreach (var hook in _hooks) _ = NativeMethods.UnhookWinEvent(hook);
        _hooks.Clear();
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; CancelOpeningRetry("shutdown"); _scheduler.Cancel("shutdown", Environment.TickCount64); _timer.Stop(); RemoveHooks();
        ObservedDesktop = [];
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        SystemEvents.UserPreferenceChanged -= OnPreferencesChanged;
        _timer.Tick -= OnTick;
        _messages.Dispose();
    }
}
