namespace NeatWin.Core;

internal static partial class IntentLayoutPlanner
{
    private sealed record PairPreference(double? Overlap, int Order, bool HasPlacementTarget);

    // Order is -1 when the first window belongs on the left. Personal, pair-specific evidence
    // takes precedence over an installed pair rule, then over the media default.
    private static PairPreference? PairPreferenceFor(nint first, nint second, TaskLayoutContext context)
    {
        if (!context.PairPlanningEnabled) return null;
        if (context.RulePairs is not { Length: > 0 } && context.Placement is not { Length: > 0 } &&
            context.WindowHints is not { Length: > 0 }) return null;
        var rule = context.RulePairs?.FirstOrDefault(p => p.Matches(first, second));
        var personal = context.Placement?.Where(p => Math.Max(p.PositionConfidence, p.OverlapConfidence) >= .40 &&
            (p.Window == first && p.Partner == second || p.Window == second && p.Partner == first))
            .OrderByDescending(p => p.OverlapConfidence).ThenByDescending(p => p.PositionConfidence).FirstOrDefault();
        // 轮流用也可以有稳定的叠放深度；缺乏个人选择时，不给轮用搭档套用媒体默认值。
        bool alternating = context.PairHints?.Any(h => h.Relation == TaskRelation.Alternating &&
            (h.First == first && h.Second == second || h.First == second && h.Second == first)) == true;
        if (alternating && personal?.InnerOverlap == null && rule?.Overlap == null) return null;
        bool mediaPair = context.Focus is { } f && (f.Main == first && f.Companion == second || f.Main == second && f.Companion == first) &&
            context.WindowHints?.Any(h => !h.Anchor && h.MediaCompanion && (h.Handle == first || h.Handle == second)) == true;
        double? overlap = personal?.InnerOverlap ?? rule?.Overlap ??
            (mediaPair ? (context.Rules ?? CompiledLayoutRules.Default).MediaOverlap : null);
        int order = rule?.FirstSide switch { "left" => -1, "right" => 1, _ => 0 };
        if (rule?.Second == first) order = -order;
        if (personal != null && Math.Abs(personal.Order) >= .5)
            order = Math.Sign(personal.Order) * (personal.Window == first ? 1 : -1);
        return overlap != null || rule != null ? new(overlap, order, personal?.InnerOverlap != null || rule?.Overlap != null) : null;
    }

    private static void AddPartialOverlap(List<Candidate> candidates, VisibleWindow[] windows, RectI[] seed,
        int main, int peer, RectI area, TaskLayoutContext context, int[] order)
    {
        var a = seed[main]; var b = seed[peer];
        var preference = PairPreferenceFor(windows[main].Window.Handle, windows[peer].Window.Handle, context);
        // 两窗各退一步和只动一窗都能达到同一露出深度。沿用另一窗的真实边界，交给相同的安全检查和评分。
        if (preference != null && Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top) >= Math.Min(a.Height, b.Height) / 2)
        {
            int depth = (int)Math.Round(Math.Min(a.Width, b.Width) * (preference.Overlap ?? 0));
            foreach (int side in new[] { -1, 1 })
            {
                if (preference.Order != 0 && side != preference.Order) continue;
                int left = side < 0 ? main : peer, right = side < 0 ? peer : main;
                Slide(left, seed[right].Left - seed[left].Width + depth);
                Slide(right, seed[left].Right - depth);
            }
            void Slide(int index, int x)
            {
                if (x < area.Left || x + seed[index].Width > area.Right || x == seed[index].X) return;
                var frames = windows.Select(w => w.Window.VisualRect).ToArray();
                frames[index] = seed[index] with { X = x };
                candidates.Add(new("working-single", frames, order));
            }
        }
        if (preference?.Overlap is not double target || target <= 0) return;
        var floorA = context.MinimumSize(windows[main].Window.Handle);
        var floorB = context.MinimumSize(windows[peer].Window.Handle);
        int narrow = Math.Min(a.Width, b.Width);
        foreach (bool useBleed in new[] { false, true })
        {
            foreach (bool firstLeft in new[] { true, false })
            {
                var leftWin = firstLeft ? windows[main].Window : windows[peer].Window;
                var rightWin = firstLeft ? windows[peer].Window : windows[main].Window;
                int bleedLeft = useBleed ? BleedBudget(leftWin, context).Left : 0;
                int bleedRight = useBleed ? BleedBudget(rightWin, context).Right : 0;
                if (useBleed && bleedLeft == 0 && bleedRight == 0) continue;
                int effectiveAreaWidth = area.Width + bleedLeft + bleedRight;
                if (!preference.HasPlacementTarget && a.Width + b.Width <= effectiveAreaWidth) continue;

                foreach (double ratio in new[] { Math.Min(target, (a.Width + b.Width - effectiveAreaWidth) / (double)narrow), target }.Distinct())
                {
                    if (ratio <= 0) continue;
                    double scale = Math.Min(1, effectiveAreaWidth / (a.Width + b.Width - narrow * ratio));
                    if (scale < 1 && (!context.Preferences.AllowUsefulResize || !windows[main].Window.IsResizable || !windows[peer].Window.IsResizable)) continue;
                    int aw = (int)Math.Floor(a.Width * scale), bw = (int)Math.Floor(b.Width * scale);
                    if ((floorA.Width > 0 && aw < Math.Min(a.Width, floorA.Width)) ||
                        (floorB.Width > 0 && bw < Math.Min(b.Width, floorB.Width))) continue;
                    int shared = (int)Math.Round(Math.Min(aw, bw) * ratio);
                    int span = aw + bw - shared;
                    if (shared <= 0 || span > effectiveAreaWidth || Math.Max(a.Height, b.Height) > area.Height) continue;
                    int y = Math.Clamp(a.Top, area.Top, area.Bottom - Math.Max(a.Height, b.Height));
                    int minLeft = area.Left - bleedLeft;
                    int maxLeft = area.Right + bleedRight - span;
                    int x = Math.Clamp((int)CenterX(a) - aw / 2 - (firstLeft ? 0 : bw - shared), minLeft, Math.Max(minLeft, maxLeft));
                    var targets = seed.ToArray();
                    targets[main] = new(firstLeft ? x : x + bw - shared, y, aw, a.Height);
                    targets[peer] = new(firstLeft ? x + aw - shared : x, y, bw, b.Height);
                    EmitPairAndAuxCandidates("working-overlap", candidates, windows, targets, main, peer, area, context, order);
                }
            }
        }
    }

    private static void EmitPairAndAuxCandidates(string kind, List<Candidate> candidates, VisibleWindow[] windows,
        RectI[] baseTargets, int main, int peer, RectI area, TaskLayoutContext context, int[] naturalOrder)
    {
        var orders = new List<int[]> { naturalOrder };
        if (main != 0 || peer != 1)
        {
            var promoted = new[] { main, peer }.Concat(Enumerable.Range(0, windows.Length).Where(i => i != main && i != peer)).ToArray();
            if (!promoted.SequenceEqual(naturalOrder)) orders.Add(promoted);
        }
        foreach (var ord in orders) candidates.Add(new(kind, baseTargets, ord));

        // On 3..6 window desktops, keep auxiliary windows' top title-bar access uncovered so the
        // primary pair is not vetoed by TaskSafe for burying a third window underneath.
        if (windows.Length is < 3 or > 6) return;
        double dpiScale = Math.Max(1, windows[main].Window.Dpi) / 96.0;
        int peekBand = (int)Math.Ceiling(36 * dpiScale);
        if (area.Height <= peekBand + 240) return;
        var tucked = baseTargets.ToArray();
        var auxIndices = Enumerable.Range(0, windows.Length).Where(i => i != main && i != peer).ToArray();
        int pairTop = Math.Max(area.Top + peekBand, Math.Min(tucked[main].Top, tucked[peer].Top));
        bool fitsPair = true;
        foreach (int idx in new[] { main, peer })
        {
            var r = tucked[idx];
            int maxH = area.Bottom - pairTop;
            int h = r.Height;
            if (h > maxH)
            {
                var floor = context.MinimumSize(windows[idx].Window.Handle);
                if (!windows[idx].Window.IsResizable || !context.Preferences.AllowUsefulResize ||
                    (floor.Height > 0 && maxH < Math.Min(r.Height, floor.Height)))
                { fitsPair = false; break; }
                h = maxH;
            }
            int top = Math.Clamp(Math.Max(pairTop, r.Top), pairTop, Math.Max(pairTop, area.Bottom - h));
            tucked[idx] = r with { Y = top, Height = h };
        }
        if (!fitsPair) return;
        int slotWidth = Math.Max(160, area.Width / Math.Max(1, auxIndices.Length));
        for (int k = 0; k < auxIndices.Length; k++)
        {
            int idx = auxIndices[k];
            var orig = tucked[idx];
            int w = Math.Min(orig.Width, area.Width);
            if (!windows[idx].Window.IsResizable || !context.Preferences.AllowUsefulResize) w = orig.Width;
            int h = Math.Min(orig.Height, area.Height);
            if (!windows[idx].Window.IsResizable || !context.Preferences.AllowUsefulResize) h = orig.Height;
            if (w > area.Width || h > area.Height) continue;
            int targetX = Math.Clamp(area.Left + k * slotWidth, area.Left, Math.Max(area.Left, area.Right - w));
            tucked[idx] = new(targetX, area.Top, w, h);
        }
        foreach (var ord in orders) candidates.Add(new(kind, tucked, ord));
    }

    private static double PairPlacementCost(RectI a, RectI b, bool crowded, PairPreference preference)
    {
        double cost = preference.Order != 0 && Math.Sign(CenterX(a) - CenterX(b)) != preference.Order ? 1.8 : 0;
        if (preference.Overlap is not double desired || !preference.HasPlacementTarget && !crowded) return cost;
        // 与观察端使用同一横向重叠定义；完整包住窄窗也有可测深度。标题入口和实际遮挡仍由原几何验证。
        double overlap = a.VerticalOverlapRatio(b) >= .5 ? a.HorizontalOverlapRatio(b) : 0;
        // 默认深度只表示拥挤时能容忍多少重叠。已经让开的内容不应为了凑到默认值重新盖住。
        // 只有明确的配对或个人摆放证据，才把更浅的重叠也计为偏差。
        cost += 5 * (preference.HasPlacementTarget ? Math.Abs(overlap - desired) : Math.Max(0, overlap - desired));
        return cost;
    }
}
