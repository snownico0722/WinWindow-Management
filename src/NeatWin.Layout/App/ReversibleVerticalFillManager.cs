using NeatWin.Core;
using NeatWin.Windows;

namespace NeatWin.App;

// 只跟踪本进程提交过的轴。独立窗口数有上限，销毁、切换桌面和关闭功能都会清理，不写入个人档案。
internal sealed class ReversibleVerticalFillManager : IDisposable
{
    private sealed record Entry(WindowSnapshot Window, RectI Last, WindowIntervention Axes,
        (long Started, string Class)? Identity, long DetachedUntil = 0,
        RectI? PendingRestore = null, bool RetryDisplaced = false);
    private sealed record Press(Entry Entry, PointI Point, long Tick, Task<bool> Title);

    private readonly AutoTidyManager _input;
    private readonly Func<bool> _leftHeld;
    private readonly Func<nint, bool> _preserveTextView;
    private readonly Dictionary<nint, Entry> _entries = [];
    private Press? _press;
    private RectI? _submitted;
    private long _lastDeadline;

    internal ReversibleVerticalFillManager(AutoTidyManager input, Func<nint, bool> preserveTextView, Func<bool>? leftHeld = null)
    {
        _input = input;
        _leftHeld = leftHeld ?? (() => (NativeMethods.GetAsyncKeyState(1) & 0x8000) != 0);
        _preserveTextView = preserveTextView;
        input.RestorePointer += OnPress;
        input.GestureProgress += Progress;
    }

    internal void Track(IReadOnlyList<TidyMove> plan, bool enabled, string? cause = null)
    {
        if (!enabled) { Clear(); return; }
        if (plan.Count == 0) return;
        foreach (var move in plan)
        {
            var w = move.Window;
            var target = move.TargetVisualRect;
            var old = _entries.GetValueOrDefault(w.Handle);
            if (old != null && !WindowStateRules.Matches(old.Window, w, w.VisualRect)) old = null;
            if (old != null) old = ObserveRestore(old, w.VisualRect);
            bool retryDisplaced = old?.RetryDisplaced == true && target.Height == w.VisualRect.Height;
            var previous = old?.Axes ?? default;
            if (old?.Identity != null)
                previous = previous.ObserveFullHeight(w.VisualRect, w.WorkArea, w.Dpi, old.RetryDisplaced);
            var axes = previous.Follow(w.VisualRect, target, cause: cause);
            // 后续只调宽或横移时，保留第一次填满之前的高度。用户自己铺满的窗口没有恢复许可。
            var identity = w.IsResizable && w.IsManageable && !w.IsTopmost && w.Owner == 0 &&
                (old?.Identity != null || WindowIntervention.FullHeight(target, w.WorkArea)) &&
                axes.CanDetach(target, w.WorkArea, w.Dpi, retryDisplaced)
                ? old?.Identity ?? WindowManager.RestoreIdentity(w.Handle, w.ProcessId) : null;
            if (old == null && _entries.Count >= 128) _entries.Remove(_entries.Keys.First());
            _entries[w.Handle] = new(w, target, axes, identity,
                old?.Last.Height == target.Height ? old.DetachedUntil : 0, RetryDisplaced: retryDisplaced);
        }
        UpdatePointer();
    }

    internal void Retire(nint handle)
    {
        if (_press?.Entry.Window.Handle == handle) { _press = null; _submitted = null; }
        if (_entries.Remove(handle)) UpdatePointer();
    }

    internal void Clear()
    {
        _entries.Clear();
        _press = null;
        _submitted = null;
        _lastDeadline = 0;
        _input.SetRestorePointer(false);
    }

    public void Dispose()
    {
        _input.RestorePointer -= OnPress;
        _input.GestureProgress -= Progress;
        Clear();
    }

    private void UpdatePointer() => _input.SetRestorePointer(_entries.Values.Any(e => e.Identity != null));

    // 异步提交并不证明目标接受了新高度。只在实际几何到达后消耗旧高度许可；
    // 如果窗口仍全高，下一次明确下拖仍可尝试。无需等待目标线程，也不另外发起搬动。
    private static Entry ObserveRestore(Entry entry, RectI actual)
    {
        if (entry.PendingRestore is not { } target || !WindowStateRules.Near(actual, target)) return entry;
        return entry with { Last = actual, Axes = entry.Axes.Follow(entry.Last, actual, manual: true),
            Identity = null, PendingRestore = null, RetryDisplaced = false };
    }

    // 复用现有手势保护时间。持有记录不等于锁住窗口，明确整理仍有完整权限。
    internal nint[]? Detached(IReadOnlyList<WindowSnapshot> desktop, long now)
    {
        if (now > _lastDeadline) return null;
        List<nint>? held = null;
        bool changed = false;
        foreach (var w in desktop)
        {
            if (!_entries.TryGetValue(w.Handle, out var e) ||
                !WindowStateRules.Matches(e.Window, w, w.VisualRect)) continue;
            var observed = ObserveRestore(e, w.VisualRect);
            if (!ReferenceEquals(e, observed)) { _entries[w.Handle] = observed; changed = true; }
            if (observed.PendingRestore == null && observed.DetachedUntil > now && observed.Identity == null &&
                observed.Last.Height == w.VisualRect.Height)
                (held ??= []).Add(w.Handle);
        }
        if (changed) UpdatePointer();
        return held?.ToArray();
    }

    private void OnPress(PointerObservation input)
    {
        // 普通单击没有移动结束事件。松开就作废，不能让随后的键盘移动借用旧鼠标按下。
        if (input.Kind != "left-up" || !_input.IsGestureInProgress) _ = PointerChangedAsync(input);
    }

    internal Task PointerChangedAsync(PointerObservation input)
    {
        _press = null;
        _submitted = null;
        if (input.Kind != "left-down" || !_entries.TryGetValue(input.Target, out var entry) ||
            entry.Identity == null || input.TargetPid != entry.Window.ProcessId) return Task.CompletedTask;
        if (entry.PendingRestore != null && WindowManager.TryGetVisualRect(input.Target, out var actual))
        {
            var observed = ObserveRestore(entry, actual);
            if (!ReferenceEquals(entry, observed))
            {
                _entries[input.Target] = observed;
                UpdatePointer();
                return Task.CompletedTask;
            }
        }
        // 只预查标题栏。迟到的跨进程结果没有回调，不能在点击、双击或松手之后自行搬窗。
        var point = new NativeMethods.Point { X = input.Point.X, Y = input.Point.Y };
        var title = Task.Run(() => IsTitleBarPoint(input.Target, entry.Last, point));
        _press = new(entry, input.Point, input.Tick, title);
        return title;
    }

    internal void Progress(ManualWindowGesture gesture)
    {
        if (!_submitted.HasValue && _press != null && _leftHeld())
            _submitted = TryRestore(gesture, moving: true);
    }

    // 快拖可能没有中间采样。某些应用还会在原生移动循环结束时重新写回全高，只在真实松手落点补一次。
    internal (RectI Target, string? Cause, bool Confirmed)? Complete(ManualWindowGesture gesture)
    {
        var hwnd = gesture.WindowHandle;
        var assistedTarget = _press?.Entry.Window.Handle == hwnd ? _submitted : null;
        bool assisted = assistedTarget.HasValue;
        var restored = !assisted || gesture.EndRect.Height == gesture.StartRect.Height
            ? TryRestore(gesture, moving: false) : null;
        _press = null;
        _submitted = null;
        if (!_entries.TryGetValue(hwnd, out var entry)) return null;
        if (entry.Window.ProcessId != gesture.ProcessId || entry.Window.WorkArea != gesture.WorkArea)
        {
            Retire(hwnd);
            return null;
        }

        var end = gesture.EndRect;
        // 移动期间的请求只改变高度，最终落点仍由本次手势决定。
        var requested = restored ?? (assistedTarget is { } prior ? end with { Height = prior.Height } : (RectI?)null);
        bool confirmed = requested is { } target && Math.Abs(end.Height - target.Height) <= 2;
        if (!confirmed && requested is { } expected && WindowManager.TryGetVisualRect(hwnd, out var live) &&
            WindowStateRules.Near(live, expected))
        {
            end = live;
            confirmed = true;
        }
        var before = entry.Identity == null ? entry.Axes :
            entry.Axes.ObserveFullHeight(gesture.StartRect, gesture.WorkArea, entry.Window.Dpi, entry.RetryDisplaced);
        var axes = before.Follow(gesture.StartRect, end, manual: true);
        // 拒绝或尚未处理的下拖可能已经离开顶边。保留已授权的全高，但不能把它扩大成新的填满授权。
        bool retryDisplaced = entry.Identity != null && end.Height == gesture.StartRect.Height &&
            (entry.RetryDisplaced || requested.HasValue);
        var until = entry.DetachedUntil;
        if (entry.Identity != null && (requested.HasValue ||
            end.Height != gesture.StartRect.Height && !WindowIntervention.FullHeight(end, gesture.WorkArea)))
            _lastDeadline = until = Environment.TickCount64 + TaskLayoutSession.GestureLifetimeMilliseconds;
        _entries[hwnd] = entry with { Axes = axes, Last = end, DetachedUntil = until,
            PendingRestore = confirmed ? null : requested, RetryDisplaced = retryDisplaced,
            Identity = !confirmed && axes.CanDetach(end, gesture.WorkArea, entry.Window.Dpi, retryDisplaced)
                ? entry.Identity : null };
        UpdatePointer();
        return requested.HasValue ? (confirmed ? end : requested.Value, entry.Axes.Height?.Cause, confirmed) : null;
    }

    private RectI? TryRestore(ManualWindowGesture gesture, bool moving)
    {
        var hwnd = gesture.WindowHandle;
        if (_press is not { } press || press.Entry.Window.Handle != hwnd ||
            !_entries.TryGetValue(hwnd, out var entry) || !ReferenceEquals(press.Entry, entry) ||
            !press.Title.IsCompletedSuccessfully || !press.Title.Result || gesture.PointerSamples.Count == 0 ||
            gesture.Kind != ManualGestureKind.Move || !WindowStateRules.Near(gesture.StartRect, entry.Last)) return null;
        long now = Environment.TickCount64;
        long tick = gesture.ReleasedTick ?? now;
        // 与按下时的外框关联使用相同的两秒窗口。过期的松手消息也不能覆盖后续手摆。
        if (tick - gesture.DurationMilliseconds - press.Tick is < -1 or > 2000 || now - tick is < 0 or > 250) return null;
        var w = entry.Window;
        if (w.ProcessId != gesture.ProcessId || w.WorkArea != gesture.WorkArea ||
            entry.Axes.Detach(gesture.StartRect, gesture.EndRect, w.WorkArea, w.Dpi, press.Point,
                gesture.PointerSamples[^1].Point, entry.RetryDisplaced) is not { } target || _preserveTextView(hwnd)) return null;

        // 阻止跨实例、跨工作区及改变窗口样式后的旧许可。提交只改高度，连水平出屏的位置也原样保留。
        if (!WindowManager.TryGetVisualRect(hwnd, out var current) || current != gesture.EndRect ||
            NativeMethods.GetDpiForWindow(hwnd) != w.Dpi || AutoTidyManager.GetWorkArea(hwnd) != w.WorkArea ||
            NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest) != w.MonitorHandle ||
            WindowManager.VisibleOwner(hwnd) != 0 || WindowManager.IsMaximized(hwnd) ||
            NativeMethods.IsIconic(hwnd) || !NativeMethods.IsWindowVisible(hwnd) ||
            (NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlStyle).ToInt64() & NativeMethods.WsThickFrame) == 0 ||
            (NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64() &
                (NativeMethods.WsExTopmost | NativeMethods.WsExTransparent)) != 0 ||
            !NativeMethods.IsWindowEnabled(hwnd) || !WindowManager.TryGetRect(hwnd, out var outer) ||
            entry.Identity == null || WindowManager.RestoreIdentity(hwnd, w.ProcessId) != entry.Identity ||
            NativeMethods.GetForegroundWindow() != hwnd || _leftHeld() != moving) return null;
        AutomationGuard.Mark(hwnd);
        return NativeMethods.SetWindowPos(hwnd, nint.Zero, 0, 0, outer.Width, outer.Height - current.Height + target.Height,
            NativeMethods.SwpNoMove | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate |
            NativeMethods.SwpNoOwnerZOrder | NativeMethods.SwpAsyncWindowPos) ? target : null;
    }

    private static bool IsTitleBarPoint(
        nint hwnd,
        RectI visualRect,
        NativeMethods.Point cursor)
    {
        if (visualRect.IsEmpty ||
            cursor.X < visualRect.Left || cursor.X >= visualRect.Right ||
            cursor.Y < visualRect.Top || cursor.Y >= visualRect.Bottom ||
            !TryHitTest(hwnd, cursor, out var hitTest))
        {
            return false;
        }

        if (hitTest == NativeMethods.HtCaption)
        {
            return true;
        }

        if (hitTest != NativeMethods.HtClient)
        {
            return false;
        }

        var dpi = Math.Max(96u, NativeMethods.GetDpiForWindow(hwnd));
        var scale = dpi / 96.0;
        var titleBand = Math.Max(44, (int)Math.Round(76 * scale));
        var horizontalInset = Math.Max(10, (int)Math.Round(12 * scale));
        var topOffset = cursor.Y - visualRect.Top;

        return topOffset >= 0 &&
               topOffset <= titleBand &&
               cursor.X - visualRect.Left >= horizontalInset &&
               visualRect.Right - cursor.X >= horizontalInset;
    }

    private static bool TryHitTest(
        nint hwnd,
        NativeMethods.Point cursor,
        out int hitTest)
    {
        var packedPoint = PackPoint(cursor);
        var sent = NativeMethods.SendMessageTimeout(
            hwnd,
            NativeMethods.WmNcHitTest,
            nint.Zero,
            packedPoint,
            NativeMethods.SmtoBlock | NativeMethods.SmtoAbortIfHung,
            40,
            out var result);

        if (sent == nint.Zero)
        {
            hitTest = NativeMethods.HtNowhere;
            return false;
        }

        hitTest = unchecked((int)result);
        return true;
    }

    private static nint PackPoint(NativeMethods.Point point)
    {
        var x = unchecked((ushort)(short)point.X);
        var y = unchecked((ushort)(short)point.Y);
        return unchecked((nint)(int)(x | (y << 16)));
    }
}
