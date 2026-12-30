namespace NeatWin.Core;

// 保留已保存的数值，旧档位只在读入时映射。
public enum AutomaticLayoutMode { Off = 0, AutoFullAssist = 3, Standard = 5 }
public enum LayoutTrigger { Manual, AfterGesture, WorkspaceChange, NewTaskOpening }
[Flags]
public enum WorkspaceChangeCause
{
    None = 0, Focus = 1, Membership = 2, Geometry = 4, Order = 8, WindowState = 16, Requested = 32,
    // Membership 保留给旧记录和调度。能看见成员离开，不足以证明它是关闭、隐藏还是最小化。
    Added = 64, Removed = 128, Restored = 256, ForegroundAdded = 512
}

// 布局记录使用数值编码。保留现有值，避免旧记录的开窗路径发生偏移。
public enum LayoutRoute { ManualAlgorithm = 0, Smart = 2, LocalOpening = 4 }
public sealed record AutomaticLayoutRequest(AutomaticLayoutMode Mode, LayoutTrigger Trigger)
{
    internal double? ObservationMs { get; init; }
    internal LayoutScheduleEvent? Schedule { get; init; }
    internal long[]? ChangeEvents { get; init; }
    internal int OmittedChanges { get; init; }
    public WorkspaceChangeCause Cause { get; init; }
    internal ForegroundHistory.Opening? Opening { get; init; }
    internal ForegroundHistory.NewTaskOpening? LocalOpening { get; init; }
}

internal enum GestureReleaseState { Discard, Wait, Ready }

public static class AutomaticLayoutPolicy
{
    public static AutomaticLayoutMode Read(int? value, bool? legacyEnabled) => value switch
    {
        // 旧松手档沿用标准整理，旧自动平铺配置沿用完整整理。
        1 or 2 or 5 => AutomaticLayoutMode.Standard,
        3 or 4 => AutomaticLayoutMode.AutoFullAssist,
        null when legacyEnabled == true => AutomaticLayoutMode.Standard,
        _ => AutomaticLayoutMode.Off,
    };
    public static bool WatchesWorkspace(AutomaticLayoutMode mode) => mode == AutomaticLayoutMode.AutoFullAssist;
    internal static bool AllowsAutomaticDismissal(AutomaticLayoutMode mode) => mode == AutomaticLayoutMode.AutoFullAssist;
    internal static bool UsesMouseTiming(AutomaticLayoutMode mode) => WatchesWorkspace(mode) || WatchesOpenings(mode);
    internal static bool WatchesOpenings(AutomaticLayoutMode mode) => mode == AutomaticLayoutMode.Standard;
    public static bool UsesFullPlanner(AutomaticLayoutMode mode) => mode is AutomaticLayoutMode.AutoFullAssist or AutomaticLayoutMode.Standard;
    public static LayoutRoute? Route(AutomaticLayoutMode mode, LayoutTrigger trigger) => trigger == LayoutTrigger.Manual
        ? LayoutRoute.ManualAlgorithm
        : mode switch
        {
            AutomaticLayoutMode.Standard when trigger == LayoutTrigger.AfterGesture => LayoutRoute.Smart,
            AutomaticLayoutMode.Standard when trigger == LayoutTrigger.NewTaskOpening => LayoutRoute.LocalOpening,
            AutomaticLayoutMode.AutoFullAssist => LayoutRoute.Smart,
            _ => null,
        };
    // An END event is authoritative about the window-frame gesture. The pointer can still
    // belong to a native move loop, menu or file drag when the event reaches our UI thread.
    internal static GestureReleaseState ReleaseState(ManualWindowGesture gesture, nint foreground, uint pid, long now, bool busy)
    {
        if (foreground == 0 || foreground != gesture.WindowHandle || gesture.ProcessId != 0 && gesture.ProcessId != pid ||
            gesture.ReleasedTick is long released && now - released > 4000) return GestureReleaseState.Discard;
        return busy ? GestureReleaseState.Wait : GestureReleaseState.Ready;
    }

}

/// <summary>
/// Event coalescing and own-action attribution. Pure, deterministic, session-local; neither the
/// quiet interval nor the absence of a correction is a satisfaction label. Times are monotonic ms.
/// </summary>
public sealed class AutomaticLayoutScheduler
{
    public const int SettleMilliseconds = 450;
    internal const int ReleaseRetryMilliseconds = 16;
    public const int MinimumIntervalMilliseconds = 1000;
    private WindowSnapshot[] _observed = [];
    private Guid _currentVirtualDesktop;
    private bool _virtualDesktopInterrupted;
    private readonly Dictionary<Guid, WindowSnapshot[]> _desktopBaselines = [];
    private readonly Dictionary<nint, WindowSnapshot> _own = new();
    private readonly HashSet<nint> _manual = [];
    private long _ownUntil, _settleUntil, _notBefore, _lastChange;
    private bool _pending, _pointerRetry;
    private Guid _id;
    private long _started, _retryDue;
    private int _attempt, _pointerRetries;
    private string? _lastStage;
    internal long? NextObservation { get; private set; }
    internal WorkspaceTiming? Timing { get; init; }
    internal Func<bool>? Personalize { get; init; }
    internal Action<LayoutScheduleEvent>? RecordSchedule { get; init; }

    private void Report(string stage, long now, long? due = null, WorkspaceTimingDecision? decision = null)
    {
        if (stage == _lastStage && due == NextObservation) return;
        _lastStage = stage;
        NextObservation = due;
        RecordSchedule?.Invoke(new LayoutScheduleEvent(_id, _attempt, now, _started, stage, _cause, due, decision)
        {
            ChangeEvents = _changeEvents.Count == 0 ? null : _changeEvents.ToArray(),
            OmittedChanges = _omittedChanges, PointerRetries = _pointerRetries,
            ReleaseTiming = stage == "queued" ? _releaseTiming : null,
        });
    }

    internal void Cancel(string reason, long now)
    {
        if (_pending) Report(reason, now);
        _pending = false;
        Timing?.Cancel(now);
    }

    internal TaskSurfaces Surfaces { get; init; } = new();
    private bool _localForeground, _captureForeground;
    internal nint WorkingForeground => _foreground;
    private LayoutTrigger _trigger;
    private nint _foreground, _dragging;
    private ManualWindowGesture? _release;
    private RecordedReleaseTiming? _releaseTiming;
    private long _queuedAt;
    internal ManualWindowGesture? PendingRelease => _release;
    private WorkspaceChangeCause _cause;
    internal Func<WindowSnapshot, string, long?>? RecordChange { get; init; }
    private readonly List<long> _changeEvents = [];
    private int _omittedChanges;
    private void ClearChangeEvents() { _changeEvents.Clear(); _omittedChanges = 0; }
    private void Evidence(WindowSnapshot window, string change)
    {
        // 只连接经 Normalize、自己动作回声过滤之后实际参与调度的差异。时间上相邻的鼠标输入不是触发源。
        if (!AutomaticLayoutPolicy.WatchesWorkspace(Mode) || RecordChange?.Invoke(window, change) is not long id) return;
        _changeEvents.Add(id);
        if (_changeEvents.Count > 128) { _changeEvents.RemoveAt(0); _omittedChanges++; }
    }
    public AutomaticLayoutMode Mode { get; private set; }
    public bool HasPending => _pending;

    public void Reset(AutomaticLayoutMode mode, IReadOnlyList<WindowSnapshot> snapshot, long now)
    {
        Cancel("mode-reset", now);
        Mode = AutomaticLayoutPolicy.Read((int)mode, false);
        _own.Clear(); _manual.Clear(); _pending = false; _foreground = _dragging = 0; _release = null;
        _cause = WorkspaceChangeCause.None; ClearChangeEvents();
        Surfaces.Reset();
        _currentVirtualDesktop = Guid.Empty;
        _desktopBaselines.Clear();
        _virtualDesktopInterrupted = false;
        _observed = [];
        _observed = Normalize(snapshot); _notBefore = now; _lastChange = now; _settleUntil = now;
    }

    public bool SwitchVirtualDesktop(Guid desktopId, IReadOnlyList<WindowSnapshot> snapshot, long now, bool shellCloakTransition = false)
    {
        bool idChanged = desktopId != Guid.Empty && _currentVirtualDesktop != desktopId;
        if (!idChanged && !shellCloakTransition) return false;
        if (_currentVirtualDesktop != Guid.Empty)
        {
            if (_desktopBaselines.Count >= 16 && !_desktopBaselines.ContainsKey(_currentVirtualDesktop))
                _desktopBaselines.Remove(_desktopBaselines.Keys.First());
            _desktopBaselines[_currentVirtualDesktop] = _observed;
        }
        if (desktopId != Guid.Empty && _currentVirtualDesktop == Guid.Empty && !_virtualDesktopInterrupted)
        {
            // 首次绑定当前虚拟桌面 ID 时只登记基线，不算跨桌面切换。
            _currentVirtualDesktop = desktopId;
            if (!shellCloakTransition)
            {
                _desktopBaselines[desktopId] = _observed;
                return false;
            }
        }
        Cancel("virtual-desktop-switch", now);
        _release = null; _dragging = 0; _manual.Clear(); _own.Clear();
        _cause = WorkspaceChangeCause.None; ClearChangeEvents();
        Surfaces.Reset();
        _currentVirtualDesktop = desktopId;
        _virtualDesktopInterrupted = desktopId == Guid.Empty;
        if (desktopId != Guid.Empty && _desktopBaselines.TryGetValue(desktopId, out var saved))
        {
            _foreground = 0;
            var current = Normalize(snapshot);
            // Windows 可以在切桌面时改变激活窗和层序。先同步这两项，再比较成员和外框。
            var ranks = current.ToDictionary(w => w.Handle, w => w.ZOrder);
            _observed = saved.Select(w => w with { IsForeground = w.Handle == _foreground,
                ZOrder = ranks.GetValueOrDefault(w.Handle, w.ZOrder) }).OrderBy(w => w.ZOrder).ToArray();
        }
        else
        {
            _observed = Normalize(snapshot);
            if (desktopId != Guid.Empty) _desktopBaselines[desktopId] = _observed;
            _notBefore = now; _lastChange = now; _settleUntil = now;
        }
        return true;
    }

    public void RequestCurrent(long now, WorkspaceChangeCause cause = WorkspaceChangeCause.Requested) =>
        RequestCurrent(now, cause, null);

    internal void RequestCurrent(long now, WorkspaceChangeCause cause, LayoutScheduleEvent? retry)
    {
        if (!_pending) ClearChangeEvents();
        if (AutomaticLayoutPolicy.WatchesWorkspace(Mode)) Queue(LayoutTrigger.WorkspaceChange, now, cause, retry);
    }

    internal void DeferWorkspaceWhileBusy(long now)
    {
        Timing?.Cancel(now);
        if (_pending && _release == null)
        {
            if (Timing == null) _lastChange = now;
            Report("input-busy", now);
        }
    }

    internal void ReportReleaseBusy(long now) => Report("gesture-input-busy", now);

    internal void InputResumed(long now)
    {
        if (_pending && _retryDue > now) _retryDue = now;
    }
    internal void CancelLocalGesture()
    {
        _manual.Remove(_dragging);
        _dragging = 0;
        if (_release != null) Cancel("local-gesture-cancelled", Environment.TickCount64);
        _release = null;
    }

    public void GestureStarted(nint handle)
    {
        if (!AutomaticLayoutPolicy.UsesFullPlanner(Mode)) return;
        if (_release != null) Cancel("superseded-by-gesture", Environment.TickCount64);
        _release = null; _dragging = handle;
        if (_manual.Count >= 128) _manual.Clear();
        _manual.Add(handle); _own.Remove(handle);
    }

    public void GestureCompleted(ManualWindowGesture gesture, long now) => GestureCompleted(gesture, now, null);

    internal void GestureCompleted(ManualWindowGesture gesture, long now, RecordedReleaseTiming? timing)
    {
        if (!AutomaticLayoutPolicy.UsesFullPlanner(Mode)) return;
        if (_dragging != 0 && _dragging != gesture.WindowHandle) return;
        _dragging = 0;
        var previous = _observed.FirstOrDefault(w => w.Handle == gesture.WindowHandle);
        if (gesture.StartRect == gesture.EndRect)
        {
            // Intermediate drag geometry was never an independent workspace change. Restore
            // the baseline for this window while retaining unrelated events from the same drag.
            if (previous != null && (gesture.ProcessId == 0 || previous.ProcessId == gesture.ProcessId))
                _observed[Array.IndexOf(_observed, previous)] = previous with { VisualRect = gesture.EndRect };
            _manual.Remove(gesture.WindowHandle);
            return;
        }
        _release = gesture.ProcessId == 0 && previous != null ? gesture with { ProcessId = previous.ProcessId } : gesture;
        _manual.Add(gesture.WindowHandle); _own.Remove(gesture.WindowHandle);
        Queue(LayoutTrigger.AfterGesture, now, started: gesture.ReleasedTick, releaseTiming: timing);
    }

    public void ApplicationRequested(IReadOnlyList<WindowSnapshot> before, IntentLayoutPlan plan, long now)
    {
        if (_pending) Report("superseded-by-submission", now);
        _pending = false; _release = null; _dragging = 0; _manual.Clear(); _observed = Normalize(before);
        // 快速调度允许上一轮的异步回声晚于本次原位决定。原位不覆盖已有的回声归属。
        if (Timing != null && plan.Moves.Count == 0 && plan.Layers.Count == 0) return;
        _own.Clear();
        var targets = plan.Moves.ToDictionary(m => m.Window.Handle, m => m.TargetVisualRect);
        foreach (var window in plan.Moves.Select(m => m.Window).Concat(plan.Layers.SelectMany(l => l.FrontToBack)))
            _own[window.Handle] = window with { VisualRect = targets.GetValueOrDefault(window.Handle, window.VisualRect) };
        _ownUntil = now + 2000; _settleUntil = now + 750;
        // 自己的几何与层级仍由回声识别过滤。真实的新操作不必等上一轮的固定冷却。
        _notBefore = Timing == null ? now + MinimumIntervalMilliseconds : now;
    }

    public AutomaticLayoutRequest? Observe(IReadOnlyList<WindowSnapshot> snapshot, long now, bool busy,
        IReadOnlySet<nint>? markedByNeatWin = null, bool desktopFocused = false, long navigationSettleUntil = 0, bool openingReady = false,
        bool newTaskOpeningReady = false, int navigationDepth = 0, MousePhase? mouse = null, bool restoring = false)
    {
        // 桌面、任务栏和托盘取得焦点时取消待执行动作。采样暂停不等于工作窗口全部关闭。
        if (desktopFocused)
        {
            Cancel("desktop-focus", now); _release = null; _foreground = _dragging = 0; _manual.Clear();
            _cause = WorkspaceChangeCause.None; ClearChangeEvents();
            Surfaces.Reset();
            return null;
        }
        if (!_pending) ClearChangeEvents();
        var priorForeground = _foreground;
        var next = Normalize(snapshot);
        var ignored = new HashSet<nint>();
        var ignoredOrder = new HashSet<nint>();
        foreach (var w in next)
        {
            if (busy && w.Handle == _dragging) { ignored.Add(w.Handle); continue; }
            if (_manual.Contains(w.Handle)) continue;
            if (_own.TryGetValue(w.Handle, out var expected) && expected.ProcessId == w.ProcessId)
            {
                // Permit intermediate/clamped native output briefly, then ignore only echoes of
                // the requested geometry. A later new change on this same window is external.
                if (now < _ownUntil && (now < _settleUntil || WindowStateRules.Near(expected.VisualRect, w.VisualRect)))
                    ignored.Add(w.Handle);
                if (now < _settleUntil) ignoredOrder.Add(w.Handle);
            }
            else if (markedByNeatWin?.Contains(w.Handle) == true)
            {
                ignored.Add(w.Handle); ignoredOrder.Add(w.Handle);
            }
        }
        var changed = UpdateObserved(next, ignored, ignoredOrder);
        // 合并等待期内的变化时，不能将上一扇窗的恢复权限带给刚切到的另一扇窗。
        if (priorForeground != _foreground || changed.HasFlag(WorkspaceChangeCause.ForegroundAdded))
            _cause &= ~(WorkspaceChangeCause.Restored | WorkspaceChangeCause.ForegroundAdded);
        if (restoring && (changed & (WorkspaceChangeCause.ForegroundAdded | WorkspaceChangeCause.Focus)) != 0)
            changed |= WorkspaceChangeCause.Restored;
        else if (restoring && _pending && _release == null &&
            (_cause & (WorkspaceChangeCause.ForegroundAdded | WorkspaceChangeCause.Focus)) != 0)
            _cause |= WorkspaceChangeCause.Restored; // 原生恢复通知可晚于首帧到达，不因此重启等待。
        if (now >= _ownUntil) _own.Clear();
        bool menuOpen = Surfaces.HasOpenMenu(snapshot, _foreground);
        bool learn = Personalize?.Invoke() == true;
        var intent = navigationDepth > 0 ? WorkspaceTimingIntent.Navigation :
            changed.HasFlag(WorkspaceChangeCause.Focus) ? WorkspaceTimingIntent.FocusTransfer : WorkspaceTimingIntent.Structural;
        if (menuOpen || _localForeground || busy) Timing?.Cancel(now);
        else if ((changed & (WorkspaceChangeCause.Focus | WorkspaceChangeCause.Membership)) != 0)
            Timing?.Observe(intent, now, _foreground, learn, navigationDepth);
        else Timing?.Advance(now);
        // 标准档的开窗触发需要独立任务证据。普通前台、层级和几何变化只更新现场。
        if (!restoring && _release == null && AutomaticLayoutPolicy.WatchesOpenings(Mode) && newTaskOpeningReady && !busy && !_localForeground && !menuOpen &&
            now >= navigationSettleUntil)
        {
            const WorkspaceChangeCause arrival = WorkspaceChangeCause.Membership | WorkspaceChangeCause.Added | WorkspaceChangeCause.ForegroundAdded;
            return new(Mode, LayoutTrigger.NewTaskOpening) { Cause = arrival,
                Schedule = new(Guid.NewGuid(), 1, now, now, "dispatch", arrival) };
        }
        if (changed != WorkspaceChangeCause.None)
        {
            if (changed.HasFlag(WorkspaceChangeCause.Focus) && _pending && _pointerRetry)
                Cancel("retry-superseded-by-focus", now);
            _lastIntent = intent;
            if (AutomaticLayoutPolicy.WatchesWorkspace(Mode)) Queue(LayoutTrigger.WorkspaceChange, now, changed);
            else if (_pending) _lastChange = now;
        }
        if (!_pending) return null;
        bool release = _release != null;
        if (_release is { } gesture)
        {
            // Normalize intentionally remembers an excluded foreground for workspace diffs.
            // A release instead needs the actual captured foreground and process identity.
            var active = snapshot.FirstOrDefault(w => w.IsForeground && w.IsManageable && !w.IsTopmost);
            var state = AutomaticLayoutPolicy.ReleaseState(gesture, active?.Handle ?? 0, active?.ProcessId ?? 0, now, busy);
            if (state == GestureReleaseState.Wait) { Report("gesture-input-busy", now); return null; }
            _release = null;
            if (state == GestureReleaseState.Discard)
            {
                _manual.Clear(); Cancel("gesture-focus-or-expiry", now);
                if (AutomaticLayoutPolicy.WatchesWorkspace(Mode) && active != null) Queue(LayoutTrigger.WorkspaceChange, now);
                return null;
            }
        }
        else
        {
            if (busy) { DeferWorkspaceWhileBusy(now); return null; }
            // 临时表面的停留不续期。原任务若已有真实变化，浮层离开即可依据原时钟判断。
            // 菜单关闭后再看邻窗真实剩余的遮挡。已经发生的独立变更仍保留在待处理请求里。
            if (menuOpen || _localForeground && !_captureForeground)
            { Report(menuOpen ? "menu-open" : "local-surface", now); return null; }
            // 已确认的开窗碰撞可以抢在常规静稳期之前处理。导航静默期仍优先，让用户有时间点开下一层内容。
            var decision = Timing?.Predict(navigationDepth > 0 ? WorkspaceTimingIntent.Navigation : _lastIntent, navigationDepth, learn, mouse);
            // 已识别的连续开窗以真实访问时间为锚。后续几何事件只需合并一帧。
            long settleAt = navigationDepth > 0 && navigationSettleUntil > 0
                ? Math.Max(navigationSettleUntil, _lastChange + ReleaseRetryMilliseconds)
                : _lastChange + (decision?.WaitMs ?? SettleMilliseconds);
            // 只等预测点击的重试可以直接重判。
            long due = Math.Max(_retryDue, Math.Max(navigationSettleUntil, openingReady || _pointerRetry ? now : Math.Max(settleAt, _notBefore)));
            if (now < due)
            {
                Report(now < _retryDue ? "pointer-wait" : now < navigationSettleUntil ? "navigation" : now < _notBefore ? "submission-spacing" : "settling", now, due, decision);
                return null;
            }
        }
        Report("dispatch", now, decision: release ? null : Timing?.Predict(navigationDepth > 0 ? WorkspaceTimingIntent.Navigation : _lastIntent, navigationDepth, learn, mouse));
        var schedule = new LayoutScheduleEvent(_id, _attempt, now, _started, "dispatch", _cause)
        {
            PointerRetries = _pointerRetries,
            ReleaseTiming = release && _releaseTiming != null
                ? _releaseTiming with { QueuedToDispatchMs = Math.Max(0, now - _queuedAt) } : null,
        };
        _pending = false; _manual.Clear();
        _notBefore = Timing == null ? now + MinimumIntervalMilliseconds : now;
        var events = _trigger == LayoutTrigger.WorkspaceChange && _changeEvents.Count > 0 ? _changeEvents.ToArray() : null;
        int omitted = events != null ? _omittedChanges : 0;
        ClearChangeEvents();
        return new(Mode, _trigger) { Cause = _cause, Schedule = schedule, ChangeEvents = events, OmittedChanges = omitted };
    }

    private WorkspaceTimingIntent _lastIntent;
    private void Queue(LayoutTrigger trigger, long now, WorkspaceChangeCause cause = WorkspaceChangeCause.Requested,
        LayoutScheduleEvent? retry = null, long? started = null, RecordedReleaseTiming? releaseTiming = null)
    {
        bool start = !_pending || trigger == LayoutTrigger.AfterGesture;
        if (start)
        {
            if (_pending) Report("superseded-by-gesture", now);
            _id = retry?.Id ?? (RecordSchedule == null ? Guid.Empty : Guid.NewGuid());
            _attempt = (retry?.Attempt ?? 0) + 1;
            _started = Math.Min(now, retry?.Started ?? started ?? now);
            _queuedAt = now;
            _releaseTiming = releaseTiming;
            _retryDue = retry?.Due ?? 0;
            _pointerRetry = retry?.Due.HasValue == true;
            _pointerRetries = retry?.PointerRetries ?? 0;
            _lastStage = null;
        }
        _cause = trigger == LayoutTrigger.AfterGesture ? WorkspaceChangeCause.None : (_pending ? _cause | cause : cause);
        if (!_pending || trigger == LayoutTrigger.AfterGesture) _trigger = trigger;
        _pending = true; _lastChange = now;
        if (start) Report(retry == null ? "queued" : "retry-queued", now);
    }

    private WindowSnapshot[] Normalize(IReadOnlyList<WindowSnapshot> snapshot)
    {
        var previous = _observed.FirstOrDefault(w => w.Handle == _foreground);
        Surfaces.Update(snapshot, previous);
        var front = snapshot.FirstOrDefault(w => w.IsForeground);
        _localForeground = front != null && Surfaces.IsLocal(front);
        _captureForeground = front != null && Surfaces.IsCaptureOverlay(front);
        var foreground = _localForeground ? 0 : front?.Handle ?? 0;
        // Activating our own settings, the taskbar or another excluded utility is not a new task.
        if (foreground != 0) _foreground = foreground;
        if (!snapshot.Any(w => w.Handle == _foreground)) _foreground = 0;
        // 输入候选、提示等小型被动浮层仍保留在求解时的真实遮挡快照里。它们自己出现或消失不代表新的工作窗口。
        var relevant = snapshot.Where(w => !Surfaces.IsLocal(w)).Where(w => w.IsManageable || w.SurfaceState != null || w.IsForeground ||
            !w.IsTopmost || w.VisualRect.Intersect(w.WorkArea).Area >= w.WorkArea.Area * .15);
        // 模态卡片会临时禁用宿主，关闭后又启用。两次状态回弹都不代表主窗变成了新的任务。
        var modalHosts = Surfaces.Hosts.Select(w => w.Handle).ToHashSet();
        return relevant.OrderBy(w => w.ZOrder).Select((w, rank) => w with
            { ZOrder = rank, IsForeground = w.Handle == _foreground,
              IsManageable = modalHosts.Contains(w.Handle) && _observed.FirstOrDefault(old =>
                  old.Handle == w.Handle && old.ProcessId == w.ProcessId) is { } prior ? prior.IsManageable : w.IsManageable }).ToArray();
    }

    private WorkspaceChangeCause UpdateObserved(WindowSnapshot[] next, HashSet<nint> ignoreGeometry, HashSet<nint> ignoreOrder)
    {
        var before = _observed;
        var old = before.ToDictionary(w => w.Handle);
        var changed = WorkspaceChangeCause.None;
        for (var i = 0; i < next.Length; i++)
        {
            var w = next[i];
            if (!old.Remove(w.Handle, out var a) || a.ProcessId != w.ProcessId)
            {
                if (a != null) { Evidence(a, "removed"); changed |= WorkspaceChangeCause.Removed; }
                Evidence(w, "added");
                changed |= WorkspaceChangeCause.Membership | WorkspaceChangeCause.Added;
                if (w.IsForeground) changed |= WorkspaceChangeCause.ForegroundAdded;
                continue;
            }
            if (a.IsForeground != w.IsForeground)
            {
                Evidence(w, w.IsForeground ? "focus-gained" : "focus-lost");
                changed |= WorkspaceChangeCause.Focus;
            }
            if (a.WorkArea != w.WorkArea || a.MonitorHandle != w.MonitorHandle || a.Dpi != w.Dpi ||
                a.IsManageable != w.IsManageable || a.IsResizable != w.IsResizable ||
                a.IsTopmost != w.IsTopmost || a.FrameInsets != w.FrameInsets || a.SurfaceState != w.SurfaceState)
            {
                Evidence(w, "state");
                changed |= WorkspaceChangeCause.WindowState;
                continue;
            }
            if (ignoreGeometry.Contains(w.Handle) || a.VisualRect == w.VisualRect) continue;
            if (WindowStateRules.Near(a.VisualRect, w.VisualRect))
            {
                // Keep the last significant rect so slow external movement still accumulates.
                // The planner captures fresh geometry when the request runs.
                next[i] = w with { VisualRect = a.VisualRect };
            }
            else { Evidence(w, "geometry"); changed |= WorkspaceChangeCause.Geometry; }
        }
        if (old.Count != 0) changed |= WorkspaceChangeCause.Membership | WorkspaceChangeCause.Removed;
        foreach (var removed in old.Values) Evidence(removed, "removed");
        _observed = next;
        // Moving a member within our layer block renumbers unrelated windows. Compare their
        // relative sequence, not raw Z ranks; a real external restack still causes a new decision.
        var previousOrder = before.Where(w => !ignoreOrder.Contains(w.Handle)).Select(w => w.Handle);
        var currentOrder = next.Where(w => !ignoreOrder.Contains(w.Handle)).ToArray();
        if (!previousOrder.SequenceEqual(currentOrder.Select(w => w.Handle)))
        {
            // 成员增减本身已有证据；纯层级变化记录相对顺序首次不同的窗口。
            if (!changed.HasFlag(WorkspaceChangeCause.Membership))
            {
                var reordered = previousOrder.Zip(currentOrder).FirstOrDefault(p => p.First != p.Second.Handle);
                if (reordered.Second != null) Evidence(reordered.Second, "order");
            }
            changed |= WorkspaceChangeCause.Order;
        }
        return changed;
    }
}

internal static class LayoutDispatch
{
    internal const string ModelVersion = "Smart v3.17";

    // 自动整理首次启用时，在已有桌面上走一次只读的常用双窗路径，提前承担首次编译成本。
    // 不调用调度器、窗口执行、学习或记录；真实请求永远使用本次的焦点和授权。
    internal static void Warmup(IReadOnlyList<WindowSnapshot> initial, TidyOptions options)
    {
        var sample = initial.Where(w => w.IsManageable && !w.IsTopmost && !w.VisualRect.IsEmpty && !w.WorkArea.IsEmpty)
            .OrderByDescending(w => w.IsForeground).Take(2).ToArray();
        if (sample.Length == 0) return;
        var visible = new VisibilityAnalyzer().SelectVisibleWorkingSet(sample, includeStackAccess: true);
        var first = sample[0].Handle;
        var attention = sample.ToDictionary(w => w.Handle, w => new LayoutAttention(1, 1, 1, 1, w.IsForeground));
        var context = new TaskLayoutContext(Focus: new(first, sample.Length > 1 ? sample[1].Handle : 0, 1),
            Attention: attention, UseWorkingPairs: true) { IsWorkspaceObservation = true, FirstPlacementWindow = first };
        _ = Create(LayoutRoute.LocalOpening, visible, options, null, sample, context with { StandardWorkspace = true });
    }

    internal static IntentLayoutPlan Create(LayoutRoute route, IReadOnlyList<VisibleWindow> visible,
        TidyOptions options, IntentReferenceDocument? reference, IReadOnlyList<WindowSnapshot> desktop, TaskLayoutContext? context)
    {
        if (route == LayoutRoute.LocalOpening)
        {
            if (context == null || (context.StandardWorkspace ? context.FirstPlacementWindow : context.LocalPlacementWindow) == 0)
                return new([], [], []);
            context = context with { VideoHint = null };
        }
        if (context != null)
        {
            if (context.Decision is { Occasion: LayoutOccasion.Restore } restore &&
                (restore.OnlyWindow == 0 || !desktop.Any(w => w.Handle == restore.OnlyWindow && w.IsForeground)))
                return new([], [], []);
            if (context.VideoHint is { } video && !desktop.Any(w =>
                w.Handle == video.WindowHandle && VideoViewportFit.From(w.VisualRect, video) != null))
                context = context with { VideoHint = null };
            context = context.RespectCurrentIntent();
            var scene = ActiveLayoutScene.Resolve(desktop, context);
            context = (scene?.Interpret(context, desktop.FirstOrDefault(w => w.IsForeground)?.Handle ?? 0) ?? context)
                with { Scene = scene };
        }
        if (context?.StandardWorkspace == true) visible = VisibilityAnalyzer.SelectStandardWorkspace(visible);
        if (route == LayoutRoute.Smart && context != null && context.GestureTarget == null &&
            IntentLayoutPlanner.CoupledDivider(visible, desktop, context, options) is { } divider)
            return divider with { Scene = context.Scene };
        var plan = IntentLayoutPlanner.CreateDetailedPlan(visible, options, reference, desktop, context);
        if (context == null) return plan;
        var decision = context.Decision;
        if (context.ReturnAnchors?.GetValueOrDefault(decision.OnlyWindow)?.Restore == null &&
            !plan.PreservesManualEdit && context.VideoHint is { } hint &&
            (decision.OnlyWindow == 0 || decision.OnlyWindow == hint.WindowHandle))
            plan = VideoAspectPostProcessor.Select(visible, desktop, plan, options, context);
        plan = decision.Constrain(plan);
        return context.Scene is { } finalScene ? plan with { Scene = finalScene } : plan;
    }
}
