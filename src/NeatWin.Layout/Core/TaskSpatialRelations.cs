namespace NeatWin.Core;

internal static partial class IntentLayoutPlanner
{
    // 已知关系决定哪些窗可以一起求解。缺乏共同使用证据时，邻近度只用于寻找可能影响彼此的几何候选。
    internal static double TaskAffinity(WindowSnapshot first, WindowSnapshot second, TaskLayoutContext context)
    {
        if (first.MonitorHandle != second.MonitorHandle || first.WorkArea != second.WorkArea) return 0;
        if (context.PairPlanningEnabled && context.RulePairs?.Any(r => r.Matches(first.Handle, second.Handle)) == true) return 1;
        if (context.Focus is { Companion: not 0 } f &&
            ((f.Main == first.Handle && f.Companion == second.Handle) || (f.Main == second.Handle && f.Companion == first.Handle))) return 1;
        if (context.PairPlanningEnabled && context.Placement?.Any(p => p.Confidence >= .4 &&
            (p.Window == first.Handle && p.Partner == second.Handle || p.Window == second.Handle && p.Partner == first.Handle)) == true) return 1;
        if (context.PairHints?.Any(h => h.Relation != TaskRelation.Automatic &&
            ((h.First == first.Handle && h.Second == second.Handle) ||
             (h.First == second.Handle && h.Second == first.Handle))) == true) return 1;
        if (context.PairPlanningEnabled && context.Focus is { Main: not 0 } focus &&
            (first.Handle == focus.Main || second.Handle == focus.Main))
        {
            var other = first.Handle == focus.Main ? second : first;
            if (context.Attention?.GetValueOrDefault(other.Handle) is { Weight: >= .35, SharedUse: >= .35 }) return 1;
        }
        var a = first.VisualRect; var b = second.VisualRect;
        if (a.Intersect(b).Area > 0) return 1;
        var scale = Math.Max(1, Math.Min(first.Dpi, second.Dpi)) / 96.0;
        var area = first.WorkArea;
        var radius = Math.Clamp(Math.Min(area.Width, area.Height) / scale * .18, 100, 260) * scale;
        // Retain full support inside the established reach; fade only through its outer band.
        double DistanceWeight(double gap) => 1 - SmoothStep((gap / radius - 1) / .35);
        double AxisWeight(double overlap) => SmoothStep((overlap - .15) / .20);
        return Math.Max(AxisWeight(a.VerticalOverlapRatio(b)) * DistanceWeight(RectI.IntervalGap(a.Left, a.Right, b.Left, b.Right)),
            AxisWeight(a.HorizontalOverlapRatio(b)) * DistanceWeight(RectI.IntervalGap(a.Top, a.Bottom, b.Top, b.Bottom)));
    }

    private static double SmoothStep(double value)
    {
        var x = Math.Clamp(value, 0, 1);
        return x * x * (3 - 2 * x);
    }
}
