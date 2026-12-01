using NeatWin.Core;

internal static class StandardWorkspaceChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var area = new RectI(0, 0, 2560, 1380);
        WindowSnapshot Window(int id, RectI frame, bool resizable = true) =>
            new(id, frame, frame, area, 1, default, resizable, id == 1, true, id - 1, 120, (uint)id);
        var start = new RectI(0, 37, 1382, 1204);
        var end = start with { Width = 1302 };
        var focus = Window(1, end);
        var neighbor = Window(2, new(1278, 209, 1282, 1000), resizable: false);
        var buried = Window(3, new(5, 160, 1200, 900));
        var sliver = Window(4, new(2, 205, 1350, 980));
        var desktop = new[] { focus, neighbor, buried, sliver };
        var analyzer = new VisibilityAnalyzer();
        var visible = analyzer.SelectForManualArrange(desktop, false);
        var gesture = new ManualWindowGesture(1, start, end, area, ManualGestureKind.Resize, [], 1220, 85, ReleasedTick: 1000)
            { ProcessId = 1 };
        var options = new TidyOptions(SmartStrength: SmartTidyStrength.Balanced);
        var ctx = new TaskLayoutContext(RecentGesture: gesture, GestureAnchor: 1, Focus: new(1, 0, 0),
            UseWorkingPairs: true, Attention: new Dictionary<nint, LayoutAttention> { [1] = new(1, 1, .95, 0, true) });

        var scope = VisibilityAnalyzer.SelectStandardWorkspace(visible);
        check(scope.Select(v => v.Window.Handle).SequenceEqual(new nint[] { 1, 2 }),
            "standard can arrange the focused window and a substantial neighbor, with the buried and sliver windows excluded");
        var direct = FollowHandAssistant.Decide(gesture, scope, options, SmartInteractionContext.Empty, SmartPersonalizationState.Default);
        check(direct.ShouldApply && direct.TargetRect == end with { Width = neighbor.VisualRect.Left },
            "balanced single-window correction reaches the zero-gap neighbor edge and leaves the other three edges fixed");
        var standard = LayoutDispatch.Create(LayoutRoute.Smart, visible, options, null, desktop, ctx with { StandardWorkspace = true });
        var full = LayoutDispatch.Create(LayoutRoute.Smart, visible, options, null, desktop, ctx);
        var left = standard.Moves.SingleOrDefault(m => m.Window.Handle == focus.Handle);
        check(left?.TargetVisualRect == direct.TargetRect && full.Moves.Any(m => m.Window.Handle == focus.Handle &&
            m.TargetVisualRect == direct.TargetRect) && standard.Moves.All(m => m.Window.Handle is 1 or 2),
            "standard and full share the balanced release correction without widening standard's movable workspace");

        var scheduler = new AutomaticLayoutScheduler();
        scheduler.Reset(AutomaticLayoutMode.Standard, [focus with { VisualRect = start }, neighbor], 0);
        scheduler.GestureStarted(focus.Handle);
        scheduler.GestureCompleted(gesture, 1000);
        check(scheduler.Observe(desktop, 1000, busy: true) is null &&
            scheduler.Observe(desktop, 1020, busy: false)?.Trigger == LayoutTrigger.AfterGesture &&
            scheduler.Observe([focus with { IsForeground = false }, neighbor with { IsForeground = true }], 2500, busy: false) is null &&
            scheduler.Observe(desktop, 3000, busy: false, newTaskOpeningReady: true)?.Trigger == LayoutTrigger.NewTaskOpening &&
            AutomaticLayoutPolicy.Read(5, false) == AutomaticLayoutMode.Standard,
            "standard waits for release, handles confirmed openings, and leaves ordinary focus changes to full");

        var overlapScene = new[] { Window(1, new(0, 140, 1780, 1120)), Window(2, new(770, 0, 1680, 1120)) };
        var overlapScope = analyzer.SelectForManualArrange(overlapScene, false);
        var overlapContext = new TaskLayoutContext(Focus: new(1, 2, 3, "handoff"), ExplicitArrange: true, UseWorkingPairs: true,
            Attention: new Dictionary<nint, LayoutAttention> { [1] = new(1, 1, .95, 0, true), [2] = new(.8, .8, .75, 0, false) });
        var overlap = LayoutDispatch.Create(LayoutRoute.Smart, overlapScope, options, null, overlapScene, overlapContext);
        check(overlap.Groups.SelectMany(g => g.Candidates).Any(c => c.Kind is "edge-row" or "stack" && c.Cost.HasValue),
            "window frames larger than the display can compete at their original size as overlapping candidates");
    }
}
