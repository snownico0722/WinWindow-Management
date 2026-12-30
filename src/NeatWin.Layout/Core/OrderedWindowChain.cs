namespace NeatWin.Core;

// 先减去排在前面的宽度与间距，左右不颠倒、不碰撞就化为一串非递减坐标。
// 合并相互冲突的相邻块得到最小加权位移；不可移动的窗口截断这串约束，远处有余量的窗保持原位。
internal static class OrderedWindowChain
{
    private readonly record struct Block(int First, int Last, double Weight, double Sum)
    {
        internal double Mean => Sum / Weight;
    }

    // 固定窗两侧的余量不能互借。分段压缩后再做位置投影，避免挤窄另一侧或误判无解。
    internal static bool FitBetweenAnchors(int start, int end, HorizontalSlot[] slots, int gap)
    {
        int first = 0;
        for (int stop = 0; stop <= slots.Length; stop++)
        {
            if (stop < slots.Length && slots[stop].Movable) continue;
            // 间距只放在两扇窗之间。首尾固定在屏边时不向屏外预留，相邻固定窗之间也只扣一次。
            int bound = stop == slots.Length ? end : slots[stop].X;
            int neighbors = (first > 0 ? 1 : 0) + (stop < slots.Length ? 1 : 0);
            int budget = bound - start - gap * Math.Max(0, stop - first + neighbors - 1);
            if (bound < start) return false;
            var segment = slots[first..stop];
            if (segment.Sum(s => s.MinimumWidth) > budget) return false;
            if (segment.Sum(s => s.PreferredWidth) > budget)
            {
                double lo = 0, hi = segment.Max(s => (s.PreferredWidth - s.MinimumWidth) * s.Resistance);
                for (int pass = 0; pass < 40; pass++)
                {
                    double mid = (lo + hi) / 2;
                    double used = 0;
                    foreach (var slot in segment)
                        used += Math.Max(slot.MinimumWidth, slot.PreferredWidth - mid / slot.Resistance);
                    if (used > budget) lo = mid;
                    else hi = mid;
                }
                int left = budget;
                for (int j = first; j < stop; j++)
                {
                    var slot = slots[j];
                    int size = (int)Math.Floor(Math.Max(slot.MinimumWidth, slot.PreferredWidth - hi / slot.Resistance));
                    slots[j] = slot with { PreferredWidth = size };
                    left -= size;
                }
                for (int j = first; j < stop && left > 0; j++)
                    if (slots[j].PreferredWidth < segment[j - first].PreferredWidth)
                    {
                        slots[j] = slots[j] with { PreferredWidth = slots[j].PreferredWidth + 1 };
                        left--;
                    }
            }
            if (stop < slots.Length)
                start = slots[stop].X + slots[stop].PreferredWidth;
            first = stop + 1;
        }
        return true;
    }

    internal static int[]? Place(int start, int end, HorizontalSlot[] slots, int gap)
    {
        if (slots.Length == 0 || gap < 0) return null;
        var offset = new int[slots.Length];
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i].PreferredWidth < 1 || !(slots[i].Resistance > 0)) return null;
            if (i > 0) offset[i] = offset[i-1] + slots[i-1].PreferredWidth + gap;
        }
        int upper = end - offset[^1] - slots[^1].PreferredWidth;
        if (upper < start) return null;
        var result = new int[slots.Length];
        var blocks = new List<Block>();
        int lower = start;
        for (int i = 0; i <= slots.Length; i++)
        {
            if (i < slots.Length && slots[i].Movable)
            {
                double w = slots[i].Resistance;
                var b = new Block(i, i, w, w * (slots[i].X - (double)offset[i]));
                while (blocks.Count > 0 && blocks[^1].Mean > b.Mean)
                {
                    var prev = blocks[^1]; blocks.RemoveAt(blocks.Count - 1);
                    b = new(prev.First, i, prev.Weight + b.Weight, prev.Sum + b.Sum);
                }
                blocks.Add(b);
                continue;
            }
            int bound = i == slots.Length ? upper : slots[i].X - offset[i];
            if (bound < lower || bound > upper) return null;
            foreach (var b in blocks)
            for (int j = b.First; j <= b.Last; j++)
                result[j] = offset[j] + (int)Math.Round(Math.Clamp(b.Mean, lower, bound));
            blocks.Clear();
            if (i < slots.Length) result[i] = slots[i].X;
            lower = bound;
        }
        return result;
    }
}

internal static partial class IntentLayoutPlanner
{
    private static void AddOrderedChain(List<Candidate> candidates, VisibleWindow[] group, RectI[] original,
        AttentionTarget[]? goals, WindowLayoutObjective[] objectives, TaskLayoutContext ctx, RectI area, int gap, int[] order)
    {
        if (group.Length < 3 || goals == null || ctx.GeometryOnlyWindow != 0 || ctx.GestureAnchor != 0 || ctx.Scene?.Lane != null ||
            ctx.Focus?.NavigationAncestors is { Length: > 0 } || ctx.Focus?.Navigation is { Length: > 0 } ||
            ctx.Focus?.Evidence == "handoff" || ctx.Scene?.Settings?.Intent is "keep-in-view" or "alternate" ||
            ctx.PairHints?.Any(h => h.Relation == TaskRelation.Alternating) == true) return;
        var members = order.Where(i => goals[i].Role is AttentionRole.Main or AttentionRole.Reference)
            .OrderBy(i => CenterX(original[i])).ToArray();
        // 纵向有共同阅读区域才视作同一排；窗外的参与者在完整方案内继续当作原位障碍。
        if (members.Length < 3 || members.Min(i => original[i].Bottom) <= members.Max(i => original[i].Top)) return;
        foreach (bool resizeMain in new[] { false, true })
        {
            // 主窗没有扩宽需求时，第二轮会生成完全相同的提案。
            if (resizeMain && !members.Any(i => goals[i] is { Role: AttentionRole.Main, Resizable: true } &&
                goals[i].Width > original[i].Width)) break;
            var slots = members.Select(i =>
            {
                int width = original[i].Width;
                int floor = goals[i].Resizable ? Math.Clamp(Math.Max(ctx.MinimumSize(group[i].Window.Handle).Width,
                    goals[i].MinimumFrameWidth > 0 ? goals[i].MinimumFrameWidth : goals[i].Width), 1, width) : width;
                int wish = resizeMain && goals[i] is { Role: AttentionRole.Main, Resizable: true }
                    ? Math.Max(width, goals[i].Width) : width;
                return new HorizontalSlot(original[i].X, wish, floor, goals[i].Movable,
                    (1 + objectives[i].Motion.Resistance * objectives[i].Motion.Timing) / width);
            }).ToArray();
            if (!OrderedWindowChain.FitBetweenAnchors(area.Left, area.Right, slots, gap)) continue;
            var xs = OrderedWindowChain.Place(area.Left, area.Right, slots, gap);
            if (xs == null) continue;
            var frames = original.ToArray();
            for (int j = 0; j < members.Length; j++)
                frames[members[j]] = frames[members[j]] with { X = xs[j], Width = slots[j].PreferredWidth };
            candidates.Add(new("ordered-chain", frames, order));
        }
    }
}
