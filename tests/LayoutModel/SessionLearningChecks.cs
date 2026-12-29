using NeatWin.Core;

internal static class SessionLearningChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var learning = new SessionLayoutLearning();
        var defaults = CompiledLayoutRules.Default;
        var area = new RectI(0, 0, 1920, 1080);
        var origin = new RectI(65, 45, 780, 980);
        var peer = new RectI(110, 45, 780, 980);
        var shifted = origin with { X = 520 };
        var manual = origin with { X = 975 };
        var fit = new LocalParameterFit();
        var at = DateTimeOffset.UnixEpoch;
        PlannedGroup Prices(double cost, bool applied = false)
        {
            var prices = new SceneWeights(Intervention: 1 / 1.2);
            var threshold = applied ? .12 : .1;
            var selectKeep = cost >= 1 - threshold;
            SolverBallot[] rows = [
                new([0], [0], ["keep"], true, false, 1) { Components = new(0,0,0,0,1,0,0,0) },
                new([1], [0], ["move"], true, !selectKeep, cost)
                    { Components = new(0,0,0,0,cost,0,0,0), Threshold = threshold }];
            return new([1], selectKeep ? "keep" : "move", 0, [], Portfolio: new SolverPortfolio("single",
                [[origin.X, origin.Y, origin.Width, origin.Height],[shifted.X, shifted.Y, shifted.Width, shifted.Height]],
                rows, new(), selectKeep ? 0 : 1, selectKeep ? 0 : 1, 0, null) { Applied = applied ? prices : null });
        }
        check(!fit.Observe("opening", at, Prices(.5), 1, origin) &&
            !fit.Observe("opening", at, Prices(.89), 1, manual), "no vote for identical decisions or unsupported manual choices");
        for (int i = 0; i < 3; i++) fit.Observe("ongoing", at.AddMinutes(i), Prices(.89), 1, origin);
        check(fit.Best("ongoing") == null, "profile needs a separate confirmation");
        fit.Observe("ongoing", at.AddMinutes(4), Prices(.89), 1, origin);
        var copy = new LocalParameterFit();
        copy.Load(fit.Snapshot(), at.AddDays(1));
        check(copy.Best("ongoing") is { Intervention: < 1 } && copy.Best("opening") == null,
            "bounded anonymous votes survive restart and keep event scopes separate");
        copy.Observe("ongoing", at.AddDays(2), Prices(.89, true), 1, shifted);
        check(copy.Best("ongoing") == null, "active prices are reversed before comparison, fresh contradiction retires a profile");
        copy.Load(fit.Snapshot(), at.AddDays(31));
        check(copy.Best("ongoing") == null, "stale ballots expire");
        int serial = 0;
        void Adjust(RectI end, bool keep = false, string kind = "Switch", string? invalid = null, bool same = false, double? price = null)
        {
            int n = ++serial;
            int a = same ? 1 : 2 * n + 1, b = a + 1;
            string id = $"test-{n}";
            var now = DateTimeOffset.UnixEpoch.AddMinutes(n);
            var applied = keep ? origin : shifted;
            WorkspaceFrame Frame(int seconds, RectI r) => new(now.AddSeconds(seconds),
                [new(a, r, area, 96, 0, true, false, true, 1),
                 new(b, peer, area, 96, 1, false, false, true, .7)]);
            var signals = new RecordedTaskSignals(a, b, 4, "recent-switch-pair", [], [],
                InstanceUses: new() { [a] = "editing", [b] = "reading" }, DecisionKind: kind);
            var portfolio = new SolverPortfolio("workspace",
                [[manual.X, manual.Y, manual.Width, manual.Height], [peer.X, peer.Y, peer.Width, peer.Height]],
                [new([0, 1], [0, 1], ["single"], invalid != "impossible", true, .5)], new(), 0, 0, 0, null);
            var receipt = new LayoutRunObservation(LayoutRunObservation.CurrentVersion, "desktop", id, "automatic-workspace",
                Frame(0, origin), keep ? [] : [new(a, applied)], [],
                [price.HasValue ? Prices(price.Value) with { Ids = [a] } :
                    new([a, b], keep ? "keep" : "single", 0, [], Portfolio: portfolio)],
                Frame(1, applied), invalid == "failed" ? "observed-difference" : keep ? "kept-original" : "observed-match", [],
                Signals: signals, SubmitGuard: invalid == "blocked" ? "input" : null);
            learning.Next(id);
            if (invalid == "stale") learning.Next("later");
            learning.Verified(receipt);
            var trial = learning.Take(a);
            if (learning.Take(a) != null) throw new InvalidOperationException("a receipt cannot vote twice");
            if (invalid == "reset") learning.Reset();
            var start = Frame(2, applied);
            if (invalid == "moved-peer") start.Windows[1] = start.Windows[1] with { Rect = peer with { X = 200 } };
            var edit = new WindowAdjustmentObservation(now.AddSeconds(3), "desktop", a, applied, end, area, area,
                96, 450, [], invalid == "assisted" ? "assisted-release" : "stable", StartContext: start,
                EndContext: Frame(3, end), SettledContext: Frame(4, end), AfterRequest: keep ? null : id,
                PriorPlacement: keep ? null : new(id, 1200, origin, shifted),
                StartUsage: new(a, b, true, [], [b]));
            learning.Learn(trial, edit, LayoutHabits.Coalesce([edit])[0]);
        }

        int saved = 0;
        learning.Save = snapshot => saved = snapshot.Samples.Length;
        for (int i = 0; i < 4; i++) Adjust(origin, price: .5);
        check(learning.Apply(defaults) == defaults && saved == 0,
            "real receipts with price data do not fall back to guessing intervention from an uninformative reversal");
        for (int i = 0; i < 4; i++) Adjust(origin, price: .89);
        check(learning.Suggestions is [{ WorkspaceEvent: "ongoing", Weights.Intervention: < 1 }] && saved == 4 &&
            learning.Apply(defaults).Scenes is [{ Weights.Intervention: < 1 }],
            "only independent verified disagreements update the stored profile, live rules and read-only advice together");
        learning.Reset();
        foreach (string excluded in new[] { "stale", "failed", "blocked", "assisted", "moved-peer", "reset" })
        {
            for (int i = 0; i < 4; i++) Adjust(origin, invalid: excluded);
            check(learning.Apply(defaults) == defaults, $"local learning excludes {excluded} from feedback");
        }
        for (int i = 0; i < 4; i++) Adjust(origin, kind: "Restore");
        check(learning.Apply(defaults) == defaults, "missing, late, blocked, assisted and restored placements cannot teach local prices");
        for (int i = 0; i < 3; i++) Adjust(origin);
        check(learning.Apply(defaults) == defaults, "three local votes await fresh confirmation");
        Adjust(origin);
        var learned = learning.Apply(defaults);
        check(learned.IsValid() && learned.Scenes is [{ WorkspaceEvent: "ongoing", Weights.Intervention: < 1 }] &&
            learned.RolePairs is [], "four complete returns only reduce intervention on a matching switch");
        Adjust(manual, keep: true);
        check(learning.Apply(defaults) == defaults, "a feasible missed placement suspends conflicting local intervention advice");
        learning.Reset();
        for (int i = 0; i < 4; i++) Adjust(origin with { X = 300 }, kind: "Opening");
        check(learning.Apply(defaults).Scenes is [{ WorkspaceEvent: "opening", Weights.Continuity: > 1, Weights.Intervention: 1 }],
            "a partial return changes motion cost without changing intervention or another event");
        learning.Reset();
        for (int i = 0; i < 5; i++) Adjust(manual, keep: true, invalid: "impossible", same: true);
        check(learning.Apply(defaults) == defaults, "blocked alternatives and one repeated instance pair cannot teach a transferable rule");
        learning.Reset();
        for (int i = 0; i < 4; i++) Adjust(manual, keep: true);
        var prior = new LayoutScene("imported", "workspace", Weights: new(Intervention: .5), WorkspaceEvent: "ongoing");
        var merged = learning.Apply(new(Version: 9, Scenes: [prior]));
        check(merged.IsValid() && merged.Scenes is [var first, { Weights.Intervention: > 1 }] && first == prior &&
            merged.RolePairs is [{ FirstRole: "editing", SecondRole: "reading", FirstSide: "right", OnlyWhenPaired: true }],
            "independent feasible corrections transfer direction only behind an explicit profile and a current working pair");
        learning.Reset();
        check(learning.Apply(defaults) == defaults, "reset drops local evidence and all pending requests");
    }
}
