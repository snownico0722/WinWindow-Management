using NeatWin.Core;

internal static class BehaviorUpgradeChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var a = new BehaviorWindow(17, "one.exe", 100, true, "compose");
        var b = new BehaviorWindow(19, "two.exe", 200, true, "reference");
        var c = new BehaviorWindow(29, "three.exe", 300, true);
        var back = a with { Foreground = false };
        var observed = new WindowBehaviorDiscovery();
        IReadOnlyList<DiscoveredBehavior> Tick(long tick, BehaviorWindow[] windows, BehaviorDeparture? action = null, bool auto = false) =>
            observed.Observe(tick, tick + 1000, windows, action.HasValue ? new Dictionary<int, BehaviorDeparture> { [a.Id] = action.Value } : new Dictionary<int, BehaviorDeparture>(),
                auto ? new HashSet<int> { a.Id } : new HashSet<int>());
        void Start(BehaviorWindow target)
        {
            observed.Reset();
            Tick(0, [a]);
            Tick(1200, [back, target]);
        }

        Tick(0, [a]);
        Tick(1200, [b], BehaviorDeparture.Closed);
        check(Tick(12000, [b]).Count == 0 && observed.History.Count == 0,
            "source gone on first sight of a target does not establish a directed handoff");
        var ab = new WindowBehaviorRule("learned-ab", "forward", a.App, [b.App]);
        var ba = new WindowBehaviorRule("learned-ba", "return", b.App, [a.App]);
        Start(b);
        Tick(2100, [back, back with { Id = 31 }, b]);
        Tick(2600, [back, b]);
        Tick(3200, [b], BehaviorDeparture.Minimized);
        check(Tick(13300, [b]).Count == 0 && observed.Evidence(ab) is { Unknown: 1, Recent: "" },
            "a second source during the handoff invalidates the entire dismissal sample");
        observed.History.Clear();
        Start(b);
        Tick(3200, [b], BehaviorDeparture.Minimized, auto: true);
        check(Tick(13300, [b]).Count == 0 && observed.Evidence(ab) is { Unknown: 1, Recent: "" },
            "automatic cleanup cannot teach itself or consume a valid opportunity");
        Start(b);
        Tick(3200, [b], BehaviorDeparture.Minimized);
        Tick(4000, [a, b with { Foreground = false }]);
        // A 返回时 B 还在，建立了一次反向交接。下一帧丢失 B 但没有离开原因，只影响反向的未知计数。
        check(Tick(14200, [a]).Count == 0 && observed.Evidence(ab) is { Unknown: 1, Recent: "r" } &&
            observed.Evidence(ba) is { Unknown: 1, Recent: "" },
            "a manual restore counts as a return while the reverse handoff has its own unknown outcome");

        for (int i = 0; i < 97; i++)
        {
            Start(b);
            Tick(31200, [back, b]);
        }
        var fit = new WindowBehaviorFit();
        WindowBehaviorRule Sample()
        {
            Start(b);
            Tick(4400, [b], BehaviorDeparture.Minimized);
            var sample = Tick(14400, [b]).Single();
            fit = observed.Evidence(sample.Rule)!.FitLocal(fit, sample.Rule.Action, sample.DelayMilliseconds);
            return sample.Rule;
        }
        Sample();
        Sample();
        var minimize = Sample();
        check(fit.Observations == 3 && !fit.Visible && observed.Evidence(minimize) is { Recent.Length: 24 } weak &&
            !weak.Supports(minimize.Action), "three matches among a hundred opportunities do not promote a rare rule");
        for (int i = 0; i < 17; i++) Sample();
        check(fit.Visible && observed.Evidence(minimize)!.Supports(minimize.Action) &&
            fit.DelayFor(minimize) == 2650 && fit.DelayFor(minimize with { Action = WindowBehaviorAction.Close }) == 3200 &&
            fit.DelayFor(minimize with { Id = "imported" }) == 3200 && fit.ObserveReopen().DelayFor(minimize) > 3200,
            "only stable, uncorrected local minimization advances by a single sample interval");
        Start(b);
        check(observed.Hints(b.Id).Single().Hint is { ExitSoon: > .75, SharedUse: 0, ReturnSoon: 0 },
            "repeated direct departures supply bounded layout evidence");
        observed.Correct(minimize);
        check(!observed.Evidence(minimize)!.Supports(minimize.Action) && !observed.Hints(b.Id).Any(),
            "a contrary return immediately stops the previous exit advice");
        check(!new BehaviorHistory("mmmmc").Supports(WindowBehaviorAction.Minimize) &&
            !new BehaviorHistory("mmmmc").Supports(WindowBehaviorAction.Close),
            "conflicting exit kinds cannot race a low-support alternative into execution");

        int? TryLocal(BehaviorWindow target, bool ambiguous = false)
        {
            var sequence = new WindowBehaviorSequence(minimize);
            var noDepartures = new Dictionary<int, BehaviorDeparture>();
            sequence.Observe(0, 1000, [a], noDepartures, fit, true, true);
            BehaviorWindow[] shown = ambiguous ? [back, back with { Id = 28 }, target] : [back, target];
            sequence.Observe(1200, 2200, shown, noDepartures, fit, true, true);
            return sequence.Observe(5000, 6000, [back, target], noDepartures, fit, true, true).Dismiss;
        }
        check(TryLocal(b) == a.Id && TryLocal(b with { ProcessStartedUtc = 1500 }) == null &&
            TryLocal(b, ambiguous: true) == null && TryLocal(b with { Independent = false }) == null,
            "local actions require the learned launch condition and an unambiguous independent handoff");

        observed.History.Clear();
        var same = b with { App = a.App };
        for (int i = 0; i < 2; i++)
        {
            Start(same);
            Tick(3300, [a, same with { Foreground = false }]);
        }
        observed.Reset();
        BehaviorWindow[] prior = [a, same with { Foreground = false }];
        Tick(0, prior);
        check(observed.Preview(same, 900, prior) == null &&
            observed.Preview(same, 1200, prior) is { Source: 17, Hint.ReturnSoon: > 0 } &&
            !observed.Hints(same.Id).Any() && !observed.Changed,
            "between samples, a known pair can inform geometry without committing a handoff");
        Tick(1200, [back, same]);
        check(observed.Hints(same.Id).Single().Hint is { ExitSoon: 0, ReturnSoon: > 0, SharedUse: > 0 },
            "repeated same-program round trips give return and companion hints");
        Start(same with { Class = "other" });
        check(!observed.Hints(same.Id).Any(), "a different window class cannot inherit the same-program handoff");
        Start(same);
        Tick(3300, [same], BehaviorDeparture.Closed);
        check(Tick(13300, [same]).Count == 0, "same-program frames never generate an executable close rule");
        Start(same with { Independent = false });
        check(!observed.Hints(same.Id).Any(), "a dependent surface is not an independent window");

        observed.History.Clear();
        for (int i = 0; i < 2; i++)
        {
            Start(b);
            Tick(1700, [back, b with { Foreground = false }, c]);
            Tick(3500, [b with { Foreground = false }, c], BehaviorDeparture.Minimized);
            check(Tick(13500, [c]).Count == 0, "a three-window sequence does not grant a shortcut dismissal");
        }
        Start(b);
        Tick(1700, [back, b with { Foreground = false }, c]);
        check(observed.Hints(c.Id).Single() is { Source: 17, Hint.ExitSoon: > 0 }, "a repeated three-window path forecasts its source");
        Start(c);
        check(!observed.Hints(c.Id).Any(), "direct arrival does not inherit evidence from another path");

        var shadow = new WindowBehaviorDiscovery();
        var first = new WindowBehaviorFrame("s", 0, DateTimeOffset.UnixEpoch, [
            new(a.Id, a.App, 1, "foreground", "observed", null)]);
        var next = first with { Tick = 1200, Time = first.Time.AddMilliseconds(1200),
            Events = [new(b.Id, b.App, 1, "foreground", "observed", null)] };
        var gone = next with { Tick = 3000, Time = first.Time.AddMilliseconds(3000),
            Events = [new(a.Id, a.App, 1, "minimized", "winwindow", null)] };
        BehaviorReplay.Predict([first, next, gone], [], shadow);
        check(shadow.Evidence(ab) is { Unknown: 1, Recent: "" },
            "sparse replay also excludes automated departures");
        var replayRule = new WindowBehaviorRule("demo", "demo", a.App, [b.App]);
        var interrupted = next with { Tick = 20000, Time = first.Time.AddMilliseconds(20000), Events = [] };
        check(BehaviorReplay.Predict([first, next, interrupted], [replayRule]).Count == 0,
            "a missing heartbeat cannot bridge an automation delay");
    }
}
