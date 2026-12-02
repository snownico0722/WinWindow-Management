namespace NeatWin.Core;

internal sealed record PointerAim(nint Window, uint ProcessId, PointI Point, long Tick)
{
    // Tick 是最近一次有位移的原始采样时间；等待下一次消息或重复查询都不续期。
    internal const int LifetimeMs = 150;
    internal bool Conflicts(IReadOnlyList<WindowSnapshot> before, IntentLayoutPlan plan)
    {
        if (plan.Moves.Count == 0 && plan.Layers.Count == 0) return false;
        var target = Hit(before, Point);
        if (target == null || target.Handle != Window || target.ProcessId != ProcessId ||
            target.IsForeground || target.IsTopmost || !target.IsManageable) return false;

        // 上一次采样和最新现场之间可能已关闭同组窗口。失效计划由原有提交核验处理。
        foreach (var layer in plan.Layers)
            foreach (var member in layer.FrontToBack)
                if (!before.Any(w => w.Handle == member.Handle && w.ProcessId == member.ProcessId)) return false;

        // 原生提交先改层序再移动窗口。即使终点安全，两个步骤之间也不能把待点击入口盖住。
        if (plan.Layers.Count != 0 && plan.Moves.Count != 0 &&
            Hit(TaskLayoutSession.Project(before, plan with { Moves = [] }), Point)?.Handle != Window) return true;
        var projected = TaskLayoutSession.Project(before, plan);
        var after = Hit(projected, Point);
        // 同一 HWND 仍在光标下也可能已换了控件；移动原点或缩放重排正文都会使原落点不可靠。
        return after?.Handle != Window || after.ProcessId != ProcessId || after.VisualRect != target.VisualRect;
    }

    internal static WindowSnapshot? Hit(IReadOnlyList<WindowSnapshot> desktop, PointI point)
    {
        WindowSnapshot? top = null;
        for (int i = 0; i < desktop.Count; i++)
        {
            var w = desktop[i];
            if ((top == null || w.ZOrder < top.ZOrder) && Contains(w.VisualRect, point) && Contains(w.WorkArea, point))
                top = w;
        }
        return top;
    }

    internal static bool Contains(RectI rect, PointI point) =>
        point.X >= rect.Left && point.X < rect.Right && point.Y >= rect.Top && point.Y < rect.Bottom;
}

// 只对下一次工作区提交提供短时反证。采样与布局线程串行，既不读原生窗口也不自行触发整理。
internal sealed class PointerApproach
{
    private const int PathMs = 120;
    private const int ForecastMs = 65;
    private readonly (PointI Point, long Tick)[] _path = new (PointI, long)[8];
    private int _count;
    private PointerAim? _published;
    private long _publishedAt, _firstIssued;
    private int _validFor;

    internal void Clear()
    {
        _count = 0;
        _published = null;
    }

    internal void Update(PointI point, long sampleTick, IReadOnlyList<WindowSnapshot> desktop) =>
        UpdateCore(point, sampleTick, desktop, null);

    internal void Update(PointI point, long sampleTick, IReadOnlyList<WindowSnapshot> desktop, long publishedTick) =>
        UpdateCore(point, sampleTick, desktop, publishedTick);

    private void UpdateCore(PointI point, long sampleTick, IReadOnlyList<WindowSnapshot> desktop, long? replayPublication)
    {
        if (_count > 0 && sampleTick < _path[_count - 1].Tick)
        {
            Clear();
            return;
        }
        bool duplicate = _count > 0 && point == _path[_count - 1].Point;
        if (duplicate && _published == null) return;
        Sample(point, sampleTick);
        var aim = Predict(desktop, sampleTick);
        // 真实预测完成后才记发布时间。比较点按时间时不能把求解耗时算作提前量。
        long publishedTick = replayPublication ?? Environment.TickCount64;
        if (publishedTick < sampleTick || _published != null && publishedTick < _publishedAt)
        {
            Clear();
            return;
        }
        // 已跨入目标时 Predict 返回实测点。尚在路上时远端落点只在更短的预测窗内有效。
        int lifetime = aim?.Point == point ? PointerAim.LifetimeMs : ForecastMs;
        if (aim == null || publishedTick - aim.Tick > lifetime || duplicate && aim != _published)
        {
            _published = null;
            return;
        }
        if (duplicate) return; // 重复查询可以撤销失效证据，但不能发出一张新预测或延长有效期。
        var previous = Current(publishedTick);
        if (previous == null || previous.Window != aim.Window || previous.ProcessId != aim.ProcessId)
            _firstIssued = publishedTick;
        _publishedAt = publishedTick;
        _validFor = lifetime;
        _published = aim;
    }

    internal long Expires(PointerAim aim) => aim.Tick + _validFor + 1;

    internal PointerAim? Current(long now) =>
        _published != null && now >= _publishedAt && now - _published.Tick <= _validFor ? _published : null;

    internal PointerAim? BeforePress(long tick, out long? firstIssued)
    {
        // 入队的按下事件可能晚于后续采样才派发。宁可缺测，也不回推一次未在点击前发布的预测。
        var aim = tick > _publishedAt ? Current(tick) : null;
        firstIssued = aim == null ? null : _firstIssued;
        return aim;
    }

    internal void Sample(PointI point, long tick)
    {
        if (_count > 0)
        {
            var last = _path[_count - 1];
            if (tick < last.Tick) Clear();
            else if (point == last.Point) return; // 悬停不能续期，也不证明打算点击。
            else if (tick == last.Tick || tick - last.Tick > PathMs) Clear();
        }
        if (_count == _path.Length)
        {
            _count--;
            Array.Copy(_path, 1, _path, 0, _count);
        }
        _path[_count++] = (point, tick);
    }

    internal PointerAim? Predict(IReadOnlyList<WindowSnapshot> desktop, long tick)
    {
        if (_count < 3) return null;
        var last = _path[_count - 1];
        long age = tick - last.Tick;
        if (age < 0 || age > PointerAim.LifetimeMs) return null;
        int start = 0;
        while (last.Tick - _path[start].Tick > PathMs) start++;
        if (_count - start < 3) return null;
        var first = _path[start];
        var foreground = desktop.FirstOrDefault(w => w.IsForeground);
        if (foreground == null || !PointerAim.Contains(foreground.WorkArea, first.Point) ||
            !PointerAim.Contains(foreground.WorkArea, last.Point)) return null;
        var source = PointerAim.Hit(desktop, first.Point);
        if (source != null && source.Handle != foreground.Handle) return null;

        double dx = (double)last.Point.X - first.Point.X, dy = (double)last.Point.Y - first.Point.Y;
        double distance = Math.Sqrt(dx * dx + dy * dy);
        double scale = Math.Max(96u, foreground.Dpi) / 96d;
        long elapsed = last.Tick - first.Tick;
        // 少量像素的抖动、单次跳点、飞速越过桌面都不能授权保护。参数是短距离指向的经验初值。
        if (elapsed < 16 || distance < 16 * scale) return null;
        double speed = distance / elapsed;
        if (speed < .12 * scale || speed > 2.4 * scale) return null;
        double ux = dx / distance, uy = dy / distance;
        int segments = 0;
        for (int i = start + 1; i < _count; i++)
        {
            double sx = (double)_path[i].Point.X - _path[i - 1].Point.X;
            double sy = (double)_path[i].Point.Y - _path[i - 1].Point.Y;
            double length = Math.Sqrt(sx * sx + sy * sy);
            if (length < 2 * scale) continue;
            if (sx * ux + sy * uy < .85 * length) return null;
            segments++;
        }
        if (segments < 2) return null;

        var current = PointerAim.Hit(desktop, last.Point);
        bool arrived = current != null && current.Handle != source?.Handle;
        if (!arrived && age > ForecastMs) return null;
        // 只取射线将要碰到的第一块可见窗口。原窗口遮住的那段轨迹先略过；
        // 一个固定窗若挡在前面，不能穿过它推断更远的后台目标。
        double limit = distance + (arrived ? 0 : Math.Min(80 * scale, 90 * speed));
        double sourceExit = 0;
        if (source != null)
            RaySpan(source.VisualRect.Intersect(source.WorkArea), first.Point, ux, uy, out _, out sourceExit);
        double entry = double.PositiveInfinity, exit = 0;
        WindowSnapshot? target = null;
        for (int i = 0; i < desktop.Count; i++)
        {
            var w = desktop[i];
            if (w.Handle == source?.Handle || w.MonitorHandle != foreground.MonitorHandle ||
                !RaySpan(w.VisualRect.Intersect(w.WorkArea), first.Point, ux, uy, out var near, out var far)) continue;
            if (source != null && w.ZOrder > source.ZOrder) near = Math.Max(near, sourceExit);
            if (near > limit || near >= far || near > entry || near == entry && target != null && target.ZOrder <= w.ZOrder) continue;
            (target, entry, exit) = (w, near, far);
        }
        if (target == null || target.IsForeground || !target.IsManageable || target.IsTopmost || target.NativeUtility ||
            target.IsTransientMenu || target.WorkArea != foreground.WorkArea) return null;

        // 已到达时只认刚跨过入口的实际指针。避免把横穿整扇窗或长期停放解释成一次待点击。
        if (arrived && (current!.Handle != target.Handle || distance - entry > 32 * scale)) return null;
        if (!arrived && (entry < distance || exit - entry < 4 * scale)) return null;
        double inset = entry + Math.Min(6 * scale, (exit - entry) * .5);
        var point = arrived ? last.Point : new PointI((int)Math.Round(first.Point.X + ux * inset),
            (int)Math.Round(first.Point.Y + uy * inset));
        return PointerAim.Hit(desktop, point)?.Handle == target.Handle
            ? new(target.Handle, target.ProcessId, point, last.Tick) : null;
    }

    private static bool RaySpan(RectI rect, PointI origin, double ux, double uy, out double near, out double far)
    {
        near = 0;
        far = double.PositiveInfinity;
        return !rect.IsEmpty && Clip(origin.X, ux, rect.Left, rect.Right, ref near, ref far) &&
            Clip(origin.Y, uy, rect.Top, rect.Bottom, ref near, ref far);
    }

    private static bool Clip(int origin, double direction, int low, int high, ref double near, ref double far)
    {
        if (direction == 0) return origin >= low && origin < high;
        double a = ((double)low - origin) / direction, b = ((double)high - origin) / direction;
        near = Math.Max(near, Math.Min(a, b));
        far = Math.Min(far, Math.Max(a, b));
        return near < far;
    }
}
