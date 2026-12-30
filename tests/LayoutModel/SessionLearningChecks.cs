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
        check(new LocalParameterFit().Compare("opening", at, Prices(.89), 1, origin with { Y = origin.Y + 5 },
            shifted with { Y = shifted.Y + 5 }) == FitOutcome.Voted,
            "rounding between the proposal and manual takeover does not create an unrelated Y correction");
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
        // 模拟分宽后只拉回宽度，保留系统给出的横坐标。第三窗留在现场，但不投票。
        var left = new RectI(20, 50, 1030, 940);
        var right = new RectI(920, 50, 970, 940);
        var leftNew = left with { X = 40, Width = 880 };
        var rightNew = right with { X = 950, Width = 920 };
        var idle = new RectI(80, 30, 850, 660);
        int[] Box(RectI r) => [r.X, r.Y, r.Width, r.Height];
        FitHistory? recorded = null;
        learning.Save = history => recorded = history;
        int jointNumber = 0;
        void Joint(int edited, bool peerOnly = false, string? invalid = null, int size = 2)
        {
            var time = at.AddMinutes(++jointNumber);
            var request = $"joint-{jointNumber}";
            var first = peerOnly ? left : leftNew;
            SolverBallot[] ballots = [
                new([0,1,2],[0,1,2],["keep"],true,false,1) { Components = new(0,0,0,0,1,0,0,0) },
                new([peerOnly ? 0 : 3,4,2],[0,1,2],["joint"],true,true,.89)
                    { Components = new(0,0,0,0,.89,0,0,0), Threshold = .1 }];
            var proposal = new SolverPortfolio("workspace", [Box(left),Box(right),Box(idle),Box(leftNew),Box(rightNew)],
                ballots, new(), 1, 1, 0, null) { Participants = Enumerable.Range(0,size).ToArray() };
            var group = new PlannedGroup([1,2,3], "joint", 0, [], Portfolio: proposal);
            WorkspaceFrame Frame(int step, RectI a, RectI b) => new(time.AddSeconds(step),
                [new(1,a,area,96,step >= 2 && edited == 2 ? 1 : 0,step < 2 || edited == 1,false,true,1),
                 new(2,b,area,96,step >= 2 && edited == 2 ? 0 : 1,step >= 2 && edited == 2,false,true,.8),
                 new(3,idle,area,96,2,false,false,true,.5)]);
            var actual = Frame(1,first,rightNew);
            if (invalid == "partial") actual.Windows[1] = actual.Windows[1] with { Rect = right };
            var receipt = new LayoutRunObservation(LayoutRunObservation.CurrentVersion, "session", request, "automatic-workspace",
                Frame(0,left,right), peerOnly ? [new(2,rightNew)] : [new(1,first),new(2,rightNew)], [], [group], actual, "observed-match", [],
                Signals: new(1,2,4,"recent-switch-pair",[],[],DecisionKind:"Switch"));
            learning.Next(request);
            learning.Verified(receipt);
            var trial = learning.Take(edited);
            check(learning.Take(edited == 1 ? 2 : 1) == null, "one request cannot teach a second window");
            var old = edited == 1 ? left : right;
            var applied = edited == 1 ? first : rightNew;
            var end = invalid == "axis" ? applied with { Y = 75 } : applied with { Width = old.Width };
            var start = Frame(invalid == "expired" ? 33 : 2,first,rightNew);
            var settled = Frame(4, edited == 1 ? end : first, edited == 2 ? end : rightNew);
            if (invalid == "changed") settled.Windows[2] = settled.Windows[2] with { Rect = idle with { X = 300 } };
            if (invalid == "dpi") start.Windows[1] = start.Windows[1] with { Dpi = 144 };
            var edit = new WindowAdjustmentObservation(time.AddSeconds(3), "session", edited, applied, end, area, area, 96, 400, [],
                "stable", StartContext:start, SettledContext:settled, AfterRequest:request, PriorPlacement:new(request,1200,old,applied));
            learning.Learn(trial, edit, HabitAxes.Width);
        }
        foreach (var reason in new[] { "partial", "changed", "dpi", "axis" }) Joint(1,invalid:reason);
        Joint(1,peerOnly:true);
        check(recorded == null && learning.Accepted == 0, "partial receipts, changed peers, unrelated axes and untouched participants abstain");
        Joint(2,peerOnly:true);
        Joint(1);
        Joint(2);
        check(learning.Suggestions.Length == 0, "three independent joint corrections are insufficient");
        Joint(1);
        check(learning.Accepted == 4 && learning.Opportunities == 9 && learning.VerifiedCount == 8 &&
            learning.Corrections == 7 && learning.Comparable == 5 &&
            learning.Apply(defaults,2).Scenes is [{ SessionSize: 2, Weights.Intervention: < 1 }] &&
            learning.Apply(defaults) == defaults && learning.Apply(defaults,3) == defaults,
            "main and companion width corrections share only the pair profile, with observable receipt and rejection counts");
        Joint(1,invalid:"expired");
        check(learning.Corrections == 7 && learning.Accepted == 4, "a late adjustment is not counted as a correction");
        for (int i = 0; i < 4; i++) Joint(2,size:3);
        var persisted = new LocalParameterFit();
        persisted.Load(recorded, at.AddDays(1));
        check(persisted.Best("ongoing",4) is { Intervention: < 1 } && persisted.Best("opening",2) == null &&
            persisted.Best("ongoing") == null && persisted.Best("ongoing",2) != null,
            "three and four share only their own scope across sessions");
        var current = new TaskLayoutContext(Focus:new(1,2,3), Attention:new Dictionary<nint,LayoutAttention>() { [1] = new(1,1,1,1,true) });
        var onscreen = Enumerable.Range(1,5).Select(i => new VisibleWindow(
            new(i,idle,idle,area,1,default,true,i==1,true,i),idle.Area,idle.Area,1)).ToArray();
        check(WorkspacePriority.Participants(onscreen,current).SequenceEqual(new nint[] {1,2}),
            "unrelated open windows do not turn a pair into a group");
        learning.Reset();
        persisted.Load(recorded! with { Version = 1 }, at.AddDays(1));
        check(persisted.Snapshot().Samples.Length == 0, "unscoped experimental votes are not guessed into a new scope");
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
