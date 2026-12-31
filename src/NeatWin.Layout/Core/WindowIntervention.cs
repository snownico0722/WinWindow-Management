namespace NeatWin.Core;

// 每个轴只保留本轮连续干预的起点和最近一次提交值。回到起点或被人接管就结束这一轴。
internal readonly record struct InterventionAxis(int Before, int Applied)
{
    internal static InterventionAxis? Follow(InterventionAxis? previous, int from, int to, bool manual)
    {
        // 应用自行改动或拒绝上次提交时，旧起点失效。未碰的轴继续沿用。
        if (previous?.Applied != from) previous = null;
        if (from == to) return previous;
        if (manual) return null;
        int origin = previous?.Before ?? from;
        return origin == to ? null : new(origin, to);
    }
}

internal readonly record struct WindowIntervention(InterventionAxis? X, InterventionAxis? Y,
    InterventionAxis? Width, InterventionAxis? Height)
{
    internal WindowIntervention Follow(RectI from, RectI to, bool manual = false) => new(
        InterventionAxis.Follow(X, from.X, to.X, manual),
        InterventionAxis.Follow(Y, from.Y, to.Y, manual),
        InterventionAxis.Follow(Width, from.Width, to.Width, manual),
        InterventionAxis.Follow(Height, from.Height, to.Height, manual));

    internal static bool FullHeight(RectI rect, RectI area) =>
        Math.Abs(rect.Top - area.Top) <= 1 && Math.Abs(rect.Bottom - area.Bottom) <= 1;

    internal bool CanDetach(RectI rect, RectI area) => Height is { } h && h.Applied == rect.Height &&
        h.Before > 0 && h.Before < area.Height - 1 && FullHeight(rect, area);

    internal RectI? Detach(RectI start, RectI current, RectI area, uint dpi, PointI press, PointI pointer)
    {
        if (Height is not { } h || start.IsEmpty || area.IsEmpty || !CanDetach(start, area) ||
            current.Width != start.Width || current.Height != start.Height) return null;

        // 横移时容忍手腕下沉。斜向拖动只要明显脱离顶边也能恢复，长距离横移不无限抬高门槛。
        // 同时要求标题栏和鼠标都在下移，避免抖动、回头和仅指针移动时误判。
        double scale = Math.Max(96u, dpi) / 96d;
        double threshold = Math.Clamp(Math.Abs(pointer.X - press.X) * .16, 14 * scale, 44 * scale);
        int down = current.Top - start.Top;
        if (down < threshold || pointer.Y - press.Y < threshold) return null;

        // 优先恢复原高度。原来几乎全高时为本次下移留出余量，深拖最多额外腾出约六分之一屏，
        // 不把长距离搬运解释成想要一扇小窗。保留真实落点、握持位置、现宽和可用的屏外部分。
        int space = Math.Min(area.Height / 6, down + (int)Math.Round(12 * scale));
        return current with { Height = Math.Min(h.Before, area.Height - space) };
    }
}
