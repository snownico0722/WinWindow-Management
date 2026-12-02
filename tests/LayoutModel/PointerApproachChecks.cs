using NeatWin.Core;

internal static class PointerApproachChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var area = new RectI(0, 0, 1280, 720);
        WindowSnapshot Window(int id, int x, int width) => new(id, new(x, 0, width, 600),
            new(x, 0, width, 600), area, 1, default, true, id == 1, true, id, 96, (uint)id);
        var front = Window(1, 0, 400);
        var target = Window(2, 200, 600);
        var other = Window(3, 500, 550);
        WindowSnapshot[] desktop = [front, target, other];

        PointerApproach Track(params PointI[] points)
        {
            var path = new PointerApproach();
            for (int i = 0; i < points.Length; i++) path.Sample(points[i], 1000 + i * 25);
            return path;
        }

        var motion = Track(new(320, 250), new(345, 250), new(370, 250));
        var prediction = motion.Predict(desktop, 1050);
        check(prediction is { Window: 2, ProcessId: 2, Point.X: >= 400 },
            "a directed approach predicts the exposed part of the neighboring window before crossing its edge");
        if (prediction is { } aim)
        {
            IntentLayoutPlan Move(WindowSnapshot w, int newX) => new([new(w, w.VisualRect with { X = newX })], [], []);
            check(aim.Conflicts(desktop, Move(target, 180)),
                "moving the aimed-at window can steal a control even if the predicted point still hits that window");
            check(aim.Conflicts(desktop, Move(front, 160)) && !aim.Conflicts(desktop, Move(other, 620)),
                "a different window covering the endpoint conflicts, while an unrelated background move can proceed");
            var reused = target with { ProcessId = 99 };
            check(!aim.Conflicts([front, reused, other], Move(reused, 180)),
                "reusing the target handle for another process invalidates the old aim");
            var under = other with { VisualRect = target.VisualRect, OuterRect = target.OuterRect };
            WindowSnapshot[] stack = [front, target, under];
            check(aim.Conflicts(stack, new([], [new([under, target])], [])) &&
                !aim.Conflicts(stack, new([], [new([target, under])], [])),
                "a layer-only change is guarded exactly when it changes the first hit at the destination");
            var raiseThenMoveAway = Move(under, 700) with { Layers = [new([under, target])] };
            check(PointerAim.Hit(TaskLayoutSession.Project(stack, raiseThenMoveAway), aim.Point)?.Handle == target.Handle &&
                aim.Conflicts(stack, raiseThenMoveAway),
                "raising an occluder before moving it away protects the aimed point even when its final hit is unchanged");
        }

        var cover = Window(4, 400, 450) with { ZOrder = 0, IsManageable = false, IsTopmost = true };
        check(Track(new(320, 250), new(345, 250), new(370, 250)).Predict([cover, .. desktop], 1050) == null,
            "a frontmost utility covering the approach cannot be used to predict the window behind it");
        check(Track(new(365, 250), new(365, 250), new(365, 250)).Predict(desktop, 1050) == null &&
            Track(new(345, 225), new(345, 250), new(370, 250)).Predict(desktop, 1050) == null,
            "stationary input and an abrupt turn provide no target prediction");
        check(motion.Predict(desktop, 1150) == null, "the forecast expires if the pointer stops short of the target");

        var curved = new PointerApproach();
        curved.Sample(new(320, 120), 1000);
        curved.Sample(new(340, 170), 1018);
        curved.Sample(new(365, 197), 1042);
        curved.Sample(new(380, 202), 1064);
        check(curved.Predict(desktop, 1064) is { Window: 2, Point: { X: >= 400, Y: >= 202 and < 220 } },
            "a braking curve follows its terminal heading to the exposed destination");
        curved.Profile = new(BrakeRatio: .4);
        check(curved.Predict(desktop, 1064) == null, "the fitted braking ratio controls curved-approach prediction");
        curved.Profile = null;
        check(curved.Predict([cover, .. desktop], 1064) == null,
            "a braking curve cannot forecast through a window above its destination");
        curved.Sample(new(407, 211), 1128);
        check(curved.Predict(desktop, 1128) is { Window: 2, Point.X: 407 },
            "after crossing an exposed edge a curved approach protects the actual pointer point");
        check(curved.PathBefore(1064) is [{ Tick: 1000 }, { Tick: 1018 }, { Tick: 1042 }],
            "motion evidence excludes samples at or after the physical press");
        curved.Sample(new(419, 219), 1200);
        check(curved.Predict(desktop, 1200) == null && curved.PathBefore(1201) == null,
            "a missing run of samples cannot provide acceleration or a continuous recorded path");

        var direct = new PointerApproach();
        direct.Sample(new(230, 255), 1000);
        direct.Sample(new(310, 255), 1019);
        direct.Sample(new(378, 255), 1034);
        check(direct.Predict(desktop, 1034) is { Window: 2 }, "a fast direct approach can still protect a reachable destination");

        var acceleration = new PointerApproach();
        acceleration.Sample(new(350, 275), 1000);
        acceleration.Sample(new(370, 275), 1025);
        acceleration.Sample(new(420, 275), 1040);
        check(acceleration.Predict([front, Window(4, 400, 88)], 1040) == null &&
            acceleration.Predict(desktop, 1040) is { Window: 2 },
            "acceleration loses a narrow fly-through while keeping a directly reachable stretch of a larger window");

        var click = new PointI(420, 250);
        var geometry = RecordedPointerGeometry.AtPoint(desktop, 1000, 2, target.ProcessId, click, 1040);
        check(geometry is { ObservedTick: 1000, Occluders: [var hidden] } && hidden == new RectI(200, 0, 200, 600) &&
            RecordedPointerGeometry.AtPoint(desktop, 1041, 2, target.ProcessId, click, 1040) == null &&
            RecordedPointerGeometry.AtPoint(desktop, 80, 2, target.ProcessId, click, 1040) != null &&
            RecordedPointerGeometry.AtPoint(desktop, 1000, 2, target.ProcessId, new(390, 250), 1040) == null,
            "clicked geometry preserves foreground occlusion for an unchanged pre-click scene with a matching hit");

        motion = Track(new(320, 250), new(345, 250), new(370, 250));
        motion.Sample(new(405, 250), 1085);
        check(motion.Predict(desktop, 1185) is { Window: 2, Point.X: 405 },
            "the aim survives briefly on arrival at the exposed target while the click is pending");
        motion.Sample(new(405, 250), 1200);
        check(motion.Predict(desktop, 1250) == null, "waiting at the destination does not renew a stale approach");
        motion = Track(new(320, 250), new(345, 250), new(370, 250));
        motion.Clear();
        check(motion.Predict(desktop, 1050) == null, "resetting the input observer discards an in-flight approach");

        var observed = new PointerApproach();
        observed.Update(new(320, 250), 1000, desktop, 1002);
        observed.Update(new(345, 250), 1025, desktop, 1027);
        observed.Update(new(370, 250), 1050, desktop, 1058);
        check(observed.Current(1057) == null && observed.Current(1058) is { Window: 2, Tick: 1050 } &&
            observed.BeforePress(1058, out _) == null &&
            observed.BeforePress(1059, out var issued) is { Window: 2 } && issued == 1058,
            "the live guard starts on publication and only a strictly later press credits that publication");
        observed.Update(new(380, 250), 1070, desktop, 1075);
        check(observed.BeforePress(1074, out issued) is { Tick: 1050 } && issued == 1058 &&
            observed.BeforePress(1076, out issued) is { Tick: 1070 } && issued == 1058,
            "a delayed press uses the last publication before it while a timely update preserves first publication");
        observed.Update(new(380, 250), 1090, desktop, 1095);
        check(observed.BeforePress(1100, out issued) is { Tick: 1070 } && issued == 1058 &&
            observed.Current(1140) == null && observed.BeforePress(1140, out _) == null,
            "duplicate coordinates cannot refresh published motion or extend a pre-entry prediction");
        observed.Update(new(381, 250), 1145, desktop, 1148);
        observed.Update(new(390, 250), 1162, desktop, 1164);
        observed.Update(new(401, 250), 1179, desktop, 1182);
        check(observed.BeforePress(1182, out _) == null &&
            observed.BeforePress(1183, out issued) is { Window: 2, Tick: 1179 } && issued == 1182,
            "a new approach after an expired interval starts a fresh publication streak after enough samples");
        observed.Update(new(411, 250), 1195, [front, cover, .. desktop.Skip(1)], 1198);
        check(observed.BeforePress(1197, out _) is { Window: 2 } && observed.BeforePress(1199, out _) == null,
            "a later revocation cannot erase an earlier valid forecast or revive it after revocation");
        observed.Clear();
        check(observed.Current(1200) == null && observed.BeforePress(1197, out _) == null,
            "clearing the observer invalidates both live layout protection and click accounting");
    }
}
