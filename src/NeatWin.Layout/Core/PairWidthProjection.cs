namespace NeatWin.Core;

// 左右顺序、允许的重叠和每扇窗的代价由任务层给出。求解器只看工作区内的一维长度与约束。
internal readonly record struct HorizontalSlot(int X, int PreferredWidth, int MinimumWidth,
    bool Movable, double Resistance);

internal static class PairWidthProjection
{
    internal static (int LeftX, int LeftWidth, int RightX, int RightWidth)? Solve(
        int start, int end, HorizontalSlot left, HorizontalSlot right, int separation)
    {
        // 底层分两步：先找最接近期望的可行宽度，然后在该宽度上最小化加权的水平位移平方和。
        // 允许负间距共享已获准的内边。宽度或固定位置使约束不可行时，交给其他候选。
        int extent = end - start;
        if (extent <= 0 || left.MinimumWidth < 1 || right.MinimumWidth < 1 ||
            left.MinimumWidth > extent || right.MinimumWidth > extent ||
            left.Resistance <= 0 || right.Resistance <= 0) return null;
        // 重叠量不能吞掉整扇窗。两窗至少各留一列未共享像素，连同原生最小宽度一起投影。
        int leftFloor = Math.Max(left.MinimumWidth, 1 - separation);
        int rightFloor = Math.Max(right.MinimumWidth, 1 - separation);
        int leftOrigin = left.Movable ? start : left.X;
        if (leftOrigin < start || leftOrigin >= end || !right.Movable && (right.X < start || right.X >= end)) return null;
        int maxLeft = right.Movable ? end - leftOrigin : Math.Min(end - leftOrigin, right.X - leftOrigin - separation);
        int maxRight = right.Movable ? extent : end - right.X;
        if (maxLeft < leftFloor || maxRight < rightFloor) return null;
        int lw = Math.Clamp(left.PreferredWidth, leftFloor, maxLeft);
        int rw = Math.Clamp(right.PreferredWidth, rightFloor, maxRight);
        double rightShare = right.Resistance / (left.Resistance + right.Resistance);
        int budget = end - leftOrigin - separation;
        if (lw + rw > budget)
        {
            int low = Math.Max(leftFloor, budget - maxRight);
            int high = Math.Min(maxLeft, budget - rightFloor);
            if (low > high) return null;
            // 用原始期望求分界。先把过大的期望裁到屏宽再分摊，会低估这扇窗损失的阅读宽度。
            double optimal = left.PreferredWidth + rightShare * (budget - (double)right.PreferredWidth - left.PreferredWidth);
            lw = (int)Math.Round(Math.Clamp(optimal, low, high));
            rw = budget - lw;
        }
        int leftMin = left.Movable ? start : left.X, leftMax = left.Movable ? end - lw : left.X;
        int rightMin = right.Movable ? start : right.X, rightMax = right.Movable ? end - rw : right.X;
        if (leftMin < start || leftMax + lw > end || rightMin < start || rightMax + rw > end) return null;
        int lx = Math.Clamp(left.X, leftMin, leftMax), rx = Math.Clamp(right.X, rightMin, rightMax);
        int offset = lw + separation;
        if (rx - lx < offset)
        {
            // 违反内边界约束时最优点位于两窗相接的直线上。投影原位置后只需裁到两侧共同可达区间。
            int low = Math.Max(leftMin, rightMin - offset), high = Math.Min(leftMax, rightMax - offset);
            if (low > high) return null;
            double seam = left.X + (right.X - offset - (double)left.X) * rightShare;
            lx = Math.Clamp((int)Math.Round(seam), low, high);
            rx = lx + offset;
        }
        return (lx, lw, rx, rw);
    }
}

internal static partial class IntentLayoutPlanner
{
    private const double PreferredPairWidthSum = 1.30;

    private static TaskEvidence? HorizontalReadingPair(VisibleWindow[] group, TaskEvidence[] relations,
        AttentionTarget[]? goals, TaskLayoutContext context)
    {
        if (goals == null || context.GeometryOnlyWindow != 0 ||
            context.GestureAnchor != 0 && (!context.AllowGestureAssist || context.ReleaseIntent == null) ||
            context.Focus is not { } focus ||
            focus.NavigationAncestors is { Length: > 0 } || focus.Navigation is { Length: > 0 }) return null;
        int main = Array.FindIndex(goals, g => g.Role == AttentionRole.Main);
        if (main < 0) return null;
        TaskEvidence? selected = null;
        foreach (var relation in relations)
        {
            int peer = relation.First == main ? relation.Second : relation.Second == main ? relation.First : -1;
            if (peer < 0 || goals[peer].Role != AttentionRole.Reference ||
                relation.Purpose is "alternate" or "keep-in-view") continue;
            var a = group[main].Window;
            var b = group[peer].Window;
            var area = a.WorkArea;
            // 原有两栏即使被挤到重叠，也能按两边各自的近期输入恢复分宽。
            // 仅有切换次数、开窗碰撞或手势都不足以证明在并读。
            bool activeOnEachSide = AttentionLayout.HorizontalSide(a.VisualRect, area) *
                AttentionLayout.HorizontalSide(b.VisualRect, area) < 0 &&
                context.Attention?.GetValueOrDefault(a.Handle)?.Input >= .35 &&
                context.Attention?.GetValueOrDefault(b.Handle)?.Input >= .35;
            bool usingBothSides = focus.Companion == b.Handle &&
                (CenterX(a.VisualRect) - CenterX(area)) * (CenterX(b.VisualRect) - CenterX(area)) < 0 &&
                (activeOnEachSide || a.VisualRect.HorizontalOverlapRatio(b.VisualRect) <= OcclusionMetrics.HorizontalInsetFraction) &&
                a.VisualRect.VerticalOverlapRatio(b.VisualRect) >= .5 &&
                context.Attention?.GetValueOrDefault(b.Handle)?.SharedUse >= .35;
            if (relation.Purpose != "read-together" && !(context.ExplicitArrange && group.Length == 2) && !usingBothSides)
                continue;
            if (selected?.Purpose == "read-together" && relation.Purpose != "read-together") continue;
            if (selected != null && selected.Purpose == relation.Purpose) return null;
            selected = relation;
        }
        return selected;
    }

    private static double HorizontalSpaceLoss(RectI[] frames, RectI area, TaskEvidence? pair)
    {
        if (pair == null) return 0;
        var a = frames[pair.First].Intersect(area);
        var b = frames[pair.Second].Intersect(area);
        double shared = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left));
        double covered = (a.Width + b.Width - shared) / area.Width;
        double widthSum = (a.Width + b.Width) / (double)area.Width;
        // 半屏后的整窗也不能靠重叠宽度凑满屏。130% 以上逐渐加价，固定尺寸和真实阅读需求仍可胜出。
        return 2 * (1 - covered) + .5 * (1 - a.VerticalOverlapRatio(b)) +
            3 * Math.Max(0, widthSum - PreferredPairWidthSum);
    }

    private static void AddPairProjections(List<Candidate> candidates, VisibleWindow[] group, RectI[] original,
        TaskEvidence[] relations, WindowLayoutObjective[] objectives, AttentionTarget[]? goals,
        RectI area, TaskLayoutContext context, int gap, int[] order, (int Width, int Height)[] sizeFloors,
        TaskEvidence? horizontalPair, bool compareReading = false)
    {
        if (goals == null || context.GeometryOnlyWindow != 0 || context.Focus?.NavigationAncestors is { Length: > 0 }) return;
        var relation = horizontalPair ?? (group.Length == 2 && relations.Length == 1 &&
            (compareReading || relations[0].Purpose == "read-together") &&
            goals.All(g => g.Role is AttentionRole.Main or AttentionRole.Reference) ? relations[0] : null);
        if (relation == null) return;
        int first = relation.First, second = relation.Second;
        if (original[first].VerticalOverlapRatio(original[second]) == 0) return;
        var preference = PairPreferenceFor(group[first].Window.Handle, group[second].Window.Handle, context);
        // 新窗可能完全盖住旧窗，此时两个中心相同。仍让原来的工作窗留在已观察到的一侧。
        int left = context.Focus is { OpeningResidentLeft: bool residentLeft } opening &&
            (group[first].Window.Handle == opening.Companion || group[second].Window.Handle == opening.Companion)
            ? (group[first].Window.Handle == opening.Companion) == residentLeft ? first : second
            : preference?.Order switch { -1 => first, 1 => second,
                _ => CenterX(original[first]) <= CenterX(original[second]) ? first : second };
        int right = left == first ? second : first;
        // 先保尺寸试平移，再把可读目标交给同一投影。已足够的间距不会因美观被收紧。
        Propose(false, gap);
        Propose(true, gap);
        int allowance = preference?.Overlap is double share
            ? (int)Math.Floor(Math.Min(original[left].Width, original[right].Width) * share)
            : Math.Max(0, goals[left].FrameWidth - goals[left].Width) + Math.Max(0, goals[right].FrameWidth - goals[right].Width);
        if (allowance > 0 && !context.Preferences.ProtectWindowEdges)
            Propose(true, -Math.Min(allowance, Math.Min(goals[left].Width, goals[right].Width) - 1));
        if (horizontalPair == null) return;

        // 单独比较铺满两侧的水平方案。使用事前工作尺寸，避免其它候选先分摊的宽度抹掉真实需求。
        var leftSlot = Slot(left, true, true);
        var rightSlot = Slot(right, true, true);
        Fill(0);
        if (context.Preferences.ProtectWindowEdges ||
            context.WindowHints?.Any(h => (h.Handle == group[left].Window.Handle || h.Handle == group[right].Window.Handle) &&
                (h.ProtectPeriphery || h.ProtectedRegions is { Length: > 0 })) == true) return;
        int needed = Math.Max(0, leftSlot.MinimumWidth + rightSlot.MinimumWidth - area.Width);
        int desired = Math.Max(0, leftSlot.PreferredWidth + rightSlot.PreferredWidth - area.Width);
        int overlap = Math.Max(needed, Math.Min(desired, (int)Math.Floor(area.Width * (PreferredPairWidthSum - 1))));
        if (preference?.Overlap != null) overlap = Math.Min(overlap, allowance);
        if (overlap > 0) Fill(overlap);

        // 刚改过的宽度本轮视为已知量。先把剩余预算交给搭档，避免求出一个违反手势的分界后整案被废弃。
        bool CanResizeWidth(int i) => goals[i].Movable && goals[i].Resizable &&
            (group[i].Window.Handle != context.GestureAnchor ||
                context.ReleaseIntent?.EditedWidth != true && !context.HoldsTextView(group[i].Window));

        HorizontalSlot Slot(int i, bool resize, bool fill)
        {
            var g = goals[i];
            int width = original[i].Width;
            bool canResize = resize && CanResizeWidth(i);
            int floor = canResize ? Math.Max(1, Math.Max(fill ? sizeFloors[i].Width : context.MinimumSize(group[i].Window.Handle).Width,
                g.MinimumFrameWidth)) : width;
            int target = canResize ? (fill ? objectives[i].WorkingSurface?.Width ?? g.Width : Math.Max(g.Width, g.FrameWidth)) : width;
            // 正定代价用于分摊宽度和位移，最终仍以完整二维投影计分。
            double resistance = (1 + objectives[i].Motion.Resistance * objectives[i].Motion.Timing) / Math.Max(1, width);
            return new(original[i].X, Math.Clamp(target, Math.Min(floor, area.Width), area.Width), floor, g.Movable, resistance);
        }

        void Fill(int overlap)
        {
            int spare = area.Width + overlap - leftSlot.PreferredWidth - rightSlot.PreferredWidth;
            var l = leftSlot;
            var r = rightSlot;
            if (spare > 0)
            {
                // 用剩余空间补足可伸展的工作面；需求不对称时沿用各自的宽度比例。
                int leftShare = !CanResizeWidth(left) ? 0 : !CanResizeWidth(right) ? spare :
                    (int)Math.Round(spare * (double)l.PreferredWidth / (l.PreferredWidth + r.PreferredWidth));
                if (CanResizeWidth(left)) l = l with { PreferredWidth = l.PreferredWidth + leftShare };
                if (CanResizeWidth(right)) r = r with { PreferredWidth = r.PreferredWidth + spare - leftShare };
            }
            Offer(l, r, -overlap, "horizontal-reading-pair");
            // 完整分宽也要能保住其中一扇的原框。直接求另一扇的剩余空间，
            // 否则当共同移动不可行时，后面的逐轴删减根本没有可用的起点。
            if (CanResizeWidth(right))
            {
                int x = original[left].Right - overlap;
                if (x >= area.Left && area.Right - x >= r.MinimumWidth && overlap < Math.Min(original[left].Width, area.Right - x))
                    WithNeighbourFixed(right, x, area.Right - x);
            }
            if (CanResizeWidth(left))
            {
                int width = original[right].Left + overlap - area.Left;
                if (width <= area.Width && width >= l.MinimumWidth && overlap < Math.Min(original[right].Width, width))
                    WithNeighbourFixed(left, area.Left, width);
            }
        }

        void WithNeighbourFixed(int i, int x, int width)
        {
            var frames = (RectI[])original.Clone();
            frames[i] = frames[i] with { X = x, Width = width };
            candidates.Add(new("horizontal-reading-pair-fixed-peer", frames, order));
        }

        void Propose(bool resize, int separation) =>
            Offer(Slot(left, resize, false), Slot(right, resize, false), separation, "weighted-pair-projection");

        void Offer(HorizontalSlot l, HorizontalSlot r, int separation, string kind)
        {
            var result = PairWidthProjection.Solve(area.Left, area.Right, l, r, separation);
            if (result is not { } p || !CanResizeWidth(left) && p.LeftWidth != original[left].Width ||
                !CanResizeWidth(right) && p.RightWidth != original[right].Width) return;
            var frames = (RectI[])original.Clone();
            frames[left] = frames[left] with { X = p.LeftX, Width = p.LeftWidth };
            frames[right] = frames[right] with { X = p.RightX, Width = p.RightWidth };
            candidates.Add(new(kind, frames, order));
        }
    }
}
