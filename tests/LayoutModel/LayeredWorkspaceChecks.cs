using NeatWin.Core;

internal static class LayeredWorkspaceChecks
{
    internal static void Run(Action<bool, string> check)
    {
        foreach (var (width, height, dpi) in new[] { (1920, 1080, 96u), (2880, 1620, 144u), (2520, 1080, 96u) })
        foreach (bool mirror in new[] { false, true })
        {
            var area = new RectI(-width, 32, width, height);
            RectI Frame(double x, double y, double w, double h) => new(
                area.X + (int)Math.Round((mirror ? 1 - x - w : x) * width), area.Y + (int)Math.Round(y * height),
                (int)Math.Round(w * width), (int)Math.Round(h * height));
            WindowSnapshot W(int id, RectI r, bool resizable = true) =>
                new(id, r, r, area, 1, default, resizable, id == 1, true, id - 1, dpi, (uint)(3000 + id));
            var task = new TaskLayoutContext(UseWorkingPairs: true, Focus: new(1, 2, 3),
                Attention: new Dictionary<nint, LayoutAttention> { [1] = new(1, 1, .9, .9, true), [2] = new(.9, .8, .9, .8, false) })
                { IsWorkspaceObservation = true, Diagnostics = new(TraceCandidateAxes: true) };
            IntentLayoutPlan Plan(WindowSnapshot[] ws, TaskLayoutContext ctx) => LayoutDispatch.Create(LayoutRoute.Smart,
                new VisibilityAnalyzer().SelectVisibleWorkingSet(ws, includeStackAccess: true), new(), null, ws, ctx);
            var front = W(1, Frame(0, .08, .64, .83), false);
            var rear = W(2, Frame(.03, .12, .60, .76), false);
            var windows = new[] { front, rear };
            var plan = Plan(windows, task);
            var projected = TaskLayoutSession.Project(windows, plan);
            long Visible(WindowSnapshot[] ws) => new VisibilityAnalyzer().SelectForManualArrange(ws, false)
                .Single(v => v.Window.Handle == 2).VisibleArea;
            string display = $"{width}x{height}/{dpi}, mirrored={mirror}";
            check(projected[0].VisualRect == front.VisualRect && projected[1].VisualRect.Width == rear.VisualRect.Width &&
                projected[1].VisualRect.Height == rear.VisualRect.Height && Visible(projected) > Visible(windows) + area.Area * .15 &&
                !projected[0].VisualRect.Intersect(projected[1].VisualRect).IsEmpty && plan.Layers.Count == 0,
                $"a buried recent companion exposes spare screen without shrinking either frame or shifting the reader ({display})");
            var switched = new[] { projected[1] with { ZOrder = 0, IsForeground = true },
                projected[0] with { ZOrder = 1, IsForeground = false } };
            var next = Plan(switched, task with { Focus = new(2, 1, 4) });
            check(next.Moves.Count == 0 && next.Layers.Count == 0,
                $"switching to the exposed companion opens its original working frame in place ({display})");
            var unrelated = rear with { Handle = 30, ProcessId = 30030 };
            check(!Plan([front, unrelated], task with { Focus = new(1, 0, 0) }).Moves.Any(m => m.Window.Handle == 30),
                $"an unrelated covered window stays in the background ({display})");
            var reference = new ReferenceExposure(rear, windows, "visible-background", .1);
            check(reference.ExposurePrice(.4) < reference.ExposurePrice(.35) &&
                Math.Abs(reference.ExposurePrice(reference.Before)) < 1e-9,
                $"two legal layouts can differ in the amount of visible external reference ({display})");
            var full = W(1, area, false);
            var fullPlan = Plan([full, rear], task with { WindowHints = [new(1, UsefulWidthDip: 3200)] });
            check(fullPlan.Groups.Single().Task?.Objectives?[0].WorkingSurface?.Width > area.Width,
                $"a single task may request more logical width than this monitor can expose ({display})");
            check(fullPlan.Moves.Count == 0 && fullPlan.Layers.Count == 0,
                $"one immovable reading surface consumes the budget without reshuffling the hidden peer ({display})");
        }

        CheckHandoffAndVideo(check);
        CheckReturnAfterResize(check);
        CheckBackgroundBrowser(check);
        CheckHorizontalReading(check);
        CheckLateralRelief(check);

        var fullBenefit = new TaskCostBreakdown(0, 0, 0, 0, 0, 0, 0, 0, Goal: new(.1, .2, .3), Interruption: .8);
        var simpler = fullBenefit with { Interruption = .1 };
        check(IntentLayoutPlanner.PreservesWorkspaceBenefit(fullBenefit, simpler) &&
            !IntentLayoutPlanner.PreservesWorkspaceBenefit(fullBenefit, simpler with { Goal = fullBenefit.Goal with { Gesture = 1 } }) &&
            !IntentLayoutPlanner.PreservesWorkspaceBenefit(fullBenefit, simpler with { HorizontalSpace = .1 }) &&
            !IntentLayoutPlanner.PreservesWorkspaceBenefit(fullBenefit, simpler with { Goal = fullBenefit.Goal with { Main = .2 } }) &&
            !IntentLayoutPlanner.PreservesWorkspaceBenefit(fullBenefit, simpler with { Goal = fullBenefit.Goal with { Access = .3 } }),
            "simplification may remove redundant movement without giving up primary content, access or pair coverage");

        var surface = new WorkingSurfaceObjective(1200, 800, 1, .2);
        var screen = new RectI(0, 0, 1920, 1080);
        var background = new RectI(560, 50, 1200, 800);
        var covered = new RectI(0, 50, 1000, 800);
        var shrunk = new RectI(1000, 50, 760, 800);
        var seen = IntentLayoutPlanner.ScreenExposure(background, [covered, covered], screen, 96);
        var exposed = IntentLayoutPlanner.ScreenExposure(shrunk, [], screen, 96);
        check(Math.Abs(surface.ExposureLoss(background, seen) - surface.ExposureLoss(shrunk, exposed)) < 1e-8 &&
            surface.FrameLoss(background) < surface.FrameLoss(shrunk),
            "equal visible pixels receive equal exposure credit while the wider return frame retains separate value");
        check(surface.ExposureLoss(screen, IntentLayoutPlanner.ScreenExposure(screen, [], screen, 96)) ==
            surface.ExposureLoss(background, IntentLayoutPlanner.ScreenExposure(background, [], screen, 96)),
            "spare pixels beyond a satisfied working area do not reward expansion");
    }

    private static void CheckLateralRelief(Action<bool, string> check)
    {
        var area = new RectI(0, 0, 1920, 1040);
        WindowSnapshot W(int id, RectI rect, bool front = false, bool resize = true) =>
            new(id, rect, rect, area, 1, default, resize, front, true, front ? 0 : id, 96, (uint)id);
        TaskLayoutContext Task(int front = 1, bool manual = false) =>
            new(UseWorkingPairs: true, Focus: new(front, 3 - front, 3), ExplicitArrange: manual,
                Attention: new Dictionary<nint, LayoutAttention>
                { [front] = new(1, .9, .8, 0, true), [3 - front] = new(.9, .8, .8, .85, false) })
            {
                IsWorkspaceObservation = !manual, AllowGestureAssist = false, Diagnostics = new(true),
                WorkspaceCause = WorkspaceChangeCause.Focus | WorkspaceChangeCause.Order
            };
        IntentLayoutPlan Plan(WindowSnapshot[] windows, TaskLayoutContext ctx) =>
            LayoutDispatch.Create(ctx.ExplicitArrange ? LayoutRoute.ManualAlgorithm : LayoutRoute.Smart,
                new VisibilityAnalyzer().SelectForManualArrange(windows, true), new(), null, windows, ctx);
        static WindowSnapshot[] Switch(WindowSnapshot[] desktop) => [desktop[1] with { ZOrder = 0, IsForeground = true },
            desktop[0] with { ZOrder = 1, IsForeground = false }];
        foreach (bool mirror in new[] { false, true })
        foreach (bool manual in new[] { false, true })
        foreach (int front in new[] { 1, 2 })
        {
            RectI Flip(RectI r) => mirror ? r with { X = area.Right - r.Right } : r;
            var viewer = W(1, Flip(new(105, 70, 1010, 900)), front == 1, resize: false);
            var work = W(2, Flip(new(965, 40, 1100, 955)), front == 2);
            WindowSnapshot[] desktop = front == 1 ? [viewer, work] : [work, viewer];
            var result = Plan(desktop, Task(front, manual));
            var next = TaskLayoutSession.Project(desktop, result);
            var label = $"front={front}, mirror={mirror}, manual={manual}";
            check(result.Moves is [{ Window.Handle: 1 } move] && result.Layers.Count == 0 &&
                move.TargetVisualRect == Flip(new(0, 70, 1010, 900)),
                $"partial translation uses the free side without pulling the clipped neighbor inward ({label})");
            long Exposed(WindowSnapshot[] pair) => pair[1].VisualRect.Intersect(area).Area -
                pair[1].VisualRect.Intersect(area).Intersect(pair[0].VisualRect).Area;
            check(Exposed(next) - Exposed(desktop) == 105 * 900 &&
                Exposed(Switch(next)) - Exposed(Switch(desktop)) == 105 * 900 &&
                Plan(Switch(next), Task(3 - front)).Moves.Count == 0 &&
                Plan(next, Task(front, manual)).Moves.Count == 0,
                $"both focus orders gain real pixels and returning does not move the pair again ({label})");
        }

        var workRight = W(2, new(960, 50, 960, 920), true);
        var side = W(1, new(165, 80, 925, 860));
        WindowSnapshot[] overlap = [workRight, side];
        var active = Task(2);
        var separating = active with { GestureAnchor = 2, AllowGestureAssist = true, IsWorkspaceObservation = false,
            RecentGesture = new(2, workRight.VisualRect with { X = 620 }, workRight.VisualRect, area,
                ManualGestureKind.Move, [], 360, 50) { ProcessId = 2 } };
        var helped = Plan(overlap, separating);
        check(helped.PreservesManualEdit && helped.Moves is [{ Window.Handle: 1 } only] && helped.Layers.Count == 0 &&
            only.TargetVisualRect == side.VisualRect with { X = workRight.VisualRect.Left - side.VisualRect.Width },
            "an isolated drag exposing a companion can still use its spare outer space without resizing");
        var activeEdit = new ForegroundHistory();
        var peerResize = new ManualWindowGesture(1, side.VisualRect with { Width = 1180 }, side.VisualRect, area,
            ManualGestureKind.Resize, [], 280, 0);
        activeEdit.Placed(side with { IsForeground = true }, peerResize, 2_000);
        activeEdit.Resolve(overlap, 9_500, out var edited);
        var continuing = separating with { RecentGesture = separating.RecentGesture! with { DurationMilliseconds = 6_000 },
            Attention = new Dictionary<nint, LayoutAttention>
            { [1] = active.Attention![1] with { LastEdit = edited[1].LastEdit }, [2] = active.Attention[2] } };
        var kept = Plan(overlap, continuing);
        var replay = RecordedTaskSignals.From(continuing, new Dictionary<nint, int> { [1] = 1, [2] = 2 }).ApplyToReplay(new(UseWorkingPairs: true));
        check(kept.Moves.Count == 0 && kept.Layers.Count == 0 && kept.PreservesManualEdit &&
            Plan(overlap, replay).Moves.Count == 0 && replay.RecentGesture?.DurationMilliseconds == 6_000,
            "a slow drag that began right after editing its companion protects both, also in replay");
        check(Plan(overlap, continuing with { RecentGesture = separating.RecentGesture }).Moves.Count == 1 &&
            Plan(overlap, continuing with { ExplicitArrange = true }).Moves.Count == 1,
            "a later independent drag or an explicit request can use the same free space");
        var thirdEdit = continuing with { Focus = new(2, 3, 3) };
        check(GesturePlacement.FollowsPeerEdit(thirdEdit, 1) && !GesturePlacement.FollowsPeerEdit(thirdEdit, 3) &&
            !GesturePlacement.FollowsPeerEdit(thirdEdit with { AllowGestureAssist = false }, 1) &&
            !GesturePlacement.FollowsPeerEdit(thirdEdit with { ExplicitArrange = true }, 1),
            "changing the current partner preserves only the hand-set window for this release");
        var weak = active with { Attention = new Dictionary<nint, LayoutAttention>
            { [2] = new(1, 1, .8, 0, true), [1] = new(.7, .35, 0, .1, false) } };
        var quiet = Plan(overlap, weak);
        var session = new TaskLayoutSession();
        check(quiet.Moves.Count == 0 && session.Requested(overlap, quiet, DateTimeOffset.UnixEpoch, context: weak),
            "a switch without shared use does not authorize moving a neighbor");
        session.Verify(overlap);
        var stronger = session.PreserveVerifiedTask(overlap, active);
        var fixedPlan = Plan(overlap, stronger);
        check(session.PreserveVerifiedTask(overlap, weak).VerifiedTaskRepeat && !stronger.VerifiedTaskRepeat &&
            fixedPlan.Moves is [{ Window.Handle: 1, TargetVisualRect.X: 35 }],
            "stronger joint use reopens a verified keep and only the covered width is recovered");
        session.Requested(overlap, fixedPlan, DateTimeOffset.UnixEpoch, context: stronger);
        var verified = TaskLayoutSession.Project(overlap, fixedPlan);
        session.Verify(verified);
        check(session.PreserveVerifiedTask(Switch(verified), Task()).VerifiedTaskRepeat,
            "a verified translation survives focus reversal");
        var passive = weak with { Focus = new(2, 0, 0), WindowHints = [new(1, PassiveVisual: true, MediaCompanion: true)] };
        check(Plan(overlap, passive).Moves is [{ Window.Handle: 1, TargetVisualRect.X: 35 }],
            "a visible passive companion needs no typing and no minimum overlap");
        var fragment = W(3, new(115, 100, 960, 810));
        var direct = Task(2, true) with { Focus = new(2, 0, 0), Attention = new Dictionary<nint, LayoutAttention>() };
        check(Plan([.. overlap, fragment], direct).Moves is [{ Window.Handle: 1, TargetVisualRect.X: 35 }],
            "an idle sliver without a usable entry does not prevent explicit clearance");
        bool Relieved(IntentLayoutPlan p) => p.Groups.Any(g => g.Selected == "lateral-relief");
        check(!Relieved(Plan([.. overlap, fragment], direct with { WindowHints = [new(3, PassiveVisual: true)] })) &&
            !Relieved(Plan([.. overlap, fragment], direct with { WindowHints =
                [new(3, ProtectedRegions: [new(0, 0, .04, 1)])] })),
            "an actively viewed third surface or its protected strip cannot be spent on a pair");
        var third = W(3, new(0, 100, 85, 815));
        var limited = Plan([.. overlap, third], active with { WindowHints = [new(3, PassiveVisual: true)] });
        check(limited.Moves is [{ Window.Handle: 1, TargetVisualRect: var target }] &&
            target == side.VisualRect with { X = third.VisualRect.Right },
            "an outer reference limits the shift to the available part of the margin");
        check(!Relieved(Plan(overlap, active with { PairHints = [new(1, 2, TaskRelation.Alternating)] })) &&
            !Relieved(Plan(overlap, active with { Focus = new(2, 1, 1, "handoff") })) &&
            Plan(overlap, active with { LocalPlacementWindow = 2 }).Moves.All(m => m.Window.Handle == 2) &&
            Plan(overlap, active with { GestureAnchor = 1 }).Moves.All(m => m.Window.Handle != 1),
            "alternation, navigation, local authority and a manual anchor keep their meaning");

        WindowSnapshot[] shared = [W(1, new(76, 75, 1000, 880), true), W(2, new(866, 75, 980, 880))];
        var both = TaskLayoutSession.Project(shared, Plan(shared, Task()));
        check(both[0].VisualRect == shared[0].VisualRect with { X = 0 } &&
            both[1].VisualRect == shared[1].VisualRect with { X = 940 },
            "when neither margin is sufficient, combine both without reflow or vertical movement");
        WindowSnapshot[] sliver = [W(2, new(950, 60, 966, 930), true), W(1, new(120, 80, 990, 860))];
        check(Plan(sliver, Task(2)).Moves is [{ Window.Handle: 1, TargetVisualRect.X: 0 }],
            "recover the large empty strip without nudging the foreground for four extra pixels");
        WindowSnapshot[] centered = [W(1, new(150, 70, 810, 900), true), W(2, new(960, 70, 810, 900))];
        check(Plan(centered, Task()).Moves.Count == 0 && Plan(centered, Task(manual: true)).Moves.Count == 0 &&
            Plan(centered, Task(manual: true) with { WindowHints = [new(1, UsefulWidthDip: 1030)] })
                .Moves.Any(m => m.Window.Handle == 1 && m.TargetVisualRect.Width > 810),
            "empty margins confer no growth reward but measured width can still expand a working column");
        WindowSnapshot[] quietColumns = [W(1, new(150, 70, 810, 740), true), W(2, new(960, 70, 810, 740))];
        check(Plan(quietColumns, Task() with { Focus = new(1, 0, 0), Attention = new Dictionary<nint, LayoutAttention>
            { [1] = new(1, 1, 1, 0, true) } }).Moves.Count == 0,
            "a lower screen area fraction does not justify expanding into the unclicked column");

        // 已经用尽外侧空位时，后窗可用屏外边缘换回正文。随宽度、DPI 和方向变化，
        // 检查实际可见内容、标题入口和重复整理，不绑定特定窗口身份或目标像素。
        foreach (var (width, dpi) in new[] { (1600, 96u), (2240, 120u), (2880, 144u) })
        foreach (double fraction in new[] { .59, .615, .66 })
        foreach (bool mirror in new[] { false, true })
        {
            var work = new RectI(-width, 31, width, width * 9 / 16 - (int)dpi / 2);
            int span = (int)Math.Round(fraction * width);
            WindowSnapshot Column(int id, bool right)
            {
                var frame = new RectI(right != mirror ? work.Right - span : work.Left,
                    work.Top + 15, span, work.Height - 55);
                return W(id, frame, front: right, resize: false) with { WorkArea = work, Dpi = dpi };
            }
            WindowSnapshot[] pair = [Column(2, true), Column(1, false)];
            var ctx = Task(2) with { Displays = [new(1, work, work)] };
            var plan = Plan(pair, ctx);
            var next = TaskLayoutSession.Project(pair, plan);
            var before = IntentLayoutPlanner.ScreenExposure(pair[1].VisualRect, [pair[0].VisualRect], work, dpi);
            var r = next[1].VisualRect;
            var after = IntentLayoutPlanner.ScreenExposure(r, [next[0].VisualRect], work, dpi);
            string label = $"width={width}, share={fraction}, mirror={mirror}";
            check(plan.Moves is [{ Window.Handle: 1 }] && plan.Layers.Count == 0 &&
                r == pair[1].VisualRect with { X = r.X } && r.Width - r.Intersect(work).Width > 48 * dpi / 96 &&
                after.Visible >= before.Visible && after.CenterVisible > before.CenterVisible && after.AccessWidth >= dpi,
                $"distributing deep overlap improves the visible center while retaining a draggable title ({label})");
            check(Plan(next, ctx).Moves.Count == 0 && Plan(Switch(next), ctx with
                { Focus = Task().Focus, Attention = Task().Attention }).Moves.Count == 0,
                $"a usable outer edge survives re-arrangement and switching back ({label})");
        }

        TaskLayoutContext display = Task(2) with { Displays = [new(1, area, area)] };
        WindowSnapshot[] pressure = [W(2, new(752, 60, 1168, 910), true), W(1, new(0, 60, 1168, 910))];
        bool KeepsInside(TaskLayoutContext ctx) => Plan(pressure, ctx).Moves.All(m =>
            m.TargetVisualRect.Intersect(area) == m.TargetVisualRect);
        check(!KeepsInside(display with { Profile = new(AdaptiveEdges: true, AllowPeripheralBleed: false, MaximumBleedDip: 0) }),
            "adaptive layout compares substantial overflow even if an obsolete setting forbade clipping");
        check(KeepsInside(Task(2)) && KeepsInside(display with { Profile = new(AllowPeripheralBleed: false) }) &&
            KeepsInside(display with { Profile = new(MaximumBleedDip: 0) }) &&
            KeepsInside(display with { Displays = [new(1, area, area with { X = -40, Width = area.Width + 40 })] }),
            "an unknown display, disabled overflow or a taskbar on the outer edge does not permit clipping");
        check(KeepsInside(display with { WindowHints = [new(1, ProtectPeriphery: true)] }) &&
            KeepsInside(display with { WindowHints = [new(1, ProtectedRegions: [new(0, 0, .12, 1)])] }) &&
            KeepsInside(display with { Profile = new(ProtectWindowEdges: true) }),
            "application edges, protected content and personal edge protection outrank a geometric center prior");
        var hot = new double[16];
        hot[0] = 1;
        check(KeepsInside(display with { InteractionCells = new Dictionary<nint, double[]> { [1] = hot } }),
            "observed activity on the outer edge defeats the default center hypothesis");
        WindowSnapshot[] shallow = [W(2, new(855, 52, 1065, 920), true), W(1, new(0, 52, 1065, 920))];
        check(Plan(shallow, display).Moves.Count == 0,
            "a small center gain that cannot repay the loss after switching does not justify going off screen");
        var applied = Plan(pressure, display);
        var beforeReturn = pressure[1].VisualRect;
        var submitted = applied.Moves.Single().TargetVisualRect;
        var correction = PlacementCorrection.Observe(submitted, beforeReturn, beforeReturn, submitted, 96);
        var attention = display.Attention!.ToDictionary();
        attention[1] = attention[1] with { RecentReturn = correction };
        check(correction?.X != null && Plan(pressure, display with { Attention = attention }).Moves.Count == 0,
            "one direct manual return rejects the outward push without an undo shortcut");
        // 矮窗也能正常使用。另一侧还有可用空间时，一次算清两侧，不允许下一帧再挪或强制回屏。
        foreach (int margin in new[] { 0, 6, 88 })
        {
            WindowSnapshot[] compact = [W(2, new(748 - margin, 59, 1172, 838), true),
                W(1, new(0, 296, 1172, 610))];
            var move = Plan(compact, display);
            var placed = TaskLayoutSession.Project(compact, move);
            var focusBack = display with { Focus = Task().Focus, Attention = Task().Attention };
            int expectedRight = margin <= 10 ? compact[0].VisualRect.Right : area.Right;
            check(placed[1].VisualRect.Left < 0 && placed[0].VisualRect.Right == expectedRight &&
                placed[1].VisualRect.Height == compact[1].VisualRect.Height &&
                Plan(placed, display).Moves.Count == 0 && Plan(Switch(placed), focusBack).Moves.Count == 0,
                $"a short reference uses available width in one pass and stays reachable (margin={margin})");
        }
        var sideFill = W(1, new(0, 0, area.Width / 2, area.Height));
        check(Plan([pressure[0], sideFill], display).Moves.All(m => m.TargetVisualRect.Left >= area.Left),
            "a full-height side placement is not deliberately pushed off screen");

        foreach (bool positionOnly in new[] { false, true })
        {
            WindowSnapshot[] deep = [W(2, new(800, 50, 1120, 910), true), W(1, new(180, 80, 1110, 890))];
            var prior = new PlacementPreference(1, 0, .46, .58, 0, -1, .55,
                PreferWidth: !positionOnly, PreferCenter: positionOnly);
            var plan = Plan(deep, active with { Placement = [prior] });
            var next = TaskLayoutSession.Project(deep, plan);
            check(plan.Moves is [{ Window.Handle: 1 }] && next[1].VisualRect == deep[1].VisualRect with { X = 0 } &&
                next[0].VisualRect.HorizontalOverlapRatio(next[1].VisualRect) > OcclusionMetrics.HorizontalInsetFraction,
                $"a partial gain can keep both widths under a single-axis prior (position={positionOnly})");
        }

        foreach (bool mirror in new[] { false, true })
        foreach (uint dpi in new[] { 96u, 144u })
        {
            RectI Flip(RectI r) => mirror ? r with { X = area.Right - r.Right } : r;
            WindowSnapshot[] near = [W(2, Flip(new(934, 50, 939, 920)), true) with { Dpi = dpi },
                W(1, Flip(new(150, 70, 930, 895))) with { Dpi = dpi }];
            var ctx = Task(2, true) with { Displays = [new(1, area, area)] };
            var plan = Plan(near, ctx);
            var next = TaskLayoutSession.Project(near, plan);
            var edge = Flip(next[1].VisualRect);
            check(plan.Moves is [{ Window.Handle: 1 }] && edge.X is >= 5 and <= 10 &&
                edge == Flip(near[1].VisualRect) with { X = edge.X } && Plan(next, ctx).Moves.Count == 0,
                $"a near-edge landing can stop a few physical pixels inside in one move ({dpi}, mirror={mirror})");
        }
        var rest = W(1, new(0, 50, 842, 890));
        check(Plan([workRight, rest], display).Moves.Count == 0,
            "a stationary window on the edge is never moved just to make an inset");
    }

    private static void CheckHorizontalReading(Action<bool, string> check)
    {
        var area = new RectI(0, 0, 1920, 1080);
        foreach (bool mirror in new[] { false, true })
        {
            WindowSnapshot Window(int id, RectI frame, bool resizable = true)
            {
                if (mirror) frame = frame with { X = area.Right - frame.Right };
                return new(id, frame, frame, area, 1, default, resizable, id == 1, true, id - 1, 96, (uint)id);
            }

            var context = new TaskLayoutContext(Focus: new(1, 2, 3), UseWorkingPairs: true,
                PairHints: [new(1, 2, TaskRelation.JointView)],
                Attention: new Dictionary<nint, LayoutAttention> { [1] = new(1, .8, .8, 0, true), [2] = new(.9, .8, .8, .8, false) })
                { IsWorkspaceObservation = true, WorkspaceCause = WorkspaceChangeCause.Geometry };
            IntentLayoutPlan Plan(WindowSnapshot[] desktop, TaskLayoutContext task) =>
                LayoutDispatch.Create(LayoutRoute.Smart, new VisibilityAnalyzer().SelectForManualArrange(desktop, true),
                    new(), null, desktop, task);
            int Coverage(RectI a, RectI b) => a.Width + b.Width -
                Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left));

            WindowSnapshot[] crowded = [Window(1, new(60, 60, 1340, 900)), Window(2, new(585, 85, 1290, 875))];
            var plan = Plan(crowded, context);
            var arranged = TaskLayoutSession.Project(crowded, plan).Select(w => w.VisualRect).ToArray();
            check(plan.Groups.Any(g => g.Candidates.Any(c => c.Kind == "horizontal-reading-pair" && c.Rejection == null) &&
                    g.Candidates.Any(c => c.Kind == "keep" && c.Breakdown?.HorizontalSpace > 0)) &&
                Coverage(arranged[0], arranged[1]) >= area.Width - 8 &&
                arranged.Sum(r => r.Width) < crowded.Sum(w => w.VisualRect.Width) &&
                arranged.Zip(crowded).All(p => p.First.Height >= p.Second.VisualRect.Height),
                $"two jointly read windows use both sides and give up excess width first (mirrored={mirror})");

            static bool OffersWidthPair(IntentLayoutPlan result) => result.Groups.Any(g =>
                g.Portfolio?.Ballots.Any(b => b.Sources.Contains("horizontal-reading-pair")) == true);
            var bothActive = context with { PairHints = null };
            var justSwitching = bothActive with
            {
                Attention = new Dictionary<nint, LayoutAttention> { [1] = new(1, .8, .8, 0, true), [2] = new(.9, .8, 0, 0, false) }
            };
            check(OffersWidthPair(Plan(crowded, bothActive)) && !OffersWidthPair(Plan(crowded, justSwitching)) &&
                !OffersWidthPair(Plan(crowded, context with { PairHints = [new(1, 2, TaskRelation.Alternating)] })) &&
                !OffersWidthPair(Plan(crowded, context with { LocalPlacementWindow = 1 })),
                $"strong two-sided input can recover a crowded pair without recruiting a switched or restricted peer (mirrored={mirror})");

            var priorSide = mirror ? "opening-resident-left" : "opening-resident-right";
            var opening = context with { Focus = new(1, 2, 0, priorSide), FirstPlacementWindow = 1 };
            var firstPlan = Plan(crowded, opening);
            var resident = TaskLayoutSession.Project(crowded, firstPlan)[1].VisualRect;
            check(OffersWidthPair(firstPlan) && AttentionLayout.HorizontalSide(resident, area) == (mirror ? -1 : 1),
                $"an opening with independent shared reading evidence respects the resident side (mirrored={mirror})");

            WindowSnapshot[] resized = [Window(1, new(0, 72, 830, 840)), Window(2, new(585, 80, 1290, 855))];
            var release = new ManualWindowGesture(1, Window(1, new(0, 72, 700, 840)).VisualRect, resized[0].VisualRect,
                area, ManualGestureKind.Resize, [], 280, 80) { ProcessId = 1 };
            var released = Plan(resized, context with { GestureAnchor = 1, RecentGesture = release, IsWorkspaceObservation = false });
            // 拉边前两窗已深叠，不能把普通的尺寸编辑当成分栏中缝。旧版只保护了主窗宽度。
            check(released.Moves.Count == 0 && released.Layers.Count == 0 && released.PreservesManualEdit,
                $"resizing without a shared divider preserves both working frames (mirrored={mirror})");
            var fixedMain = resized[0] with { IsResizable = false };
            var requested = Plan([fixedMain, resized[1]], context with { ExplicitArrange = true });
            check(requested.Moves is [{ Window.Handle: 2 } moved] && requested.Layers.Count == 0 &&
                Coverage(fixedMain.VisualRect, moved.TargetVisualRect) > Coverage(fixedMain.VisualRect, resized[1].VisualRect),
                $"explicit arrangement can still expose more of the peer beside a fixed window (mirrored={mirror})");
            var noRoom = Window(2, new(500, 80, area.Width - 500, 855));
            var shared = Plan([fixedMain, noRoom], context with { ExplicitArrange = true });
            check(shared.Groups.Any(g => g.Portfolio?.Ballots.Any(b => b.Feasible &&
                    b.Sources.Contains("horizontal-reading-pair-fixed-peer")) == true),
                $"a requested width projection can keep one width fixed when no outer space remains (mirrored={mirror})");

            // 兼容没有连续编辑凭据的快照。旧的位置和叠放偏好本身不能授权将两扇窗改宽。
            var outward = new ManualWindowGesture(1, Window(1, new(330, 80, 1200, 890)).VisualRect,
                Window(1, new(-70, 80, 1200, 890)).VisualRect, area, ManualGestureKind.Move, [], 410, 0);
            var separate = context with { IsWorkspaceObservation = false, GestureAnchor = 1, RecentGesture = outward,
                Placement = [new(1, 2, mirror ? .58 : .42, .5, 0, -1, .95, InnerOverlap: .45, PreferWidth: false)] };
            var keptApart = Plan([Window(1, new(-70, 80, 1200, 890)), Window(2, new(810, 40, 1110, 960))], separate);
            check(keptApart.PreservesManualEdit && keptApart.Moves.Count == 0 && keptApart.Layers.Count == 0,
                $"a move that exposes the peer cannot be paid back through an old overlap target (mirrored={mirror})");

            WindowSnapshot[] fixedWidth = [Window(1, new(0, 50, 1290, 940), false), Window(2, new(470, 80, 1260, 890), false)];
            var fixedPlan = Plan(fixedWidth, context);
            var fixedFrames = TaskLayoutSession.Project(fixedWidth, fixedPlan).Select(w => w.VisualRect).ToArray();
            check(fixedFrames.Zip(fixedWidth).All(p => p.First.Width == p.Second.VisualRect.Width) &&
                Coverage(fixedFrames[0], fixedFrames[1]) == area.Width && !fixedFrames[0].Intersect(fixedFrames[1]).IsEmpty,
                $"minimum widths above 130 percent can still use both sides with overlap (mirrored={mirror})");

            WindowSnapshot[] columns = [Window(1, new(960, 100, 960, 865)),
                Window(2, new(945, 145, 965, 840)), Window(3, new(0, 75, 955, 900))];
            var alternating = Plan(columns, context with
            {
                PairHints = null,
                WorkspaceCause = WorkspaceChangeCause.Focus | WorkspaceChangeCause.Order,
            });
            check(alternating.Moves.Count == 0 && alternating.Layers.Count == 0,
                $"a readable opposite column is preserved when foreground and companion alternate on one side (mirrored={mirror})");
        }
    }

    private static void CheckBackgroundBrowser(Action<bool, string> check)
    {
        var area = new RectI(0, 0, 2000, 1080);
        var front = new RectI(830, 54, 1150, 1000);
        var rear = new RectI(390, 48, 1220, 974);
        WindowSnapshot[] desktop = [new(1, front, front, area, 1, default, true, true, true, 0),
            new(2, rear, rear, area, 1, default, true, false, true, 1)];
        var task = new TaskLayoutContext(UseWorkingPairs: true, Focus: new(1, 2, 0, "opening-resident-left"),
            Attention: new Dictionary<nint, LayoutAttention> { [1] = new(1, .02, 0, 0, true), [2] = new(.99, 1, .8, 0, false) },
            WindowHints: [new(1, Role: WindowUseRole.Browser, TextFocus: true), new(2, Role: WindowUseRole.Browser)])
            { IsWorkspaceObservation = true };
        var plan = LayoutDispatch.Create(LayoutRoute.Smart, new VisibilityAnalyzer().SelectVisibleWorkingSet(desktop, includeStackAccess: true),
            new(), null, desktop, task);
        var result = TaskLayoutSession.Project(desktop, plan);
        check(result[0].VisualRect == front && result[1].VisualRect.Width >= rear.Width && plan.Layers.Count == 0,
            "an overlapping background browser retains its reading width when narrowing it only removes covered pixels");
    }

    private static void CheckReturnAfterResize(Action<bool, string> check)
    {
        var area = new RectI(0, 0, 2000, 1120);
        var frame = new RectI(880, 60, 1000, 1020);
        var main = new WindowSnapshot(1, frame, frame, area, 1, default, true, true, true, 0, 96, 101);
        var context = new TaskLayoutContext(UseWorkingPairs: true, Focus: new(1, 2, 1, "handoff"), GestureAnchor: 1,
            Attention: new Dictionary<nint, LayoutAttention> { [1] = new(1, .8, .9, .9, true), [2] = new(.9, .4, .9, .7, false) });
        foreach (var strip in new[] { 112, 8 })
        {
            var box = new RectI(frame.Right - 1060 + strip, frame.Top + 96, 1060, 904);
            var peer = new WindowSnapshot(2, box, box, area, 1, default, true, false, true, 1, 96, 102);
            WindowSnapshot[] desktop = [main, peer];
            var plan = LayoutDispatch.Create(LayoutRoute.Smart, new VisibilityAnalyzer().SelectForManualArrange(desktop, true),
                new(), null, desktop, context);
            var projected = TaskLayoutSession.Project(desktop, plan);
            var seen = IntentLayoutPlanner.ScreenExposure(projected[1].VisualRect, [projected[0].VisualRect], area, 96);
            check(projected[0].VisualRect == frame && plan.Layers.Count == 0 &&
                (strip == 112 ? projected[1].VisualRect == box : seen.AccessWidth >= 96 || seen.UsefulWidth >= 96),
                $"a foreground resize leaves a usable return strip alone and reveals a nearly buried peer (strip {strip})");
        }
    }

    private static void CheckHandoffAndVideo(Action<bool, string> check)
    {
        foreach (var (scale, mirror) in new[] { (1, false), (1, true), (2, false) })
        {
            var area = new RectI(-1920 * scale, 30, 1920 * scale, 1040 * scale);
            WindowSnapshot Window(int id, bool right, int y, int height)
            {
                var frame = new RectI(area.Left + (right != mirror ? 960 * scale : 0), area.Top + y * scale,
                    960 * scale, height * scale);
                return new(id, frame, frame, area, 1, default, true, id == 2, true, 2 - id, (uint)(96 * scale), (uint)id);
            }
            var editor = Window(1, false, 40, 880);
            var media = Window(2, true, 60, 910);
            var task = new TaskLayoutContext(UseWorkingPairs: true, Focus: new(2, 1, 1, "handoff"),
                Attention: new Dictionary<nint, LayoutAttention> { [1] = new(.9, .9, .9, .8, false), [2] = new(1, 1, 1, .8, true) },
                WindowHints: [new(1, Role: WindowUseRole.Editor)])
                { IsWorkspaceObservation = true };
            IntentLayoutPlan Plan(WindowSnapshot[] desktop, TaskLayoutContext ctx) =>
                LayoutDispatch.Create(LayoutRoute.Smart, new VisibilityAnalyzer().SelectVisibleWorkingSet(desktop, includeStackAccess: true),
                    new(), null, desktop, ctx);
            WindowLayoutObjective Objective(IntentLayoutPlan plan, nint id)
            {
                var group = plan.Groups.Single(g => g.Handles.Contains(id));
                return group.Task!.Objectives![Array.IndexOf(group.Handles, id)];
            }
            WindowSnapshot[] opened = [media, editor];
            var opening = Plan(opened, task);
            var reading = TaskLayoutSession.Project(opened, opening);
            var browser = reading.Single(w => w.Handle == media.Handle);
            var frame = browser.VisualRect;
            var viewport = new RectI(frame.X + 30 * scale, frame.Y + 120 * scale, frame.Width - 60 * scale, 620 * scale);
            var hint = new VideoBlackBarHint(media.Handle, VideoBlackBarOrientation.Horizontal, 16d / 9, viewport, .95);
            var video = Plan(reading, task with { VideoHint = hint });
            var after = TaskLayoutSession.Project(reading, video);
            var fitted = after.Single(w => w.Handle == media.Handle);
            var fit = VideoViewportFit.From(frame, hint)!;
            check(Objective(opening, 1).WorkingSurface is { } source &&
                Objective(video, 1).WorkingSurface == source &&
                Objective(video, 2).WorkingSurface is { } pictureSurface &&
                pictureSurface.Width == fit.Geometry.Content(frame).Width &&
                pictureSurface.Height == fit.Geometry.Content(frame).Height,
                $"handoff keeps its return frame objective when a media viewport is measured (scale {scale}, mirrored {mirror})");
            check(after.Single(w => w.Handle == editor.Handle).VisualRect == editor.VisualRect && video.Layers.Count == 0 &&
                fitted.VisualRect.Height < frame.Height && fit.Fits(fitted.VisualRect) &&
                fit.Geometry.Content(fitted.VisualRect).Area >= fit.Geometry.Content(frame).Area - viewport.Width,
                $"removing bars preserves both the usable picture and the editor frame (scale {scale}, mirrored {mirror})");

            var local = Plan(reading, task with { LocalPlacementWindow = editor.Handle, VideoHint = hint });
            check(local.Moves.All(m => m.Window.Handle == editor.Handle) && local.Layers.Count == 0,
                "a measured viewport cannot expand permission beyond the locally authorized window");

            var returned = new[] { after.Single(w => w.Handle == editor.Handle) with { IsForeground = true, ZOrder = 0 },
                fitted with { IsForeground = false, ZOrder = 1 } };
            var editing = Plan(returned, task with { Focus = new(1, 2, 2), WindowHints = [new(1, Role: WindowUseRole.Editor, TextFocus: true)],
                VideoFits = new Dictionary<nint, VideoViewportFit> { [media.Handle] = fit } });
            check(editing.Moves.Count == 0 && editing.Layers.Count == 0,
                $"switching back and typing keeps the editor frame and the fitted browser (scale {scale}, mirrored {mirror})");

            foreach (var invalid in new[] { hint with { WindowHandle = 50 }, hint with { Confidence = .4 },
                hint with { ViewportVisualRect = viewport with { Width = frame.Width + 1 } } })
            {
                var ignored = Plan(opened, task with { VideoHint = invalid });
                check(Objective(ignored, 1) == Objective(opening, 1) && Objective(ignored, 2) == Objective(opening, 2) &&
                    ignored.Moves.SequenceEqual(opening.Moves) && ignored.Layers.Count == opening.Layers.Count,
                    "an absent, weak, or out-of-frame measurement has no influence on the layout");
            }
        }
    }
}
