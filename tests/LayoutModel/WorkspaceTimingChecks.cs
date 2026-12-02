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
