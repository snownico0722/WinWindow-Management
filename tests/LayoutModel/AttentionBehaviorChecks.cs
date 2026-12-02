using NeatWin.Core;

internal static class AttentionBehaviorChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var area = new RectI(0, 0, 1600, 900);
        var now = DateTimeOffset.UnixEpoch.AddDays(10);
        WindowSnapshot Window(int id, RectI r) => new(id, r, r, area, 1, default, true, id == 1, true, id - 1, 96, (uint)id);
        var analyzer = new VisibilityAnalyzer();
        IntentLayoutPlan Plan(WindowSnapshot[] desktop, TaskLayoutContext context) =>
            LayoutDispatch.Create(context.ExplicitArrange ? LayoutRoute.ManualAlgorithm : LayoutRoute.Smart,
                analyzer.SelectForManualArrange(desktop, true), new(), null, desktop, context);

        var visits = new Dictionary<nint, LayoutAttention> { [1] = new(1, .9, .9, 0, true), [2] = new(.9, .9, .9, .8, false) };
        var solo = new TaskLayoutContext(UseWorkingPairs: true, Focus: new(1, 0, 0), Attention: visits, GestureAnchor: 1);
        foreach (int left in new[] { 110, 211, 212, 503, 780 })
        {
            var frame = new RectI(left, 220, 600, 386);
            var window = Window(1, frame);
            var gesture = new ManualWindowGesture(1, frame with { X = left - 180 }, frame, area, ManualGestureKind.Move, [], 410, 96);
            var drag = solo with { RecentGesture = gesture };
            var plain = Plan([window], drag);
            var preference = new PlacementPreference(1, 0, .5, .47, 0, -1, .92, Height: .54, PreferCenter: false);
            var learned = Plan([window], drag with { Placement = [preference] });
            check(plain.Moves.Count == 0 && TaskLayoutSession.Project([window], learned)[0].VisualRect.Width > frame.Width,
                $"moving the drop across the desktop preserves size without size evidence and uses the same learned width at x={left}");
        }

        var readingWindow = Window(1, new(463, 170, 670, 390));
        var readingFrame = readingWindow.VisualRect;
        var activeUse = new Dictionary<nint, string> { [1] = "reading" };
        foreach (var app in new[] { "code", "unlisted-editor" })
        {
            var focus = solo.Focus!;
            TaskWindowHint[] Hints(IReadOnlyDictionary<nint, string>? actual) =>
                WindowUseRoles.Bind([readingWindow], [], focus, visits, [], _ => WindowUseRoles.Identify(app, "Chrome_WidgetWin_1"),
                    keyboardRoot: 1, instanceUses: actual);
            var drag = solo with { RecentGesture = new(1, readingFrame with { Y = 0 }, readingFrame, area, ManualGestureKind.Move, [], 320, 100),
                Placement = [new(1, 0, .5, .56, 0, -1, .94, PreferCenter: false)] };
            RectI Result(IReadOnlyDictionary<nint, string>? actual) => TaskLayoutSession.Project([readingWindow],
                Plan([readingWindow], drag with { WindowHints = Hints(actual), InstanceUses = actual }))[0].VisualRect;
            check(Result(null).Width > readingFrame.Width && Result(activeUse).Width == readingFrame.Width,
                "the same reading gesture protects wrap width in known and unrecognized programs; ordinary foreground input allows learned sizing");
        }

        foreach (int switches in new[] { 3, 4 })
        foreach (int x in new[] { 621, 622 })
        {
            WindowSnapshot[] pair = [Window(1, new(230, 140, 700, 470)), Window(2, new(x, 140, 700, 470))];
            var ctx = new TaskLayoutContext(Focus: new(1, 2, switches), UseWorkingPairs: true, Attention: visits)
                { IsWorkspaceObservation = true, WorkspaceCause = WorkspaceChangeCause.Focus };
            var group = Plan(pair, ctx).Groups.Single();
            check(group.Candidates.Any(c => c.Kind == "keep") && group.Candidates.Any(c => c.Kind != "keep" && c.Cost.HasValue),
                "foreground and peer exposure participate in selection on both sides of the old activation shortcut");
        }

        foreach (int y in new[] { 19, 20, 21 })
        {
            WindowSnapshot[] pair = [Window(1, new(280, 120, 760, 435)), Window(2, new(400, 120 + y, 760, 435))];
            var group = Plan(pair, new(ExplicitArrange: true, Focus: new(1, 2, 5), UseWorkingPairs: true, Attention: visits)).Groups.Single();
            check(group.Candidates.Any(c => c.Kind == "weighted-pair-projection"),
                "vertical offset keeps the shared reading-width proposal available");
        }

        var rear = Window(2, new(840, 160, 540, 410));
        var front = Window(1, rear.VisualRect with { X = 300 });
        foreach (double ratio in new[] { .29, .53, .72 })
        {
            var history = new List<LayoutHabit>();
            var end = front.VisualRect with { X = 300 + (int)Math.Round(front.VisualRect.Width * ratio) };
            var before = end with { X = end.X + 60 };
            var use = new PlacementUseObservation(1, 2, false, []);
            for (int episode = 0; episode < 6; episode++)
            {
                var t = now.AddMinutes(episode * 6);
                WorkspaceFrame Snapshot(RectI r) => new(t, [
                    new(1, r, area, 96, 0, true, false, true, 1, AppKey: "front"),
                    new(2, rear.VisualRect, area, 96, 1, false, false, true,
                        1 - r.Intersect(rear.VisualRect).Area / (double)rear.VisualRect.Area, AppKey: "rear")]);
                var observed = new WindowAdjustmentObservation(t, "comparison", 1, before, end, area, area, 96, 380, [], "stable",
                    StartContext: Snapshot(before), SettledContext: Snapshot(end), StartUsage: use, TrialFirstGestureId: episode + 1);
                history.Add(LayoutHabits.Observe(observed)!);
            }
            var ctx = new TaskLayoutContext(ExplicitArrange: true, Focus: new(1, 2, 4), UseWorkingPairs: true);
            var placement = PlacementPreferences.Bind([(front, "front", "1"), (rear, "rear", "2")], ctx.Focus!, history, [],
                now.AddHours(1), (_, _) => PlacementUsage.Joint);
            var group = Plan([front, rear], ctx with { Placement = placement }).Groups.Single();
            var preferred = placement.Single(p => p.Window == 1);
            check(Math.Abs(preferred.InnerOverlap!.Value - ratio) < 1d / front.VisualRect.Width &&
                group.Candidates.Any(c => c.Kind == "working-overlap" && c.Cost.HasValue),
                "repeated depth survives observation and binding and competes even when both original widths fit");

            // 单独改变叠放要求，不给窗口任何绝对位置偏好。
            var depthOnly = preferred with { PreferCenter = false, Order = 0 };
            var deep = Plan([front, rear], ctx with { Placement = [depthOnly] });
            var flat = Plan([front, rear], ctx with { Placement = [depthOnly with { InnerOverlap = 0 }] });
            double KeepCost(IntentLayoutPlan p) => p.Groups.Single().Candidates.First(c => c.Kind == "keep").Breakdown!.PairPlacement;
            var frames = TaskLayoutSession.Project([front, rear], deep);
            var separate = TaskLayoutSession.Project([front, rear], flat);
            check(KeepCost(deep) > KeepCost(flat) &&
                frames[0].VisualRect.HorizontalOverlapRatio(frames[1].VisualRect) >
                separate[0].VisualRect.HorizontalOverlapRatio(separate[1].VisualRect),
                "the same roomy desktop selects a deeper stack when the independently learned preference changes");
        }

        var deepRule = new CompiledLayoutRules(Version: 3, RolePairs: [new("foreground", "companion", "either", .72)]);
        check(deepRule.IsValid() && !(deepRule with { RolePairs = [new("foreground", "companion", "either", 1.01)] }).IsValid(),
            "imported depth accepts the full physical range and rejects values outside it");

        var vote = new LayoutHabit(now, IntentEvidence.ContextFor(area), "front", null, .5, .46, 0, -1, false, Edited: HorizontalEdit.Width);
        foreach (int shift in new[] { 1, 21 })
        {
            LayoutHabit[] votes = [];
            foreach (int i in new[] { 0, 1, 2 })
            {
                var sample = vote with { Time = now.AddMinutes(shift + 20 * i), Trial = new("s", i + 1) };
                votes = LayoutHabits.Add(votes, sample);
                votes = LayoutHabits.Add(votes, sample with { Time = sample.Time.AddSeconds(15) });
            }
            var pref = LayoutHabits.Resolve(votes, front, "front", null, 0, now.AddMinutes(shift + 41));
            check(votes.Length == 3 && pref is { PreferWidth: true, Width: .46 },
                "three separate trials have the same vote count across clock boundaries; replaying each trial contributes once");
        }
    }
}
