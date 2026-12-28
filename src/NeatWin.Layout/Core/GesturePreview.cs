using System.Diagnostics;

namespace NeatWin.Core;

// 拖动期间按预计落点计算遮挡与连续可见区域，供松手时的任务识别和布局求解共用。
internal sealed class GesturePreview
{
    private readonly Dictionary<nint, WindowSnapshot> _windows;
    private readonly ManualWindowGesture _frame;
    private readonly int _drift;
    private readonly WindowSnapshot _moved;
    private readonly IReadOnlyList<VisibleWindow> _visible;
    private readonly bool _full, _rescue;
    internal bool Used { get; private set; }
    internal long SampledAt { get; }

    internal GesturePreview(ManualWindowGesture frame, Dictionary<nint, WindowSnapshot> windows,
        WindowSnapshot moved, bool full, bool rescue, long sampledAt)
    {
        _frame = frame; _moved = moved; SampledAt = sampledAt; _windows = windows;
        _full = full; _rescue = rescue;
        _drift = (int)Math.Ceiling(16 * (moved.Dpi == 0 ? 1 : moved.Dpi / 96d));
        var predicted = windows.Values.OrderBy(w => w.ZOrder).Select(w => w.Handle == moved.Handle
            ? w with { VisualRect = frame.EndRect } : w).ToArray();
        var analyzer = new VisibilityAnalyzer();
        _visible = full ? analyzer.SelectForManualArrange(predicted, rescue) :
            analyzer.SelectVisibleWorkingSet(predicted, includeStackAccess: true);
    }

    internal IReadOnlyList<VisibleWindow>? WorkingSet(ManualWindowGesture release, IReadOnlyList<WindowSnapshot> desktop,
        bool full, bool rescue)
    {
        // 几何即使只差一像素也可能盖住最后一段标题。现场变动、过滤后的成员和采样范围都要重新核对。
        if (!Exact(release) || full != _full || full && rescue != _rescue || desktop.Count != _windows.Count ||
            !Matches(release, desktop, _moved.Handle, SampledAt)) return null;
        var live = desktop.First(w => w.Handle == _moved.Handle);
        Used = true;
        return _visible.Select(v => v.Window.Handle == live.Handle ? v with { Window = live } : v).ToArray();
    }

    internal bool Matches(ManualWindowGesture release, IReadOnlyList<WindowSnapshot> live, nint foreground, long now, long? lastSample = null)
    {
        if (now - (lastSample ?? SampledAt) is < 0 or > 450 || release.WindowHandle != _moved.Handle ||
            release.ProcessId != _moved.ProcessId || foreground != _moved.Handle ||
            release.StartRect != _frame.StartRect || release.WorkArea != _frame.WorkArea ||
            release.Kind != _frame.Kind || !Within(_frame.EndRect, release.EndRect, _drift)) return false;
        int members = 0;
        foreach (var w in live)
        {
            if (w.MonitorHandle != _moved.MonitorHandle) continue;
            members++;
            if (!_windows.TryGetValue(w.Handle, out var prior)) return false;
            if (w.Handle == _moved.Handle)
            {
                if (w.VisualRect != release.EndRect || w with { VisualRect = prior.VisualRect, OuterRect = prior.OuterRect } != prior)
                    return false;
            }
            else if (w != prior) return false;
        }
        return members == _windows.Count;
    }

    internal bool CoversSample(ManualWindowGesture gesture) => gesture.WindowHandle == _frame.WindowHandle &&
        gesture.ProcessId == _frame.ProcessId && gesture.StartRect == _frame.StartRect && gesture.WorkArea == _frame.WorkArea &&
        gesture.Kind == _frame.Kind && Exact(gesture);

    internal bool Exact(ManualWindowGesture gesture) => _frame.EndRect == gesture.EndRect;

    internal static bool Within(RectI a, RectI b, int amount) =>
        Math.Abs(a.Left - b.Left) <= amount && Math.Abs(a.Right - b.Right) <= amount &&
        Math.Abs(a.Top - b.Top) <= amount && Math.Abs(a.Bottom - b.Bottom) <= amount;
}

internal sealed class GesturePreviewDesktop(IReadOnlyList<WindowSnapshot> windows, bool full = false, bool rescue = false)
{
    private WindowSnapshot? _moved;
    private Dictionary<nint, WindowSnapshot>? _monitor;

    internal GesturePreview? Prepare(ManualWindowGesture frame, long sampledAt)
    {
        if (_moved == null)
        {
            _moved = windows.FirstOrDefault(w => w.Handle == frame.WindowHandle && w.IsForeground && w.IsManageable && !w.IsTopmost);
            if (_moved == null) return null;
            _monitor = windows.Where(w => w.MonitorHandle == _moved.MonitorHandle).ToDictionary(w => w.Handle);
        }
        if (_moved.Handle != frame.WindowHandle || _moved.ProcessId == 0 || _moved.ProcessId != frame.ProcessId ||
            _moved.WorkArea != frame.WorkArea) return null;
        return new(frame, _monitor!, _moved, full, rescue, sampledAt);
    }
}

// 一次手势共用一次后台捕获和一个可替换的待算落点。微调时常从新位置退回上一位置，
// 所以额外保留上一张已完成的结果。耗时、有效期都跟各自的几何走。
// No completion callback into the UI, and no native window placement API on this path.
internal sealed class GesturePreviewCache
{
    private sealed record Session(Lazy<GesturePreviewDesktop> Desktop);
    private sealed record Request(Session Session, ManualWindowGesture Frame, long Tick, long Enqueued);
    private readonly object _gate = new();
    private Session? _session;
    private Request? _pending;
    private sealed record Result(GesturePreview Preview, long Tick, double QueueMs, double ComputeMs);
    private Result? _ready, _previous;
    private Task? _worker;
    private bool _attempted;
    private int _replaced;
    internal RecordedGesturePreview LastTake { get; private set; } = new("not-requested");

    internal void Begin(Func<GesturePreviewDesktop> capture)
    {
        lock (_gate)
        {
            _previous = _ready = null; _pending = null;
            _attempted = false; _replaced = 0;
            _session = new(new(capture));
        }
    }

    internal Task Offer(ManualWindowGesture frame, long now)
    {
        lock (_gate)
        {
            if (_session == null) return Task.CompletedTask;
            if (_worker == null && Reuse(frame, now))
            {
                return Task.CompletedTask;
            }
            // 拖动时鼠标事件可能快过求解。只保留最新的待算位置，避免松手后还要等后台算完一串已经经过的坐标。
            if (_pending != null) _replaced++;
            _pending = new(_session, frame, now, Stopwatch.GetTimestamp());
            return _worker ??= Task.Run(Work);
        }
    }

    private bool Reuse(ManualWindowGesture frame, long tick)
    {
        if (_previous?.Preview.CoversSample(frame) == true) (_ready, _previous) = (_previous, _ready);
        if (_ready?.Preview.CoversSample(frame) != true) return false;
        _ready = _ready with { Tick = tick };
        return true;
    }

    private void Work()
    {
        while (true)
        {
            Request work;
            lock (_gate)
            {
                if (_pending == null) { _worker = null; return; }
                work = _pending; _pending = null;
                if (Reuse(work.Frame, work.Tick)) continue;
            }
            long started = Stopwatch.GetTimestamp();
            GesturePreview? candidate = null;
            try
            {
                var desktop = work.Session.Desktop.Value;
                candidate = desktop.Prepare(work.Frame, work.Tick);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Gesture preview unavailable: {ex.Message}");
            }
            lock (_gate)
            {
                if (!ReferenceEquals(work.Session, _session)) continue;
                _attempted = true;
                if (candidate == null) continue;
                // 下一帧还在算时松手，已完成的精确落点仍可用。绝不等待新一帧。
                _previous = _ready;
                _ready = new(candidate, work.Tick, Stopwatch.GetElapsedTime(work.Enqueued, started).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        }
    }

    internal GesturePreview? Take(ManualWindowGesture gesture, IReadOnlyList<WindowSnapshot> live, nint foreground, long now)
    {
        Result? match;
        RecordedGesturePreview result;
        lock (_gate)
        {
            bool previous = _previous?.Preview.CoversSample(gesture) == true;
            match = previous ? _previous : _ready;
            result = new(previous ? "previous" : match != null ? "available" : _pending != null || _worker != null ? "still-pending" :
                _attempted ? "no-candidate" : "not-offered", match?.QueueMs, match?.ComputeMs, Replaced: _replaced);
            _previous = _ready = null; _session = null; _pending = null;
        }
        bool valid = match != null && match.Preview.Matches(gesture, live, foreground, now, match.Tick);
        LastTake = match != null && !valid ? result with { Outcome = "stale-or-different-desktop" } :
            valid && !match!.Preview.Exact(gesture) ? result with { Outcome = "different-position" } : result;
        return valid ? match!.Preview : null;
    }

    internal void Clear()
    {
        lock (_gate) { _session = null; _previous = _ready = null; _pending = null; }
    }
}
