namespace NeatWin.Core;

/// <summary>
/// A geometry-only prior, NOT an estimate of semantic importance or gaze. Count the union of
/// foreground occluders so three-way overlap is not charged twice. Access and useful exposed
/// width are distinct from total exposed area. When empirical user interaction cell weights exist,
/// WeightedVisible prices occlusion by where the user actually interacts rather than assuming center.
/// </summary>
internal static class OcclusionMetrics
{
    internal const double HorizontalInsetFraction = .18;
    internal const double UsefulHeightFraction = .45;

    internal sealed record Exposure(double Visible, double CenterVisible, int AccessWidth, int UsefulWidth, double? EmpiricalVisible = null,
        (double Exposure, double? Reach)? MouseLanding = null)
    {
        // 一块可见矩形可直接按宽高判定。只有碎片会把不同位置的宽和高拼成一个虚假的阅读区。
        internal RectI? SingleVisible { get; init; }
        internal int ShortBandHeight { get; init; }
        internal RectI[]? SplitBy { get; init; }
        // 记录的值语义包括碎片几何。相同遮挡集合不能因枚举次序或数组实例不同而触发重复整理。
        public bool Equals(Exposure? other) => other != null &&
            Visible.Equals(other.Visible) && CenterVisible.Equals(other.CenterVisible) &&
            AccessWidth == other.AccessWidth && UsefulWidth == other.UsefulWidth &&
            EmpiricalVisible == other.EmpiricalVisible && MouseLanding == other.MouseLanding &&
            SingleVisible == other.SingleVisible && ShortBandHeight == other.ShortBandHeight &&
            SplitBy.AsSpan().SequenceEqual(other.SplitBy);
        public override int GetHashCode() =>
            HashCode.Combine(Visible, CenterVisible, AccessWidth, UsefulWidth, EmpiricalVisible, MouseLanding, SingleVisible, HashCode.Combine(ShortBandHeight, SplitBy?.Length));

        internal bool Fits(RectI frame, double width, double height) =>
            SingleVisible is { } piece ? piece.Width >= width && piece.Height >= height :
            SplitBy == null ? UsefulWidth >= width && UsefulHeight(frame) >= height :
            width > 0 && height > 0 && height <= frame.Height && width <= frame.Width &&
            ClearBand(frame, SplitBy, (int)Math.Ceiling(height)) >= width;

        internal double ReadableFraction(RectI frame, double width, double height)
        {
            // 固定 45% 高度的 UsefulWidth 仍用于操作带等评价；实际阅读需求可能更矮。
            if (SingleVisible is { } piece) return Math.Min(piece.Width / width, piece.Height / height);
            double fraction = Math.Min(UsefulWidth / width, UsefulHeight(frame) / height);
            if (SplitBy == null) return fraction;
            // 只在分裂的视野上验证，二分到阅读比例的 1/128。整块正文能放下时直接结束。
            if (Fits(frame, width, height)) return 1;
            double lo = 0, hi = 1;
            for (int i = 0; i < 7; i++)
            {
                double mid = (lo + hi) / 2;
                if (Fits(frame, width * mid, height * mid)) lo = mid;
                else hi = mid;
            }
            return lo;
        }

        internal double WeightedVisible => EmpiricalVisible ?? (.65 * CenterVisible + .35 * Visible);

        internal double UsefulHeight(RectI frame) =>
            SingleVisible is { } piece ? piece.Height : UsefulWidth == 0 ? ShortBandHeight :
            Math.Min(frame.Height, frame.Area * Visible / UsefulWidth);
    }

    internal static Exposure Measure(RectI rect, IEnumerable<RectI> occluders, uint dpi, double[]? cellWeights = null,
        MouseHabitProfile? mouse = null, PointI? pointer = null)
    {
        if (rect.IsEmpty) return new(0, 0, 0, 0, cellWeights is { Length: 16 } ? 0 : null);
        // 双窗时常见零个或一个遮挡。只枚举一次，出现第二个遮挡才按原来的稳定顺序排序。
        RectI first = default;
        List<RectI>? multiple = null;
        foreach (var r in occluders)
        {
            if (rect.Intersect(r).IsEmpty) continue;
            if (first.IsEmpty) first = r;
            else (multiple ??= [first]).Add(r);
        }
        if (first.IsEmpty) return new(1, 1, rect.Width, rect.Width, cellWeights is { Length: 16 } ? 1 : null,
            mouse == null ? null : MouseLandingAccess.MeasureVisible(rect, dpi, [rect], mouse, pointer));
        RectI[] blockers = multiple == null ? [first] : multiple.ToArray();
        if (blockers.Length > 1)
            Array.Sort(blockers, static (a,b) => (a.X,a.Y,a.Width,a.Height).CompareTo((b.X,b.Y,b.Width,b.Height)));
        var pieces = VisiblePieces(rect, blockers);
        var insetX = (int)Math.Round(rect.Width * HorizontalInsetFraction);
        var insetY = (int)Math.Round(rect.Height * 0.08);
        var center = RectI.FromEdges(rect.Left + insetX, rect.Top + insetY,
            rect.Right - insetX, rect.Bottom - insetY);

        // center 严格包含于 rect，直接对不重叠可见碎片求交集面积之和即可，无需重复执行多边形切割。
        long visibleArea = 0, centerVisibleArea = 0;
        for (int i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            visibleArea += piece.Area;
            if (!center.IsEmpty) centerVisibleArea += piece.Intersect(center).Area;
        }

        double? empirical = null;
        if (cellWeights is { Length: 16 })
        {
            double weightedSum = 0;
            for (int c = 0; c < 16; c++)
            {
                double w = cellWeights[c];
                if (w <= 0) continue;
                var cell = WindowExposure.Cell(rect, c);
                if (cell.IsEmpty) continue;
                long cellVisible = 0;
                for (int p = 0; p < pieces.Count; p++)
                    cellVisible += pieces[p].Intersect(cell).Area;
                weightedSum += w * (cellVisible / (double)cell.Area);
            }
            empirical = Math.Clamp(weightedSum, 0, 1);
        }

        var band = new RectI(rect.X, rect.Y, rect.Width,
            Math.Min(rect.Height, Math.Max(1, (int)Math.Round(28 * dpi / 96.0))));
        int access = ClearWidth(band, blockers, .65);
        int useful = ClearWidth(rect, blockers, UsefulHeightFraction);
        int shortHeight = 0;
        if (useful == 0 && pieces.Count > 1)
        {
            // 碎片也没有达到固定高度带时，面积除零的替代值不能凭空变成满高。
            // 交换两轴找最长连续竖向间隙，只给这种少见视野补测一次。
            static RectI Transpose(RectI r) => new(r.Y, r.X, r.Height, r.Width);
            var verticalBlockers = blockers.Select(Transpose).OrderBy(r => r.X).ToArray();
            shortHeight = ClearBand(Transpose(rect), verticalBlockers, 1);
        }
        return new(visibleArea / (double)rect.Area,
            center.IsEmpty ? 0 : centerVisibleArea / (double)center.Area, access, useful, empirical,
            mouse == null ? null : MouseLandingAccess.MeasureVisible(rect, dpi, pieces, mouse, pointer))
            { SingleVisible = pieces.Count == 1 ? pieces[0] : null, ShortBandHeight = shortHeight,
                SplitBy = pieces.Count > 1 ? blockers : null };
    }

    // 一行正文可以跨过计算可见面积时留下的分块边界，因此要单独测量连续可读的宽度。
    private static int ClearWidth(RectI frame, RectI[] blockers, double heightFraction)
        => ClearBand(frame, blockers, (int)Math.Ceiling(frame.Height * heightFraction));

    // 同一视野的几次高度试探共享有序遮挡物，不在候选热路径上反复排序和分配。
    private static int ClearBand(RectI frame, RectI[] blockers, int height)
    {
        // 把一条无遮挡的横带向上平移，直到顶边碰到窗口顶端或某个遮挡物的底边，原有宽度仍然可用。只需枚举这些高度。
        int best = GapAt(frame.Top);
        foreach (var blocker in blockers)
        {
            if (best == frame.Width) break;
            int y = blocker.Bottom;
            if (y > frame.Top && y <= frame.Bottom - height) best = Math.Max(best, GapAt(y));
        }
        return best;

        int GapAt(int top)
        {
            int x = frame.Left, widest = 0;
            foreach (var blocker in blockers)
            {
                if (blocker.Top >= top + height || blocker.Bottom <= top || blocker.Right <= x) continue;
                if (blocker.Left >= frame.Right) break;
                widest = Math.Max(widest, blocker.Left - x);
                x = Math.Max(x, blocker.Right);
                if (x >= frame.Right) return widest;
            }
            return Math.Max(widest, frame.Right - x);
        }
    }

    private static List<RectI> VisiblePieces(RectI rect, RectI[] blockers)
    {
        var pieces = new List<RectI> { rect };
        foreach (var blocker in blockers)
            pieces = RectRegion.Subtract(pieces, blocker, maxFragments: 512);
        return pieces;
    }
}
