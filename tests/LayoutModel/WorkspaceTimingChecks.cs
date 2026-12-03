using System.Text.Json;
using NeatWin.Core;

internal static class WorkspaceTimingChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var events = new List<WorkspaceTimingSample>();
        var timing = new WorkspaceTiming { RecordSample = events.Add };
        var schedule = new List<LayoutScheduleEvent>();
        var scheduler = new AutomaticLayoutScheduler { Timing = timing, Personalize = () => true, RecordSchedule = schedule.Add };
        var area = new RectI(0, 0, 1920, 1040);
        var first = new WindowSnapshot(11, new(10, 30, 800, 720), new(6, 26, 808, 728), area,
            1, new(4, 4, 4, 4), true, true, true, 0, ProcessId: 111);
        var second = first with { Handle = 12, ProcessId = 112, IsForeground = false, ZOrder = 1 };
        scheduler.Reset(AutomaticLayoutMode.AutoFullAssist, [first], 500);
        check(scheduler.Observe([first, second], 600, false) == null && scheduler.NextObservation == 616,
            "single structural change uses a short predicted deadline");
        var dispatched = scheduler.Observe([first, second], 616, false);
        check(dispatched?.Schedule is { } id && schedule.First().Id == id.Id && schedule.Last().Id == id.Id,
            "queue and dispatch are connected by a layout id");
        scheduler.ApplicationRequested([first, second], new([], [], []), 620);
        scheduler.Observe([first], 630, false);
        var next = scheduler.NextObservation;
        check(next.HasValue && next.Value < 700 && scheduler.Observe([first], next.Value, false) != null,
            "new workspace operation after a prior attempt avoids the previous fixed one-second delay");

        var retry = dispatched!.Schedule!.Value with { Due = 760 };
        scheduler.RequestCurrent(700, WorkspaceChangeCause.Requested, retry);
        check(scheduler.Observe([first], 701, false) == null && scheduler.NextObservation == 760,
            "pointer conflicts reuse a precise prediction expiry without starting a second quiet period");
        scheduler.InputResumed(708);
        check(scheduler.Observe([first], 708, false)?.Schedule is { Attempt: 2 } nextAttempt && nextAttempt.Id == retry.Id,
            "pointer input can wake a bounded retry with the original layout id");
        scheduler.RequestCurrent(720, WorkspaceChangeCause.Requested);
        scheduler.Observe([], 721, false, desktopFocused: true);
        check(schedule.Last().Stage == "desktop-focus" && !scheduler.HasPending,
            "desktop focus records terminal cancellation without submitting");

        var baseline = timing.Predict(WorkspaceTimingIntent.FocusTransfer, 0, false);
        for (long tick = 1_000; tick < 26_000; tick += 1_000)
        {
            timing.Observe(WorkspaceTimingIntent.FocusTransfer, tick, first.Handle, true);
            timing.Interact(first.Handle, tick + 90);
        }
        var learned = timing.Predict(WorkspaceTimingIntent.FocusTransfer, 0, true);
        check(learned.WaitMs > baseline.WaitMs && learned.WaitMs < AutomaticLayoutScheduler.SettleMilliseconds &&
              learned.SharedWaitMs == baseline.WaitMs, "repeated continuation adjusts personal timing without changing shared prior");
        check(timing.Predict(WorkspaceTimingIntent.Structural, 0, true).WaitMs == 16,
            "observed continuation in one intent does not slow unrelated structural placement");
        var restored = new WorkspaceTiming();
        restored.Restore(timing.Snapshot());
        check(restored.Predict(WorkspaceTimingIntent.FocusTransfer, 0, true) == learned, "restored personal timing makes the same prediction");
        timing.Observe(WorkspaceTimingIntent.Navigation, 30_000, first.Handle, true);
        timing.Cancel(30_001);
        check(events.Last().Outcome == "censored" && timing.Predict(WorkspaceTimingIntent.Navigation, 0, true).PersonalWeight == 0,
            "input protection censors a sample instead of teaching a quiet finish");

        var shared = new WorkspaceTiming();
        int focusWait = shared.Predict(WorkspaceTimingIntent.FocusTransfer, 0, false).WaitMs;
        int navigationWait = shared.Predict(WorkspaceTimingIntent.Navigation, 1, false).WaitMs;
        check(navigationWait > focusWait && navigationWait < WorkspaceTiming.HorizonMs / 2,
            "an identified first navigation hop leaves more time for a next action than a plain focus transfer");

        WorkspaceTimingDecision Train(WorkspaceTimingIntent intent, int? gap, int repeats)
        {
            var model = new WorkspaceTiming();
            for (int i = 0; i < repeats; i++)
            {
                long tick = 1_000L * (i + 1);
                model.Observe(intent, tick, first.Handle, true, 1);
                if (gap is int elapsed) model.Interact(first.Handle, tick + elapsed);
                else model.Advance(tick + WorkspaceTiming.HorizonMs);
            }
            return model.Predict(intent, 1, true);
        }

        foreach (var intent in Enum.GetValues<WorkspaceTimingIntent>())
        {
            var waits = new[] { 73, 273, 319, 323, 463, 629, 791 }
                .Select(gap => (Gap: gap, Decision: Train(intent, gap, 25))).ToArray();
            check(waits.All(sample => sample.Decision.WaitMs >= sample.Gap && sample.Decision.RemainingRisk <= sample.Decision.RiskTolerance) &&
                waits.Select(sample => sample.Decision.WaitMs).SequenceEqual(waits.Select(sample => sample.Decision.WaitMs).Order()) &&
                waits[^1].Decision.WaitMs == WorkspaceTiming.HorizonMs,
                "well-established continuation can occupy the entire horizon without collapsing at the old bin edges");
            check(Train(intent, null, 25).WaitMs < waits[0].Decision.WaitMs &&
                Train(intent, 629, 1).WaitMs < waits[^2].Decision.WaitMs,
                "quiet observations keep wait short and a single late follow-up cannot set the deadline on its own");
        }
        var legacy = new WorkspaceTiming();
        legacy.Restore(new WorkspaceTimingProfile([[], [0, 0, 0, 0, 0, 0, 20, 0, 0], []]));
        var migrated = legacy.Predict(WorkspaceTimingIntent.FocusTransfer, 0, true);
        check(migrated.WaitMs >= 500 && migrated.PersonalWeight > .5,
            "previously saved coarse samples remain usable at their original upper bound");
        restored.Restore(legacy.Snapshot());
        check(restored.Predict(WorkspaceTimingIntent.FocusTransfer, 0, true) == migrated,
            "the finer histogram round-trips its learned deadline");

        first = first with { Owner = 55, LocalRoot = 56, IndependentFrame = true };
        var context = new TaskLayoutContext(Profile: new(ComfortableWidthDip: 1000), Focus: new(first.Handle, second.Handle, 2),
            PreferReversibleVerticalFill: false)
        {
            AppKeys = new Dictionary<nint, string?> { [first.Handle] = "editor", [second.Handle] = null },
            OriginSide = -1,
            ShadowAxes = [new(first.Handle, PlacementAxis.X, 40, 20, 10, ShadowChange.Generate)],
        };
        var visible = new VisibleWindow(first, 100, 80, .5);
        var options = new TidyOptions(SmartStrength: SmartTidyStrength.Gentle);
        var captured = RecordedLayoutInput.Capture(LayoutRoute.Smart, options, IntentReferenceDocument.Empty, [first, second],
            [visible], context) with { WindowIds = [71, 72] };
        var roundtrip = JsonSerializer.Deserialize<RecordedLayoutInput>(JsonSerializer.Serialize(captured))!;
        check(roundtrip.Options == options && roundtrip.WindowIds!.SequenceEqual([71, 72]) && roundtrip.Visible().Single() == visible &&
              roundtrip.Desktop.First() == first && roundtrip.Context?.AppKeys?.GetValueOrDefault(first.Handle) == "editor" &&
              roundtrip.Context.OriginSide == -1 &&
              roundtrip.Context.ShadowAxes?.Single().Window == first.Handle,
            "serialized input round-trips runtime window fields, native keys, settings and working-set metrics");
    }

}
