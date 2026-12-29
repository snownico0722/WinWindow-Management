using System.Windows.Threading;
using NeatWin.Core;
using NeatWin.Reference;
using NeatWin.Recording;
using NeatWin.Windows;

namespace NeatWin.App;

/// <summary>Requested targets are not evidence of successful placement.</summary>
internal sealed class LayoutRunJournal : IDisposable
{
    private readonly Func<IReadOnlyList<WindowSnapshot>> _capture;
    private readonly LayoutDiagnosticWriter _writer;
    private readonly Action<LayoutDiagnostic>? _diagnosticObserver;
    internal bool WantsDiagnostic => _recorder?.CanWriteDiagnostics == true || _recorder?.SnapshotWantsGestures?.Invoke() == true;
    internal void Note(string stage, LayoutScheduleEvent? schedule = null, object? detail = null, long? tick = null)
    {
        if (!WantsDiagnostic) return;
        var entry = new LayoutDiagnostic(_session, tick ?? Environment.TickCount64, DateTimeOffset.UtcNow, stage,
            schedule?.Id, schedule?.Attempt, detail);
        _diagnosticObserver?.Invoke(entry);
        if (_recorder?.CanWriteDiagnostics == true) _writer.Enqueue("layout-lifecycle", entry);
    }
    internal void Schedule(LayoutScheduleEvent entry) => Note(entry.Stage, entry,
        new { entry.Started, entry.Cause, entry.Due, entry.Decision, entry.ChangeEvents, entry.OmittedChanges, entry.PointerRetries, entry.ReleaseTiming }, entry.Tick);
    internal bool SaveTiming(WorkspaceTimingProfile profile) => _writer.Enqueue("workspace-timing", profile);
    internal object FlushDiagnostics() { _writer.Flush(); return _writer.Coverage(); }
    internal void ResetDiagnostics() => _writer.Reset();
    private readonly ObservationIdentityTracker _identity;
    private readonly string _session;
    private readonly RecorderSession? _recorder;
    private readonly Action<LayoutRunObservation>? _snapshotObserver;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly List<Pending> _pending = [];
    private Followup? _followup;
    private sealed record Followup(LayoutScheduleEvent Schedule, string RequestId, long Started,
        long Epoch, HashSet<long> Windows, long Foreground);
    private const int FollowupWindowMs = 30_000;

    internal void EndFollowup(string reason)
    {
        if (_followup is not { } followup) return;
        _followup = null;
        Note("followup-ended", followup.Schedule, new { followup.RequestId, followup.Started, Reason = reason });
    }
    internal void ObserveFollowup(string kind, nint handle, object? evidence = null, long? tick = null)
    {
        if (_followup is not { } followup) return;
        long now = tick ?? Environment.TickCount64;
        if (_recorder?.RecordingEpoch != followup.Epoch || !WantsDiagnostic) { EndFollowup("observation-changed"); return; }
        if (now < followup.Started) return;
        if (now - followup.Started > FollowupWindowMs) { EndFollowup("window-complete"); return; }
        long window = handle.ToInt64();
        if (kind == "focus")
        {
            if (window == followup.Foreground) return;
            _followup = followup with { Foreground = window };
        }
        bool related = followup.Windows.Contains(window);
        if (kind is "focus" or "undo" || related)
            Note("followup-" + kind, followup.Schedule, new { followup.RequestId, Window = window, Related = related,
                ElapsedMs = now - followup.Started, Evidence = evidence }, now);
        if (kind == "focus" && !related) EndFollowup("focus-left-observed-windows");
    }
    internal event Action<LayoutRunObservation, IReadOnlyList<WindowSnapshot>>? Completed;
    internal event Action? ReplanAroundBlockedWindow;
    internal WindowPlacementFeedback Feedback { get; } = new();
    internal LayoutRunJournal(Func<IReadOnlyList<WindowSnapshot>> capture, IntentReferenceStore store, RecorderSession? recorder = null,
        Action<LayoutRunObservation>? snapshotObserver = null, Action<LayoutDiagnostic>? diagnosticObserver = null)
    {
        _capture = capture; _writer = new(store); _recorder = recorder; _diagnosticObserver = diagnosticObserver;
        _snapshotObserver = snapshotObserver;
        _identity = recorder?.Identity ?? new ObservationIdentityTracker();
        _session = recorder?.SessionId ?? Guid.NewGuid().ToString("N");
        _timer.Tick += OnTick;
    }

    private void OnTick(object? sender, EventArgs e) => CompleteDue(Environment.TickCount64);

    internal void MarkGesture(nint handle)
    {
        Feedback.Forget(handle);
        foreach (var pending in _pending)
            if (pending.Handles.Contains(handle)) pending.Intervened = true;
    }

    internal string? Record(IReadOnlyList<WindowSnapshot> before, LayoutApplication application, string trigger,
        IntentLayoutPlan? baseline = null, IntentLayoutPlan? proposal = null, IntentLayoutPlan? scored = null,
        TaskLayoutContext? context = null, SmartTidyStrength? strength = null, bool? fullDesktop = null, bool allowReplan = false, string? undoOfRequest = null,
        ManualWindowGesture? releaseInput = null, bool reusedPreview = false, long? openingTick = null, PlacementShadowReplay? shadow = null,
        Func<IReadOnlyList<WindowSnapshot>, IReadOnlyList<WindowSnapshot>>? layoutView = null,
        LayoutScheduleEvent? schedule = null, RecordedLayoutInput? input = null, LayoutStageTiming? stageTiming = null,
        bool deferred = false, Func<IntentLayoutPlan>? diagnosticBaseline = null)
    {
        try
        {
            long diagnosticStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            long submissionRecordedAt = Environment.TickCount64;
            var plan = application.Plan;
            var frame = _recorder?.Capture(before) ?? _identity.Capture(before);
            var ids = before.ToDictionary(w => w.Handle, w => _identity.Id(w));
            if (input != null) input = input with { WindowIds = input.Desktop.Select(w => ids[w.Handle]).ToArray() };
            var targets = plan.Moves.Select(m => new PlannedWindow(ids[m.Window.Handle], m.TargetVisualRect)).ToArray();
            var layers = plan.Layers.Select(l => l.FrontToBack.Select(w => ids[w.Handle]).ToArray()).ToArray();
            var groups = plan.Groups.Select(g => new PlannedGroup(g.Handles.Select(h => ids[h]).ToArray(),
                g.Selected, g.StackEvidence, g.Candidates, g.Task, g.AxisCoverage, g.Portfolio)).ToArray();
            ProjectedPlan? Project(IntentLayoutPlan? p) => p == null ? null : new(
                p.Moves.Select(m => new PlannedWindow(ids[m.Window.Handle], m.TargetVisualRect)).ToArray(),
                p.Layers.Select(l => l.FrontToBack.Select(w => ids[w.Handle]).ToArray()).ToArray(),
                p.Groups.Select(g => g.Selected).ToArray());
            var refused = application.Failures.Select(f => new RejectedWindowMove(ids[f.Move.Window.Handle],
                f.Move.TargetVisualRect, f.Win32Error)).ToArray();
            RecordedGestureTiming? timing = null;
            if (releaseInput?.ReleasedTick is long release && ids.TryGetValue(releaseInput.WindowHandle, out int windowId) &&
                before.Any(w => w.Handle == releaseInput.WindowHandle && w.ProcessId == releaseInput.ProcessId))
            {
                long? Elapsed(long? tick) => tick >= release ? tick - release : null;
                timing = new(windowId, reusedPreview, Elapsed(application.FirstGeometrySubmittedTick), Elapsed(application.GestureWindowSubmittedTick));
            }
            var scene = scored?.Scene ?? proposal?.Scene;
            var execution = WantsDiagnostic ? Execution(application, proposal ?? plan, ids) : null;
            bool hasSubmission = targets.Length > 0 || layers.Length > 0 || application.MinimizeRequested != null;
            string outcome = deferred ? "deferred" : application.Guard != null ? "guarded" :
                refused.Length > 0 ? "submission-failed" : hasSubmission ? "requested-not-yet-verified" :
                proposal is { Moves.Count: > 0 } or { Layers.Count: > 0 } ? "no-submission" : "kept-original";
            if (stageTiming != null)
                stageTiming = stageTiming with { SnapshotObservationMs = System.Diagnostics.Stopwatch.GetElapsedTime(diagnosticStarted).TotalMilliseconds };

            var observation = new LayoutRunObservation(LayoutRunObservation.CurrentVersion, _session, Guid.NewGuid().ToString("N"), trigger,
                frame, targets, layers, groups, null, outcome,
                application.Notes, Project(baseline), Project(proposal), Project(scored), context?.Rules,
                context == null ? null : RecordedTaskSignals.From(context, ids, before), strength, fullDesktop, refused.Length == 0 ? null : refused,
                application.MinimizeRequested is { } minimized ? ids[minimized.Handle] : null, UndoOfRequest: undoOfRequest, GestureTiming: timing,
                OpeningToFirstGeometrySubmitMs: openingTick is long activated && application.FirstGeometrySubmittedTick is long submitted && submitted >= activated
                    ? submitted - activated : null,
                SceneEffects: scene?.Effects(TaskLayoutSession.Project(before, plan), h => ids[h]), ShadowReplay: shadow?.Report(ids),
                LayoutId: schedule?.Id, Attempt: schedule?.Attempt, Input: input, Timing: stageTiming, Execution: execution,
                SubmitGuard: application.Guard, PreflightMs: application.PreflightMs, LayersMs: application.LayersMs, GeometryMs: application.GeometryMs);
            _snapshotObserver?.Invoke(observation);
            var epoch = _recorder?.RecordingEpoch ?? 0;
            // 原本诊断的基线二次求解会占用下次操作的消息循环。只在后台写盘时计算一次。
            Lazy<(ProjectedPlan? Plan, double Ms)>? background = diagnosticBaseline == null ? null : new(() =>
            {
                long baselineStart = System.Diagnostics.Stopwatch.GetTimestamp();
                ProjectedPlan? result = null;
                try { result = Project(diagnosticBaseline()); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"Layout diagnostic baseline unavailable: {ex.Message}"); }
                return (result, System.Diagnostics.Stopwatch.GetElapsedTime(baselineStart).TotalMilliseconds);
            });
            var recorded = TryAppend(observation, epoch, background);
            // Applied 自行检查录制或本机感知权限。未开诊断也要在内存中关联这次系统位移，避免误学回拖。
            _recorder?.BeginLearningRequest(observation.RequestId);
            if (plan.Moves.Count > 0 || trigger == "undo")
                _recorder?.Applied(observation.RequestId, trigger, application, submissionRecordedAt);
            if (deferred) return observation.RequestId;
            if (hasSubmission)
            {
                EndFollowup("next-submission");
                if (schedule is { } followed && WantsDiagnostic)
                {
                    var foreground = context?.Focus?.Main ?? before.FirstOrDefault(w => w.IsForeground)?.Handle ?? 0;
                    var related = application.Plan.Moves.Select(m => m.Window.Handle.ToInt64())
                        .Concat(application.Plan.Layers.SelectMany(o => o.FrontToBack).Select(w => w.Handle.ToInt64())).ToHashSet();
                    related.Add(foreground.ToInt64());
                    if (context?.Focus is { Companion: not 0 } focus) related.Add(focus.Companion.ToInt64());
                    _followup = new(followed, observation.RequestId, submissionRecordedAt, epoch, related, foreground.ToInt64());
                    Note("followup-started", followed, new { observation.RequestId, Windows = related, Started = submissionRecordedAt });
                }
            }
            if (_pending.Count >= 8)
            {
                Missing(_pending[0], "verification-overflow");
                _pending.RemoveAt(0);
            }
            if (targets.Length > 0 || layers.Length > 0 || application.MinimizeRequested != null)
                foreach (var old in _pending) old.Intervened = true;
            _pending.Add(new(observation, before.Select(w => w.Handle).ToHashSet(), Environment.TickCount64, epoch,
                recorded, plan.Moves, application.Failures, allowReplan, application.MinimizeRequested)
                { Intervened = application.Interrupted, Scene = scene, LayoutView = layoutView, Baseline = background });
            _timer.Start();
            return observation.RequestId;
        }
        catch { return null; } // Diagnostics must not prevent a layout or an undo.
    }

    private bool TryAppend(LayoutRunObservation observation, long epoch, Lazy<(ProjectedPlan? Plan, double Ms)>? baseline = null)
    {
        if (_recorder is not null && (!_recorder.CanWriteDiagnostics || _recorder.RecordingEpoch != epoch)) return false;
        if (baseline == null) return _writer.Enqueue("plans", observation);
        return _writer.Enqueue("plans", (Func<object>)(() =>
        {
            var result = baseline.Value;
            return observation with { BasePlan = result.Plan ?? observation.BasePlan,
                Timing = observation.Timing is { } timing ? timing with { BaselineMs = result.Ms } : null };
        }));
    }

    internal void CompleteDue(long now)
    {
        foreach (var pending in _pending.Where(p => now - p.Tick >= 600).ToArray())
        {
            try
            {
                var snapshot = _capture();
                var current = snapshot.ToDictionary(w => w.Handle);
                var frame = _recorder?.Capture(snapshot) ?? _identity.Capture(snapshot);
                var requested = pending.Observation;
                // 验证前用户可能已接手。此时坐标不同不能证明目标应用拒绝移动，也不能作为下轮绕开它的依据。
                bool intervened = pending.Intervened || NativeWindowActivity.IsMoving;
                bool blocked = false;
                bool smart = requested.Trigger is "explicit" or "automatic-gesture" or "automatic-workspace" or "automatic-opening";
                if (smart && !intervened)
                {
                    // A successful asynchronous call may still be queued. Check it twice before
                    // treating a completely unchanged rect as an obstacle for the next plan.
                    var unchanged = pending.Moves.Where(m => current.TryGetValue(m.Window.Handle, out var w) &&
                        WindowStateRules.Matches(m.Window, w, m.Window.VisualRect) &&
                        !Near(w.VisualRect, m.TargetVisualRect)).ToArray();
                    if (unchanged.Length > 0 && pending.UnchangedOnFirstRead == null)
                    {
                        pending.UnchangedOnFirstRead = unchanged.Select(m => m.Window.Handle).ToHashSet();
                        continue;
                    }
                    var candidates = unchanged.Where(m => pending.UnchangedOnFirstRead?.Contains(m.Window.Handle) == true)
                        .Concat(pending.Failures.Select(f => f.Move));
                    foreach (var move in candidates)
                        if (current.TryGetValue(move.Window.Handle, out var observed))
                            blocked |= Feedback.BlockUnchanged(move, observed, Environment.TickCount64);
                }

                var matches = requested.Targets.All(t => frame.Windows.Any(w => w.Id == t.Id && Near(w.Rect, t.Target))) &&
                    requested.Layers.All(order => frame.Windows.Where(w => order.Contains(w.Id)).OrderBy(w => w.ZOrder)
                        .Select(w => w.Id).SequenceEqual(order));
                bool? minimized = null;
                if (pending.Minimize is { } leaving)
                {
                    NativeMethods.GetWindowThreadProcessId(leaving.Handle, out var pid);
                    minimized = pid == leaving.ProcessId && NativeMethods.IsIconic(leaving.Handle) &&
                        _identity.Id(leaving) == requested.MinimizeTarget;
                    matches &= minimized.Value;
                }
                if (!intervened && _recorder != null && pending.Epoch == _recorder.RecordingEpoch)
                {
                    foreach (var move in pending.Moves)
                    {
                        var old = move.Window;
                        if (current.TryGetValue(old.Handle, out var w) && old.ProcessId == w.ProcessId && old.Dpi == w.Dpi)
                            _recorder.SizeMemory.Observe(old.VisualRect, move.TargetVisualRect, w.VisualRect,
                                w.Dpi, w.Handle, w.ProcessId, _recorder.TryReadAppKey(w));
                    }
                }
                // 用户已接手或实例消失时只保留实际帧，不把这段差异归给系统的摆放。
                bool comparable = !intervened && !frame.Truncated && !requested.Before.Truncated && pending.Scene != null &&
                    pending.Scene.References.All(g => current.TryGetValue(g.Window.Handle, out var w) &&
                        requested.SceneEffects?.Any(e => e.Rule == g.Rule && e.SubjectId == _identity.Id(w)) == true);
                var working = pending.LayoutView?.Invoke(snapshot) ?? snapshot;
                var execution = requested.Execution?.Select(result =>
                {
                    var window = frame.Windows.FirstOrDefault(w => w.Id == result.Id);
                    var target = requested.Targets.FirstOrDefault(t => t.Id == result.Id)?.Target;
                    var order = requested.Layers.FirstOrDefault(l => l.Contains(result.Id));
                    string Verified(bool match) => intervened ? "intervened" : window == null
                        ? frame.Truncated ? "verification-incomplete" : "window-not-observed"
                        : match ? "observed-match" : "observed-difference";
                    return result with
                    {
                        Actual = window?.Rect, ActualOrder = window?.ZOrder,
                        SizeLimited = !intervened && window != null && target is { } wanted && result.Geometry == "submitted" &&
                            requested.Before.Windows.FirstOrDefault(w => w.Id == result.Id) is { } before
                            ? SizeLimited(before.Rect, wanted, window.Rect) : null,
                        Geometry = target != null && result.Geometry == "submitted" ? Verified(window != null && Near(window.Rect, target.Value)) : result.Geometry,
                        Layer = order != null && result.Layer == "submitted" ? Verified(frame.Windows.Where(w => order.Contains(w.Id))
                            .OrderBy(w => w.ZOrder).Select(w => w.Id).SequenceEqual(order)) : result.Layer,
                    };
                }).ToArray();
                bool hadSubmission = requested.Targets.Length > 0 || requested.Layers.Length > 0 || requested.MinimizeTarget.HasValue;
                var actual = requested with { Actual = frame, Execution = execution,
                    ActualSceneEffects = comparable ? pending.Scene!.Effects(working, h => _identity.Id(current[h])) : null, MinimizeVerified = minimized, Outcome = intervened ? "intervened" :
                    pending.Failures.Count > 0 ? "submission-failed" : !hadSubmission ? requested.Outcome : matches ? "observed-match" : "observed-difference" };
                // Pause/clear stops writes, not the runtime's placement verification. An old
                // completion must not resurrect cleared data or become a new recording session.
                if (pending.Recorded) TryAppend(actual, pending.Epoch, pending.Baseline);
                _snapshotObserver?.Invoke(actual);
                Completed?.Invoke(actual, working);
                if (blocked && pending.AllowReplan) ReplanAroundBlockedWindow?.Invoke();
            }
            catch { Missing(pending, "verification-error"); }
            _pending.Remove(pending);
        }
        if (_followup is { } followup && now - followup.Started >= FollowupWindowMs)
            EndFollowup("window-complete");
        if (_pending.Count == 0 && _followup == null) _timer.Stop();
    }

    // 只识别缩放确实发生，但尺寸向原值截断的实测图形。不能推断是哪一层限制了尺寸。
    private static bool SizeLimited(RectI before, RectI target, RectI actual)
    {
        static bool Bounded(int start, int intended, int result) =>
            result > Math.Min(start, intended) && result < Math.Max(start, intended) && Math.Abs(result - intended) > 3;
        return (Bounded(before.Width, target.Width, actual.Width) && Math.Abs(actual.Height - target.Height) <= 3 ||
                Bounded(before.Height, target.Height, actual.Height) && Math.Abs(actual.Width - target.Width) <= 3 ||
                Bounded(before.Width, target.Width, actual.Width) && Bounded(before.Height, target.Height, actual.Height)) &&
            (Math.Abs(actual.Left - target.Left) <= 3 || Math.Abs(actual.Right - target.Right) <= 3) &&
            (Math.Abs(actual.Top - target.Top) <= 3 || Math.Abs(actual.Bottom - target.Bottom) <= 3);
    }

    private static bool Near(RectI a, RectI b) => WindowStateRules.Near(a, b);
    private static RecordedWindowExecution[] Execution(LayoutApplication application, IntentLayoutPlan proposal,
        IReadOnlyDictionary<nint, int> ids)
    {
        var geometry = application.Plan.Moves.Select(m => m.Window.Handle).ToHashSet();
        var appliedLayers = application.Plan.Layers.SelectMany(l => l.FrontToBack).Select(w => w.Handle).ToHashSet();
        var layers = application.LayerSubmissions.SelectMany(l => l.Order.FrontToBack.Select(w => (w.Handle, Submission: l)))
            .GroupBy(p => p.Handle).ToDictionary(g => g.Key, g => g.Last().Submission);
        var failures = application.Failures.ToDictionary(f => f.Move.Window.Handle, f => f.Win32Error);
        var proposedMoves = proposal.Moves.Select(m => m.Window.Handle).ToHashSet();
        var proposedLayers = proposal.Layers.SelectMany(l => l.FrontToBack).Select(w => w.Handle).ToHashSet();
        return proposedMoves.Union(proposedLayers).Select(handle =>
        {
            var layer = layers.GetValueOrDefault(handle);
            return new RecordedWindowExecution(ids[handle], !proposedMoves.Contains(handle) ? null :
                failures.ContainsKey(handle) ? "native-rejected" : geometry.Contains(handle) ? "submitted" :
                application.Guard ?? application.GeometryGuards.GetValueOrDefault(handle) ?? "guarded",
                !proposedLayers.Contains(handle) ? null : appliedLayers.Contains(handle) ? "submitted" :
                layer is { Outcome: not "submitted" } ? layer.Outcome : application.Guard ?? "order-not-verified",
                failures.TryGetValue(handle, out var error) ? error : null, LayerWin32Error: layer?.Error);
        }).ToArray();
    }

    private void Missing(Pending pending, string reason)
    {
        var observation = pending.Observation with { Outcome = reason,
            Execution = pending.Observation.Execution?.Select(e => e with
            {
                Geometry = e.Geometry == "submitted" ? "verification-missing" : e.Geometry,
                Layer = e.Layer == "submitted" ? "verification-missing" : e.Layer,
            }).ToArray() };
        if (pending.Recorded) TryAppend(observation, pending.Epoch, pending.Baseline);
        // 未能回读也要结束对应的会话等待，避免下一次纯保留始终无法登记。
        Completed?.Invoke(observation, []);
        _snapshotObserver?.Invoke(observation);
    }

    public void Dispose()
    {
        EndFollowup("shutdown");
        _timer.Stop();
        _timer.Tick -= OnTick;
        foreach (var pending in _pending) Missing(pending, "verification-shutdown");
        _pending.Clear();
        _writer.Dispose();
    }
    private sealed class Pending(LayoutRunObservation observation, HashSet<nint> handles, long tick, long epoch, bool recorded,
        IReadOnlyList<TidyMove> moves, IReadOnlyList<WindowMoveFailure> failures, bool allowReplan, WindowSnapshot? minimize)
    {
        internal LayoutRunObservation Observation { get; } = observation;
        internal HashSet<nint> Handles { get; } = handles;
        internal long Tick { get; } = tick;
        internal long Epoch { get; } = epoch;
        internal Lazy<(ProjectedPlan? Plan, double Ms)>? Baseline { get; init; }
        internal bool Recorded { get; } = recorded;
        internal IReadOnlyList<TidyMove> Moves { get; } = moves;
        internal IReadOnlyList<WindowMoveFailure> Failures { get; } = failures;
        internal bool AllowReplan { get; } = allowReplan;
        internal WindowSnapshot? Minimize { get; } = minimize;
        internal HashSet<nint>? UnchangedOnFirstRead { get; set; }
        internal ActiveLayoutScene? Scene { get; init; }
        internal Func<IReadOnlyList<WindowSnapshot>, IReadOnlyList<WindowSnapshot>>? LayoutView { get; init; }
        internal bool Intervened { get; set; }
    }
}
