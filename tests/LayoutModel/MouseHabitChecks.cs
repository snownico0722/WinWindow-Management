using System.Text.Json;
using NeatWin.Core;

internal static class MouseHabitChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var hold = new MouseMotionFeatures(.2, .35, 68, .77, .5, 1, 0, 1).Evaluate(null);
        var flight = new MouseMotionFeatures(2.8, 1.3, 160, .97, 0, 0, 0, 1).Evaluate(null);
        var ready = new MouseMotionFeatures(.4, .8, 60, .88, .2, 0, 1, 0).Evaluate(null);
        check(hold.Hold > hold.InFlight && flight.InFlight > flight.Intervene && ready.Intervene > ready.Hold,
            "kinematics distinguish a nearby approach, an ongoing movement, and a settled pointer");
        var timing = new WorkspaceTiming();
        foreach (var intent in Enum.GetValues<WorkspaceTimingIntent>())
        {
            var baseline = timing.Predict(intent, 2, false);
            check(timing.Predict(intent, 2, false, ready).WaitMs == baseline.WaitMs &&
                timing.Predict(intent, 2, false, flight).WaitMs == baseline.WaitMs,
                "pointer phase alone neither bypasses nor extends the pending task deadline");
        }
        var unsettled = new MouseMotionFeatures(.25, .55, 14, .8, .5, .2, .1, .9);
        check(unsettled.Evaluate(null) == unsettled.Evaluate(new(MicroStepDip: 3, BrakeRatio: .45)),
            "a personal braking rule alone cannot change the shared phase model used for scheduling");

        var work = new RectI(0, 0, 1600, 900);
        var frame = new RectI(260, 95, 660, 595);
        var profile = new MouseHabitProfile(100, 420, 10, .7, [.03, .84, .03, .10]);
        check(new CompiledLayoutRules(Version: 8, Mouse: profile).IsValid() &&
            !new CompiledLayoutRules(Version: 7, Mouse: profile).IsValid() &&
            !new CompiledLayoutRules(Version: 8, Mouse: profile with { PhaseWeights = [[1], [2], [3]] }).IsValid(),
            "Version 8 validates bounded personal parameters and rejects older or malformed profiles");
        (double Exposure, double? Reach) Measure(RectI target, RectI[] blockers, PointI point) =>
            IntentLayoutPlanner.ScreenExposure(target, blockers, work, 96, mouse: profile, pointer: point).MouseLanding!.Value;
        var weighted = Measure(frame, [new(frame.Left, frame.Top, 82, frame.Height)], new(0, 380));
        var mirror = Measure(frame, [new(frame.Right - 82, frame.Top, 82, frame.Height)], new(0, 380));
        check(mirror.Exposure > weighted.Exposure && mirror.Reach < weighted.Reach,
            "preferred exposed landing zones improve access and require less pointer travel");
        var moved = Measure(frame with { X = 820 }, [], new(0, 380));
        var near = Measure(frame, [], new(245, 380));
        check(near.Reach is >= 0 && moved.Reach > near.Reach,
            "learned radii softly price actual reach to exposed zones");

        var left = new RectI(150, 110, 740, 620);
        var right = new RectI(740, 140, 680, 600);
        WindowSnapshot[] pair =
        [
            new(1, left, left, work, 1, default, true, true, true, 0, 96, 41),
            new(2, right, right, work, 1, default, true, false, true, 1, 96, 42),
        ];
        var view = new VisibilityAnalyzer().SelectForManualArrange(pair, true);
        TaskLayoutContext alternating = new(Focus: new(1, 2, 3, "recent-switch-pair"), UseWorkingPairs: true,
            PairHints: [new(1, 2, TaskRelation.Alternating)])
        { IsWorkspaceObservation = true, MousePoint = new(235, 345) };
        IntentLayoutPlan Run(TaskLayoutContext context) => LayoutDispatch.Create(LayoutRoute.Smart, view, new(), null, pair, context);
        var shortRadius = new MouseHabitProfile(100, 420);
        var longRadius = new MouseHabitProfile(900, 1250);
        var shortGroup = Run(alternating with { MouseProfile = shortRadius }).Groups.Single();
        double KeepSwitching(LayoutGroupTrace group) => group.Candidates.Single(c => c.Kind == "keep").Breakdown!.Switching;
        check(shortGroup.Task?.Relations.Single() is { Joint: 0, Integrated: 0, Parked: > 0 } &&
            KeepSwitching(shortGroup) > KeepSwitching(Run(alternating with { MouseProfile = longRadius }).Groups.Single()) &&
            KeepSwitching(Run(alternating).Groups.Single()) ==
            KeepSwitching(Run(alternating with { MouseProfile = shortRadius, MousePoint = null }).Groups.Single()),
            "an actual alternating pair pays for learned return distance while a missing source point retains the old cost");

        var stroke = new MouseStroke();
        for (int i = 0; i <= 32; i++) stroke.Observe(new(22 + 7 * i, 240), 1000 + 16 * i);
        var evidence = stroke.Before(1520);
        check(evidence?.Samples is { Length: 33 } path && path[0].Tick == 1000 && evidence?.Travel == 224,
            "stroke recording retains the start and travel after the rolling inference window expires");
        stroke.Observe(new(268, 240), 1610);
        check(stroke.Features(1610, 96, 0) == null && stroke.Before(1620)?.Samples[0].Tick == 1000,
            "a sampling gap censors real-time velocity without deleting the start of the observed stroke");
        var queuedClick = new MouseStroke();
        for (int i = 0; i < 3; i++) queuedClick.Observe(new(200 + 18 * i, 290 + 7 * i), 2000 + 16 * i);
        var before = queuedClick.Features(2048, 96, .74, beforePress: true);
        queuedClick.Observe(new(370, 410), 2048);
        queuedClick.Observe(new(427, 415), 2064);
        check(before is { NearTarget: .74 } && queuedClick.Features(2048, 96, .74, beforePress: true) == before &&
            queuedClick.Before(2048)?.Samples.Length == 3 && queuedClick.Features(2048, 96, .74) != before,
            "late click features use the same physical pre-press samples as the recorded path");

        var current = new WindowSnapshot(1, frame, frame, work, 1, default, true, true, true, 0, 96, 41);
        var ctx = new TaskLayoutContext { IsWorkspaceObservation = true, MousePhase = hold, MouseProfile = profile,
            MouseFeatures = new(.12, .4, 24, .81, .9, 0, 0, 1), MousePoint = new(335, 225) };
        check(ctx.InterventionWeight(false) < new TaskLayoutContext { IsWorkspaceObservation = true }.InterventionWeight(false) &&
            ctx.MouseDamping > 1 && (ctx with { IsWorkspaceObservation = false }).MouseDamping == 1 &&
            ctx.InterventionWeight(true) == .85, "mouse damping and intervention weight affect background scheduling while releases keep their authority");
        var input = RecordedLayoutInput.Capture(LayoutRoute.Smart, new(), null, [current],
            [new(current, frame.Area, frame.Area, 1)], ctx);
        var copy = JsonSerializer.Deserialize<RecordedLayoutInput>(JsonSerializer.Serialize(input))!.Context!;
        var portable = JsonSerializer.Deserialize<RecordedTaskSignals>(JsonSerializer.Serialize(
            RecordedTaskSignals.From(ctx, new Dictionary<nint, int> { [1] = 1 })))!.ApplyToReplay(new());
        check(copy.MouseFeatures == ctx.MouseFeatures && copy.MousePhase == hold && copy.MousePoint == ctx.MousePoint &&
            copy.MouseProfile?.LandingWeights?.SequenceEqual(profile.LandingWeights!) == true &&
            portable.MousePhase == hold && portable.MouseProfile?.BrakeRatio == .7,
            "exact and compatibility replay both keep the decision-time mouse evidence and compiled profile");

        var scheduler = new AutomaticLayoutScheduler { Timing = new() };
        scheduler.Reset(AutomaticLayoutMode.AutoFullAssist, [current], 1000);
        check(scheduler.Observe([current], 1040, false, mouse: ready) == null,
            "settled motion has no standalone authority to schedule a layout");
        scheduler.RequestCurrent(1050);
        int wait = scheduler.Timing.Predict(WorkspaceTimingIntent.Structural, 0, false).WaitMs;
        check(scheduler.Observe([current], 1050 + wait - 1, false, mouse: hold) == null &&
            scheduler.Observe([current], 1050 + wait, false, mouse: hold) is { Trigger: LayoutTrigger.WorkspaceChange },
            "unrelated movement cannot postpone a queued structural layout");
        var standard = new AutomaticLayoutScheduler { Timing = new() };
        standard.Reset(AutomaticLayoutMode.Standard, [current], 2000);
        check(standard.Observe([current], 2016, false, newTaskOpeningReady: true, mouse: flight) is
            { Trigger: LayoutTrigger.NewTaskOpening }, "a confirmed opening stays ready despite unrelated pointer motion");
    }
}
