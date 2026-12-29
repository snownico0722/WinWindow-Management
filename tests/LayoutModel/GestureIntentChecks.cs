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
        LayoutHabit[] SizeHistory((int Width, int Height) main, (int Width, int Height) peer) =>
            new[] { main, peer }.SelectMany((size, i) => Enumerable.Range(1, 8).Select(sample =>
                new LayoutHabit(now.AddHours(-sample), IntentEvidence.ContextFor(area), $"app-{i + 1}", $"app-{2 - i}",
                    .5, size.Width / (double)area.Width, 0, -1, false, Height: size.Height / (double)area.Height,
                    Edited: HorizontalEdit.Width))).ToArray();
        var history = SizeHistory((1100, 800), (1000, 700));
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
                // 落点相同，横向移开时不可重新挤回；从同侧上下移动时仍应比较可信的尺寸。
                var reveal = LayoutDispatch.Create(LayoutRoute.Smart, visible, new(strength), null, desk, pair);
                check(reveal.PreservesManualEdit && reveal.Moves.Count == 0 && reveal.Layers.Count == 0 &&
                    !pair.Decision.CanReclaim(reveal),
                    $"{strength} learned size cannot recapture space the user just revealed at x={x}");
                var independent = pair with { RecentGesture = gesture with { StartRect = gesture.EndRect with { Y = 35 } } };
                var frames = Solve(independent, LayoutRoute.Smart, strength);
                check(frames[0] is { Width: 1100, Height: 800 } && frames[1] is { Width: 1000, Height: 700 } &&
                    frames[0].Intersect(frames[1]).Area > 0 && frames.All(r => r.Intersect(area) == r),
                    $"{strength} release at x={x} restores both learned work surfaces, retaining usable overlap");
                var single = Solve(independent with { LocalPlacementWindow = 1 }, LayoutRoute.Smart, strength);
                check(single[0].Width > 800 && single[1] == desk[1].VisualRect,
                    $"{strength} single-window geometry constraint uses the same demand without moving its peer");
            }
            // 同一扇窗从系统或用户的落点被再次抓起。即使拖过原位置，也不能再用旧尺寸接管。
            foreach (bool system in new[] { false, true })
            {
                var historyBefore = new ForegroundHistory();
                var origin = desk[0] with { VisualRect = gesture.StartRect with { X = 612 } };
                var atStart = desk[0] with { VisualRect = gesture.StartRect };
                if (system)
                    historyBefore.Submitted(new([new(origin, atStart.VisualRect)], [], []), [origin, desk[1]], 1_000);
                else
                    historyBefore.Placed(atStart, gesture with { StartRect = origin.VisualRect, EndRect = atStart.VisualRect },
                        1_000, [atStart, desk[1]]);
                historyBefore.Placed(desk[0], gesture, 2_900, desk);
                historyBefore.Resolve(desk, 2_915, out var atRelease);
                var live = pair with { Attention = new Dictionary<nint, LayoutAttention>
                    { [1] = pair.Attention![1] with { LastEdit = atRelease[1].LastEdit }, [2] = pair.Attention[2] } };
                var captured = RecordedLayoutInput.Capture(LayoutRoute.Smart, new(), null, desk, visible, live);
                var restored = System.Text.Json.JsonSerializer.Deserialize<RecordedLayoutInput>(
                    System.Text.Json.JsonSerializer.Serialize(captured))!;
                var held = LayoutDispatch.Create(restored.Route, restored.Visible(), restored.Options, null, restored.Desktop, restored.Context);
                check(held.Moves.Count == 0 && held.Layers.Count == 0 && held.PreservesManualEdit &&
                    atRelease[1].RecentReturn == null && atRelease[1].LastEdit?.Regrabbed == true,
                    $"a re-grab outranks strong size history without inventing a reversal (system={system}, x={x})");
                historyBefore.Resolve([desk[0] with { ProcessId = 101 }, desk[1]], 2_950, out var replaced);
                check(replaced.GetValueOrDefault(1)?.LastEdit == null, "a reused handle cannot inherit a manual adjustment");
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
        var focus = new LayoutFocus(1, 0, 0);
        var active = new LayoutAttention(1, 1, .85, 0, true);
        foreach (int dx in new[] { 223, 224, 225 })
        {
            WindowSnapshot[] desktop = [Window(1, new(300, 280, 800, 500)), Window(2, new(300 + dx, 170, 800, 500))];
            var task = new TaskLayoutContext(Focus: focus, Attention: new Dictionary<nint, LayoutAttention> { [1] = active },
                ExplicitArrange: true);
            var plan = LayoutDispatch.Create(LayoutRoute.ManualAlgorithm, analyzer.SelectForManualArrange(desktop, true),
                new(), null, desktop, task);
            var relation = plan.Groups.Single().Task!.Relations.Single();
            var frames = TaskLayoutSession.Project(desktop, plan);
            check(relation.Joint == relation.Parked && frames[1].VisualRect == desktop[1].VisualRect &&
                frames[0].VisualRect.Width > desktop[0].VisualRect.Width,
                $"manual arrange preserves the unknown stack at {dx}px offset while making room for the active window");
        }

        foreach (int gap in new[] { 20, 400 })
        {
            WindowSnapshot[] desktop = [Window(1, new(40, 180, 650, 500)), Window(2, new(690 + gap, 200, 650, 500))];
            var visible = analyzer.SelectVisibleWorkingSet(desktop).ToArray();
            var associated = new LayoutAttention(.9, .85, .85, .9, false);
            var signals = new Dictionary<nint, LayoutAttention> { [1] = active, [2] = associated };
            var task = new TaskLayoutContext(Focus: focus, Attention: signals, UseWorkingPairs: true, GestureAnchor: 1,
                RecentGesture: new(1, desktop[0].VisualRect with { X = 360 }, desktop[0].VisualRect,
                    area, ManualGestureKind.Move, [], 400, 80));
            check(IntentLayoutPlanner.TaskAffinity(desktop[0], desktop[1], task) == 1,
                $"spatial grouping preserves direct task evidence across a {gap}px gap");
            var pair = IntentLayoutPlanner.ResolveWorkingPair(visible, task);
            var entries = desktop.Select(w => (w, (string?)$"app-{w.Handle}", w.Handle.ToString())).ToArray();
            foreach (var (mainSize, peerSize) in new[] { ((960, 620), (810, 550)), ((540, 660), (920, 430)) })
            {
                var habits = SizeHistory(mainSize, peerSize);
                var bound = PlacementPreferences.Bind(entries, pair.Focus!, habits, [], now);
                var learned = pair with { Placement = bound };
                var fromSide = LayoutDispatch.Create(LayoutRoute.Smart, visible, new(), null, desktop, learned);
                bool cleared = !task.RecentGesture!.StartRect.Intersect(desktop[1].VisualRect).IsEmpty;
                check(cleared ? fromSide.PreservesManualEdit && fromSide.Moves.Count == 0 : !fromSide.PreservesManualEdit,
                    $"release scope follows exposed area, independent of the preferred sizes and gap {gap}");
                var free = learned with { RecentGesture = task.RecentGesture with { StartRect = desktop[0].VisualRect with { Y = 30 } } };
                var plan = LayoutDispatch.Create(LayoutRoute.Smart, visible, new(), null, desktop, free);
                var frames = TaskLayoutSession.Project(desktop, plan);
                var mainFrame = frames[0].VisualRect;
                var peerFrame = frames[1].VisualRect;
                check(pair.Focus?.Companion == 2 && bound.Length == 2 &&
                    (mainFrame.Width, mainFrame.Height) == mainSize && (peerFrame.Width, peerFrame.Height) == peerSize,
                    $"release follows the current pair's recorded sizes {mainSize} and {peerSize} across a {gap}px gap");
            }

            var third = Window(3, new(740, 750, 300, 260));
            var three = analyzer.SelectVisibleWorkingSet([.. desktop, third]).ToArray();
            signals[3] = associated;
            check(IntentLayoutPlanner.ResolveWorkingPair(three, task).Focus?.Companion == 0,
                $"two plausible partners at a {gap}px gap stay ambiguous");
            signals[3] = associated with { Association = 0 };
            check(IntentLayoutPlanner.ResolveWorkingPair(three, task).Focus?.Companion == 2,
                $"a nearby independent window cannot displace the associated partner at a {gap}px gap");
            signals[2] = new(0, 0, 0, 0, false);
            check(IntentLayoutPlanner.ResolveWorkingPair(visible, task).Focus?.Companion == 0,
                $"distance and size history alone cannot identify a partner at a {gap}px gap");
        }

        var small = Window(1, new(580, 180, 520, 360));
        var preferred = new PlacementPreference(1, 0, .45, 280d / area.Width, 0, -1, .94, Height: 300d / area.Height,
            PreferCenter: false, AxisConfidence: new(0, .94, .94, 0));
        var release = new TaskLayoutContext(Focus: focus, GestureAnchor: 1, Placement: [preferred],
            Attention: new Dictionary<nint, LayoutAttention> { [1] = active }, RecentGesture: new(1,
                small.VisualRect with { X = 180 }, small.VisualRect, area, ManualGestureKind.Move, [], 355, 72));
        foreach (var floors in new WindowSizeFloor[][] { [], [new(1, 180, 120)], [new(1, 340, 0)] })
        {
            var task = release with { SizeFloors = floors };
            var plan = LayoutDispatch.Create(LayoutRoute.Smart, analyzer.SelectVisibleWorkingSet([small]), new(), null, [small], task);
            var frame = TaskLayoutSession.Project([small], plan).Single().VisualRect;
            check(frame.Width == Math.Max(280, floors.FirstOrDefault()?.MinWidth ?? 0) && frame.Height == 300,
                "a compact learned size applies down to the observed per-axis limit");
        }
        var widthOnly = release with { Placement = [preferred with { Height = 160d / area.Height,
            AxisConfidence = new(0, .94, .1, 0) }] };
        check(widthOnly.MinimumLayoutSize(small, new()) == (280, 220) &&
            (release with { Placement = [] }).MinimumLayoutSize(small, new()) == (320, 220),
            "an unknown axis retains its own fallback independently of a trusted width");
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
