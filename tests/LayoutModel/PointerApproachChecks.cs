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
        check(observed.BeforePress(1074, out _) == null &&
            observed.BeforePress(1076, out issued) is { Tick: 1070 } && issued == 1058,
            "a timely same-target update preserves first publication; a late-delivered earlier press abstains");
        observed.Update(new(380, 250), 1090, desktop, 1095);
        check(observed.BeforePress(1100, out issued) is { Tick: 1070 } && issued == 1058 &&
            observed.Current(1140) == null && observed.BeforePress(1140, out _) == null,
            "duplicate coordinates cannot refresh published motion or extend a pre-entry prediction");
        observed.Update(new(395, 250), 1145, desktop, 1148);
        check(observed.BeforePress(1150, out issued) is { Window: 2, Tick: 1145 } && issued == 1148,
            "predicting the same target after an expired interval starts a new publication streak");
        observed.Clear();
        check(observed.Current(1151) == null && observed.BeforePress(1151, out _) == null,
            "clearing the observer invalidates both live layout protection and click accounting");
    }
}
