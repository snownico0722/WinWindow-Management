namespace NeatWin.Core;

// 顺序号只在本次进程会话内有效。Tick 是事件发生的单调时刻；窗口属性在通知送达时取得。
internal sealed record DesktopInteraction(string Session, long Sequence, long Tick, string Kind, int WindowId,
    uint ProcessId, string? Handle, string? ClassName = null, RectI? Frame = null, string? Owner = null,
    string? Foreground = null, PointI? Point = null, int? WheelDelta = null, string? Hit = null,
    string? Detail = null, RawWindowIdentity? Identity = null, RectI? CaretClientRect = null, long? DeliveredTick = null, DateTimeOffset? DeliveredAt = null, int Version = 1)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LayerReturnEvidence? LayerReturn { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RecordedPointerPrediction? PointerPrediction { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? ClientClick { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RecordedPointerMotion? PointerMotion { get; init; }
}

internal readonly record struct PointerPathSample(PointI Point, long Tick);
internal sealed record RecordedPointerMotion(PointerPathSample[] Samples, RecordedPointerGeometry? Geometry,
    double? TravelPixels = null, bool Compacted = false, long? Source = null, uint? SourcePid = null,
    uint? SourceDpi = null, MouseMotionFeatures? Features = null, long? ClickSequence = null);
internal sealed record RecordedPointerGeometry(long ObservedTick, RectI Frame, RectI WorkArea, uint Dpi, RectI[] Occluders)
{
    internal static RecordedPointerGeometry? AtPoint(IReadOnlyList<WindowSnapshot> desktop, long? observedTick,
        nint handle, uint pid, PointI point, long eventTick)
    {
        // 调用者传入当时有效的工作区。稳定桌面的几何可以跨几秒复用，窗口变化会使缓存失效。
        if (observedTick is not long observed || eventTick < observed ||
            PointerAim.Hit(desktop, point) is not { } target || target.Handle != handle || target.ProcessId != pid)
            return null;

        var frame = target.VisualRect.Intersect(target.WorkArea);
        return new(observed, target.VisualRect, target.WorkArea, target.Dpi,
            desktop.Where(w => w.ZOrder < target.ZOrder)
                .Select(w => w.VisualRect.Intersect(w.WorkArea).Intersect(frame)).Where(r => !r.IsEmpty).ToArray());
    }
}

// 实际命中的物理根窗与按下坐标沿用事件外层字段。没有真实根窗时保留样本，但不能评判对错。
internal sealed record RecordedPointerPrediction(string Outcome, string? PredictedHandle = null,
    uint? PredictedProcessId = null, PointI? PredictedPoint = null, long? SampleTick = null,
    long? FirstIssuedTick = null, long? LeadMs = null)
{
    internal static RecordedPointerPrediction AtPress(PointerAim? aim, nint actual, uint pid, long tick, long? issuedTick)
    {
        bool labeled = actual != 0 && pid != 0;
        if (aim == null || aim.Window == 0 || aim.ProcessId == 0 || issuedTick is not long first ||
            first >= tick || aim.Tick > tick || tick - aim.Tick > PointerAim.LifetimeMs)
            return new(labeled ? "abstained" : "unlabeled");

        // 连续更新同一目标时，提前量从首次实际发布算起，最后一个原始采样时间单独保留。
        bool hit = aim.Window == actual && aim.ProcessId == pid;
        return new(labeled ? (hit ? "hit" : "miss") : "unlabeled", $"0x{aim.Window:X}",
            aim.ProcessId, aim.Point, aim.Tick, first, tick - first);
    }
}

public sealed record ReadingInteraction(double Scrolling, double CaretMotion, long? ScrollEvent, long? CaretEvent, bool RepeatedScroll = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    double KeyboardActivity = 0);

internal readonly record struct PointerObservation(string Kind, nint Target, uint TargetPid, nint Hit, nint Foreground,
    PointI Point, int? Delta, long Tick);

internal sealed record ContextPress(nint Root, uint Pid, PointI Point, long Tick, long Sequence, long? ReleaseSequence = null);

// 归一化用户实测的 4x4 窗口内交互热区，保留均匀底噪避免偶然未触及的正文格权重归零。
internal static class UserCellWeights
{
    internal const int GridCount = 16;
    private const double UniformFloor = 0.20;

    internal static bool IsValid(IReadOnlyList<double>? values)
    {
        if (values is not { Count: GridCount }) return false;
        double sum = 0;
        for (int i = 0; i < GridCount; i++)
        {
            double v = values[i];
            if (!double.IsFinite(v) || v < 0) return false;
            sum += v;
        }
        return double.IsFinite(sum) && sum > 1e-6;
    }

    internal static double[]? Normalize(IReadOnlyList<double>? raw, double uniformFloor = UniformFloor)
    {
        if (!IsValid(raw)) return null;
        uniformFloor = Math.Clamp(uniformFloor, 0, 0.5);
        double sum = 0;
        for (int i = 0; i < GridCount; i++) sum += raw![i];
        var normalized = new double[GridCount];
        double baseCell = uniformFloor / GridCount;
        double empiricalScale = (1 - uniformFloor) / sum;
        for (int i = 0; i < GridCount; i++)
            normalized[i] = baseCell + raw![i] * empiricalScale;
        return normalized;
    }

    internal static int CellOf(RectI frame, PointI screenPoint)
    {
        if (frame.Width < 80 || frame.Height < 60 ||
            screenPoint.X < frame.Left || screenPoint.X >= frame.Right ||
            screenPoint.Y < frame.Top || screenPoint.Y >= frame.Bottom) return -1;
        // 与 WindowExposure.Cell 使用相同的整数格界，避免奇数像素大小下边界错一格。
        int col = (int)((((long)screenPoint.X - frame.Left + 1) * 4 - 1) / frame.Width);
        int row = (int)((((long)screenPoint.Y - frame.Top + 1) * 4 - 1) / frame.Height);
        return row * 4 + col;
    }
}

// 每次求解只读取当时已发生的输入。静默后权重自动衰减，无定时排布，也不把系统挪窗当作用户偏好。
internal sealed class DesktopInteractionHistory
{
    private const long CellSessionHorizonMs = 4 * 60 * 60_000L;
    private const double MinimumCellEvidence = 4.0;

    private sealed class Use
    {
        internal (long Tick, long Sequence)? Scroll, Caret;
        internal long? PreviousCaret, PreviousScroll;
        internal RectI? CaretRect;
        internal long? KeyboardTick, PreviousKeyboardTick;
        internal double[]? Cells;
        internal double CellSamples;
        internal long LastCellTick;
        internal long Last => Math.Max(LastCellTick, Math.Max(KeyboardTick ?? 0, Math.Max(Scroll?.Tick ?? 0, Caret?.Tick ?? 0)));

        internal void AddCell(int cell, double weight, long tick)
        {
            if (cell is < 0 or >= UserCellWeights.GridCount || weight <= 0) return;
            if (Cells != null && tick < LastCellTick) return;
            if (Cells == null || tick - LastCellTick > CellSessionHorizonMs)
            {
                Cells = new double[UserCellWeights.GridCount];
                CellSamples = 0;
            }
            for (int i = 0; i < Cells.Length; i++) Cells[i] *= 0.985;
            Cells[cell] += weight;
            CellSamples = Math.Min(256, CellSamples * 0.985 + weight);
            LastCellTick = tick;
        }
    }

    private readonly Dictionary<(nint, uint), Use> _uses = [];
    private ContextPress? _context;

    internal void Pointer(string kind, nint root, uint pid, long tick, long sequence, PointI point, RectI? frame = null, bool clientClick = false)
    {
        if (kind == "right-down") _context = new(root, pid, point, tick, sequence);
        if (kind == "right-up" && _context is { } down)
        {
            // 长按后松开也可能打开菜单，右键拖动游戏视角则不能遗留菜单意图。
            // 有些菜单在按下时就生成自己的 HWND，松开会命中菜单；原纸片仍由按下事件标识。
            _context = down.Pid == pid && Math.Abs((long)point.X - down.Point.X) <= 8 &&
                Math.Abs((long)point.Y - down.Point.Y) <= 8 ? down with { Tick = tick, ReleaseSequence = sequence } : null;
        }
        if (kind == "left-down" || kind == "middle-down") _context = null;
        if (kind is "wheel" or "horizontal-wheel")
        {
            var use = Get(root, pid);
            use.PreviousScroll = use.Scroll?.Tick;
            use.Scroll = (tick, sequence);
            if (frame is { } box) use.AddCell(UserCellWeights.CellOf(box, point), 0.75, tick);
        }
        else if (clientClick && kind is ("left-down" or "right-down") && frame is { } box)
        {
            Get(root, pid).AddCell(UserCellWeights.CellOf(box, point), 1.0, tick);
        }
    }

    internal void CaretMoved(nint root, uint pid, long tick, long sequence, RectI clientRect,
        RectI? rootFrame = null, PointI? screenCaret = null)
    {
        var use = Get(root, pid);
        if (use.CaretRect == clientRect) return;
        use.CaretRect = clientRect;
        use.PreviousCaret = use.Caret?.Tick;
        use.Caret = (tick, sequence);
        if (rootFrame is { } box && screenCaret is { } pt)
            use.AddCell(UserCellWeights.CellOf(box, pt), 0.90, tick);
    }

    internal void KeyboardInput(nint root, uint pid, long tick)
    {
        if (root == 0 || pid == 0) return;
        var use = Get(root, pid);
        if (tick <= use.KeyboardTick) return;
        use.PreviousKeyboardTick = use.KeyboardTick;
        use.KeyboardTick = tick;
    }

    internal void ResetKeyboardInput()
    {
        foreach (var use in _uses.Values) use.KeyboardTick = use.PreviousKeyboardTick = null;
    }

    private Use Get(nint root, uint pid)
    {
        var key = (root, pid);
        if (_uses.TryGetValue(key, out var use)) return use;
        if (_uses.Count >= 256) _uses.Remove(_uses.MinBy(e => e.Value.Last).Key);
        return _uses[key] = new();
    }

    internal Dictionary<nint, ReadingInteraction> Read(IReadOnlyList<WindowSnapshot> windows, long now)
    {
        var result = new Dictionary<nint, ReadingInteraction>();
        foreach (var w in windows)
        {
            if (!_uses.TryGetValue((w.Handle, w.ProcessId), out var use)) continue;
            // 滚轮有明确目标；插入点首次出现也可能只是获得焦点，至少两次位置事件才作为连续操作的弱证据。
            double scroll = Strength(use.Scroll?.Tick, now, 1800);
            double caret = use.Caret?.Tick - use.PreviousCaret is > 0 and <= 1100 && w.IsForeground
                ? Strength(use.Caret?.Tick, now, 1400) : 0;
            double keyboard = w.IsForeground && use.KeyboardTick - use.PreviousKeyboardTick is > 0 and <= 1100
                ? Strength(use.KeyboardTick, now, 1400) : 0;
            if (scroll + caret + keyboard > 0)
                result[w.Handle] = new(scroll, caret, scroll > 0 ? use.Scroll?.Sequence : null, caret > 0 ? use.Caret?.Sequence : null,
                    scroll > 0 && use.Scroll?.Tick - use.PreviousScroll is > 0 and <= 1600, KeyboardActivity: keyboard);
        }
        return result;
    }

    // 读取本会话积累的窗口内 4x4 真实交互分布，仅在观测样本充足时输出，不猜测未交互窗口。
    internal Dictionary<nint, double[]>? ReadCellWeights(IReadOnlyList<WindowSnapshot> windows, long now)
    {
        Dictionary<nint, double[]>? result = null;
        foreach (var w in windows)
        {
            if (!_uses.TryGetValue((w.Handle, w.ProcessId), out var use) ||
                use.Cells == null || use.CellSamples < MinimumCellEvidence ||
                now < use.LastCellTick || now - use.LastCellTick > CellSessionHorizonMs) continue;
            if (UserCellWeights.Normalize(use.Cells) is { } weights)
                (result ??= [])[w.Handle] = weights;
        }
        return result;
    }

    private static double Strength(long? then, long now, int duration) =>
        then is long t && now >= t ? Math.Max(0, 1 - (now - t) / (double)duration) : 0;

    internal ContextPress? ContextAt(long now) =>
        _context is { } press && now - press.Tick is >= 0 and <= 900 ? press : null;

    internal void Retire(nint root)
    {
        foreach (var k in _uses.Keys.Where(k => k.Item1 == root).ToArray()) _uses.Remove(k);
        if (_context?.Root == root) _context = null;
    }
    internal void Clear() { _uses.Clear(); _context = null; }
}
