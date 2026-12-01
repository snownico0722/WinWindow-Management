using NeatWin.Core;

internal static class GestureIntentChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var area = new RectI(0, 0, 1920, 1040);
        WindowSnapshot Window(int id, RectI frame) => new(id, frame, frame, area, 1, default, true, id == 1,
            true, id - 1, 96, (uint)id);
        var analyzer = new VisibilityAnalyzer();
        var now = DateTimeOffset.UnixEpoch.AddDays(2);
        var history = new[] { (Id: 1, Width: 1100, Height: 800), (Id: 2, Width: 1000, Height: 700) }
            .SelectMany(w => Enumerable.Range(1, 8).Select(i => new LayoutHabit(now.AddHours(-i),
                IntentEvidence.ContextFor(area), $"app-{w.Id}", $"app-{3 - w.Id}", .5, w.Width / (double)area.Width,
                0, -1, false, Height: w.Height / (double)area.Height, Edited: HorizontalEdit.Width))).ToArray();
        foreach (int x in new[] { 179, 181 })
        {
            WindowSnapshot[] desk = [Window(1, new(x, 140, 800, 500)), Window(2, new(1090, 300, 800, 500))];
            var visible = analyzer.SelectForManualArrange(desk, true);
            var gesture = new ManualWindowGesture(1, desk[0].VisualRect with { X = 710 }, desk[0].VisualRect, area,
                ManualGestureKind.Move, [], 280, 360) { ProcessId = 1 };
            var task = new TaskLayoutContext(RecentGesture: gesture, GestureAnchor: 1, Focus: new(1, 0, 0), UseWorkingPairs: true,
                Attention: new Dictionary<nint, LayoutAttention> { [1] = new(1, 1, .85, .9, true), [2] = new(.9, .85, .85, .9, false) });
            var entries = desk.Select(w => (w, (string?)$"app-{w.Handle}", w.Handle.ToString())).ToArray();
            PlacementPreference[] Bind(LayoutFocus f) => PlacementPreferences.Bind(entries, f, history, [], now);
            var pair = IntentLayoutPlanner.ResolveWorkingPair(visible.ToArray(), task with { Placement = Bind(task.Focus!) });
            check(Bind(task.Focus!).Length == 0 && pair.Focus?.Companion == 2 && Bind(pair.Focus!).Length == 2,
                $"release at x={x} binds size-only history after attention independently identifies its partner");
            pair = pair with { Placement = Bind(pair.Focus!), PairHints = [new(1, 2, TaskRelation.JointView)] };
            RectI[] Solve(TaskLayoutContext ctx, LayoutRoute route, SmartTidyStrength strength)
            {
                var plan = LayoutDispatch.Create(route, visible, new(SmartStrength: strength), null, desk, ctx);
                return TaskLayoutSession.Project(desk, plan).Select(w => w.VisualRect).ToArray();
            }
            foreach (var strength in new[] { SmartTidyStrength.Balanced, SmartTidyStrength.Assertive })
            {
                var frames = Solve(pair, LayoutRoute.Smart, strength);
                check(frames[0] is { Width: 1100, Height: 800 } && frames[1] is { Width: 1000, Height: 700 } &&
                    frames[0].Intersect(frames[1]).Area > 0 && frames.All(r => r.Intersect(area) == r),
                    $"{strength} release at x={x} restores both learned work surfaces, retaining usable overlap");
                var single = Solve(pair, LayoutRoute.LightAssist, strength);
                check(single[0].Width > 800 && single[1] == desk[1].VisualRect,
                    $"{strength} legacy single-window permission uses the same demand without moving its peer");
            }
            var saved = RecordedTaskSignals.From(pair, new Dictionary<nint, int> { [1] = 1, [2] = 2 });
            var replay = saved.ApplyToReplay(new(UseWorkingPairs: true, PairHints: pair.PairHints));
            check(Solve(replay, LayoutRoute.Smart, SmartTidyStrength.Balanced).SequenceEqual(
                Solve(pair, LayoutRoute.Smart, SmartTidyStrength.Balanced)), "replay regenerates the layout from raw release evidence");
            var finalSize = pair with { RecentGesture = gesture with { Kind = ManualGestureKind.Resize,
                StartRect = gesture.EndRect with { Width = 690 } } };
            check(Solve(finalSize, LayoutRoute.Smart, SmartTidyStrength.Assertive)[0].Width == 800,
                "a width edited this gesture takes precedence over the learned width");
        }
        WindowSnapshot[] stacked = [Window(1, new(180, 140, 800, 500)), Window(2, new(790, 300, 800, 500))];
        var alternating = new TaskLayoutContext(Focus: new(1, 2, 8), UseWorkingPairs: true, GestureAnchor: 1,
            PairHints: [new(1, 2, TaskRelation.Alternating)], RecentGesture: new(1, stacked[0].VisualRect with { X = 710 },
                stacked[0].VisualRect, area, ManualGestureKind.Move, [], 290, 360),
            Attention: new Dictionary<nint, LayoutAttention> { [1] = new(1, 1, .4, .6, true), [2] = new(.5, .5, .1, .35, false) });
        foreach (var strength in Enum.GetValues<SmartTidyStrength>())
        {
            var plan = LayoutDispatch.Create(LayoutRoute.Smart, analyzer.SelectVisibleWorkingSet(stacked), new(SmartStrength: strength),
                null, stacked, alternating);
            check(plan.Moves.Count == 0 && plan.Layers.Count == 0, $"{strength} keeps an established alternating stack at its drop location");
        }
    }
}
