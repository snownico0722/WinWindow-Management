namespace NeatWin.Core;

// 现场和角色只在会话内使用。跨会话只保存预设参数相对中性对照的匿名胜负。
internal sealed class SessionLayoutLearning
{
    internal sealed record Trial(int Epoch, string Request, string Event, DateTimeOffset Verified, int Main,
        RectI Before, RectI Applied, RectI Area, uint Dpi, int Peer, RectI PeerRect, string? MainUse,
        string? PeerUse, RectI[]? Alternatives, Dictionary<int, ObservedWindow> Desktop, PlannedGroup? FitGroup);
    private readonly LocalParameterFit _fit = new();
    internal LayoutScene[] Suggestions => _scenes.ToArray();
    internal Action<FitHistory>? Save { get; set; }
    internal void Load(FitHistory? history)
    {
        _fit.Load(history, DateTimeOffset.UtcNow);
        Rebuild();
    }

    private sealed record Vote(string Event, string Cost, int Direction, int Main, int Peer,
        string? First = null, string? Second = null, double? Depth = null);

    private readonly List<Vote> _votes = [];
    private string? _awaiting;
    private readonly Dictionary<int, Trial> _ready = [];
    internal int Opportunities { get; private set; }
    internal int VerifiedCount { get; private set; }
    internal int Corrections { get; private set; }
    internal int Comparable { get; private set; }
    internal int SameChoice { get; private set; }
    internal int Unmatched { get; private set; }
    internal int Accepted { get; private set; }
    private int _epoch;
    private LayoutScene[] _scenes = [];
    private RolePairRule[] _pairs = [];

    internal void Reset()
    {
        _epoch++;
        Opportunities = VerifiedCount = Corrections = Comparable = SameChoice = Unmatched = Accepted = 0;
        Next(null);
        _votes.Clear();
        _fit.Load(null, default);
        _scenes = [];
        _pairs = [];
    }

    internal void Next(string? request)
    {
        _awaiting = request;
        _ready.Clear();
    }

    internal void Verified(LayoutRunObservation run)
    {
        if (run.RequestId != _awaiting) return;
        _awaiting = null;
        if (run.Trigger is not ("automatic-workspace" or "automatic-opening") ||
            run.Signals is not { Main: > 0, GestureAnchor: 0, DecisionKind: "Switch" or "Opening" } signals) return;
        Opportunities++;
        if (run.SubmitGuard != null || run.SubmissionFailures is { Length: > 0 } || run.MinimizeTarget != null ||
            run.Layers.Length > 0 || run.Before.Truncated || run.Actual is not { Truncated: false } actual ||
            actual.Time < run.Before.Time || run.Targets.Length > 4 || run.Before.Windows.Length != actual.Windows.Length) return;
        bool kept = run.Targets.Length == 0;
        if (kept ? run.Outcome != "kept-original" || run.Proposal is { Targets.Length: > 0 } or { Layers.Length: > 0 }
            : run.Outcome != "observed-match") return;

        int main = signals.Main;
        var group = run.Groups.FirstOrDefault(g => g.Ids.Contains(main));
        var portfolio = group?.Portfolio;
        bool priced = portfolio?.Ballots.FirstOrDefault()?.Components != null;
        if (kept && (portfolio == null || group?.Selected != "keep")) return;
        if (priced && portfolio!.SuppressFit) return;
        int[] members = [main];
        if (priced && group != null && portfolio != null)
        {
            var indices = portfolio.Participants ?? Enumerable.Range(0, group.Ids.Length).ToArray();
            if (indices.Length is < 1 or > 4 || indices.Any(i => (uint)i >= group.Ids.Length) ||
                (uint)portfolio.Selected >= portfolio.Ballots.Length) return;
            members = indices.Select(i => group.Ids[i]).ToArray();
            if (!members.Contains(main) || members.Distinct().Count() != members.Length) return;
        }
        if (run.Targets.Any(t => !members.Contains(t.Id)) || run.Targets.Select(t => t.Id).Distinct().Count() != run.Targets.Length) return;
        var desktop = actual.Windows.Where(w => w.Manageable && !w.LocalSurface).ToDictionary(w => w.Id);
        if (!desktop.TryGetValue(main, out var front) || !front.Foreground || !run.Before.Windows.Any(w => w.Id == main && w.Foreground) ||
            members.Any(id => !desktop.TryGetValue(id, out var w) || w.Topmost || w.OwnerId != 0 || w.WorkArea != front.WorkArea)) return;

        // 整组核对，不能只看被纠正的那扇窗。漏提、应用拒绝、视频后处理改写、层序和局外变化一律放弃。
        // 两帧都按层序采集。依次核对即可，不必为每扇窗再搜索整个桌面。
        for (int i = 0; i < actual.Windows.Length; i++)
        {
            var old = run.Before.Windows[i];
            var now = actual.Windows[i];
            if (now.Id != old.Id || now.WorkArea != old.WorkArea || now.Dpi != old.Dpi || now.ZOrder != old.ZOrder ||
                now.OwnerId != old.OwnerId || now.Topmost != old.Topmost || now.Manageable != old.Manageable ||
                now.LocalSurface != old.LocalSurface) return;
            var submitted = run.Targets.FirstOrDefault(t => t.Id == old.Id);
            if (submitted == null ? old.Rect != now.Rect :
                !WindowStateRules.Near(submitted.Target, now.Rect) || WindowStateRules.Near(old.Rect, now.Rect)) return;
        }
        if (priced && group != null && portfolio != null)
        {
            var keep = portfolio.Ballots[0];
            var selected = portfolio.Ballots[portfolio.Selected];
            if (!selected.Feasible || !selected.Order.SequenceEqual(Enumerable.Range(0, group.Ids.Length))) return;
            for (int i = 0; i < group.Ids.Length; i++)
            {
                int id = group.Ids[i];
                if (run.Before.Windows.FirstOrDefault(w => w.Id == id)?.Rect != SolverFeedbackSession.Box(portfolio, keep, i) ||
                    !desktop.TryGetValue(id, out var applied) ||
                    !WindowStateRules.Near(applied.Rect, SolverFeedbackSession.Box(portfolio, selected, i))) return;
            }
        }
        RectI[]? alternatives = kept ? [] : null;
        if (kept && !priced && group != null && portfolio != null)
        {
            int index = Array.IndexOf(group.Ids, main);
            bool SingleWindow(SolverBallot ballot)
            {
                if (!ballot.Feasible) return false;
                for (int i = 0; i < group.Ids.Length; i++)
                    if (ballot.Order[i] != i || i != index && desktop.GetValueOrDefault(group.Ids[i])?.Rect != SolverFeedbackSession.Box(portfolio, ballot, i))
                        return false;
                return true;
            }
            alternatives = portfolio.Ballots.Where(SingleWindow)
                .Select(b => SolverFeedbackSession.Box(portfolio, b, index)).Where(r => r != front.Rect).Distinct().Take(64).ToArray();
        }
        var peer = signals is { Switches: >= 2, FocusEvidence: "recent-switch-pair", Companion: > 0 }
            ? desktop.GetValueOrDefault(signals.Companion) : null;
        if (peer != null && (peer.Topmost || peer.WorkArea != front.WorkArea || peer.OwnerId != 0)) peer = null;
        foreach (int id in members)
        {
            if (!kept && !run.Targets.Any(t => t.Id == id)) continue;
            var before = run.Before.Windows.First(w => w.Id == id);
            var applied = desktop[id];
            _ready[id] = new(_epoch, run.RequestId, signals.DecisionKind == "Opening" ? "opening" : "ongoing",
                actual.Time, id, before.Rect, applied.Rect, applied.WorkArea, applied.Dpi, id == main ? peer?.Id ?? 0 : 0, peer?.Rect ?? default,
                signals.InstanceUses?.GetValueOrDefault(id), signals.InstanceUses?.GetValueOrDefault(peer?.Id ?? 0), alternatives,
                desktop, priced ? group : null);
        }
        if (_ready.Count != 0) VerifiedCount++;
    }

    // 在用户接手时消费一次。后续松手辅助可能先于稳定回执到达，不能拿它替换用户开始拖动时的现场。
    internal Trial? Take(int instance)
    {
        var trial = _ready.GetValueOrDefault(instance);
        Next(null);
        return trial;
    }

    internal void Learn(Trial? trial, WindowAdjustmentObservation edit, HabitAxes eligible)
    {
        if (trial == null || trial.Epoch != _epoch || trial.Main != edit.WindowId) return;
        // 过期后才开始的拖动和原地松手都不属于对本轮结果的纠正。
        if (edit.StartContext is not { } start || (start.Time - trial.Verified).TotalSeconds is < 0 or > 30 ||
            WindowStateRules.Near(edit.Start, edit.End)) return;
        Corrections++;
        if (edit.Outcome != "stable" || start.Truncated || edit.SettledContext is not { Truncated: false } settled ||
            edit.StartWorkArea != trial.Area ||
            edit.WorkArea != trial.Area || edit.Dpi != trial.Dpi || !WindowStateRules.Near(edit.Start, trial.Applied) ||
            !start.Windows.Any(w => w.Id == trial.Main && w.Foreground && w.Rect == edit.Start) ||
            !settled.Windows.Any(w => w.Id == trial.Main && WindowStateRules.Near(w.Rect, edit.End))) return;
        // 期间另开或移动了独立窗口，补摆就可能是在解决新问题。主窗位置相同仍不足以归因。
        bool SameDesktop(WorkspaceFrame frame)
        {
            int visible = 0;
            foreach (var w in frame.Windows)
            {
                if (!w.Manageable || w.LocalSurface) continue;
                if (!trial.Desktop.TryGetValue(w.Id, out var prior) || w.Dpi != prior.Dpi || w.WorkArea != prior.WorkArea ||
                    w.OwnerId != prior.OwnerId || w.Topmost != prior.Topmost || w.Id != trial.Main && !WindowStateRules.Near(prior.Rect, w.Rect)) return false;
                visible++;
            }
            // 手动接手搭档允许把它带到前台，其他窗口的相对次序仍应一致。
            return visible == trial.Desktop.Count && frame.Windows.Where(w => w.Manageable && !w.LocalSurface && w.Id != trial.Main)
                .OrderBy(w => w.ZOrder).Select(w => w.Id).SequenceEqual(trial.Desktop.Values.Where(w => w.Id != trial.Main)
                    .OrderBy(w => w.ZOrder).Select(w => w.Id));
        }
        if (!SameDesktop(start) || !SameDesktop(settled)) return;

        int count = _votes.Count;
        // 只有不含价格分解的旧回执沿用会话方向票，和新画像不叠乘。
        void Cost(string cost, int direction)
        {
            if (trial.FitGroup == null) _votes.Add(new(trial.Event, cost, direction, trial.Main, trial.Peer));
        }
        if (trial.Alternatives != null)
        {
            if (edit.AfterRequest != null) return;
            if (trial.Alternatives.Any(r => WindowStateRules.Near(r, edit.End))) Cost("Intervention", 1);
        }
        else
        {
            if (edit.AfterRequest != trial.Request || edit.PriorPlacement is not { ElapsedMs: >= 0 and <= 30_000 } link ||
                link.RequestId != trial.Request || link.Before != trial.Before || !WindowStateRules.Near(link.Submitted, trial.Applied)) return;
            if (WindowStateRules.Near(trial.Before, edit.End)) Cost("Intervention", -1);
            else
            {
                // 只接受同一轴的回拉或继续移动。拉左边框同时改变宽度和横坐标，不能当两票。
                var axes = Enum.GetValues<PlacementAxis>().Where(a =>
                    Math.Abs(ShadowAxis.Get(edit.End, a) - ShadowAxis.Get(edit.Start, a)) > 3).ToArray();
                if (axes is [var axis])
                {
                    int origin = ShadowAxis.Get(trial.Before, axis);
                    double step = ShadowAxis.Get(trial.Applied, axis) - origin;
                    if (Math.Abs(step) > 3)
                    {
                        double fraction = (ShadowAxis.Get(edit.End, axis) - origin) / step;
                        if (fraction > 0 && Math.Abs(fraction - 1) > .05)
                            Cost(axis is PlacementAxis.X or PlacementAxis.Y ? "Continuity" : "Reflow", Math.Sign(1 - fraction));
                    }
                }
            }
        }

        var result = trial.FitGroup is { } fitGroup ? _fit.Compare(trial.Event, settled.Time, fitGroup, trial.Main, edit.End, edit.Start) : FitOutcome.Excluded;
        if (result != FitOutcome.Excluded) Comparable++;
        if (result == FitOutcome.SameChoice) SameChoice++;
        if (result == FitOutcome.Unmatched) Unmatched++;
        bool fitted = result == FitOutcome.Voted;
        if (fitted)
        {
            Accepted++;
            Save?.Invoke(_fit.Snapshot());
        }

        // 角色方向只认拖动前就成立、到稳定时仍未移动的搭档。单纯撤销系统摆放不教学偏好。
        if (eligible.HasFlag(HabitAxes.Position) && trial.Peer != 0 && !LayoutHabits.HasLinkedReversal(edit) &&
            edit.StartUsage is { } use && use.SupportsPair(trial.Main, trial.Peer) &&
            trial.MainUse != null && trial.PeerUse != null && trial.MainUse != trial.PeerUse &&
            use.UseOf(trial.Main) == trial.MainUse && use.UseOf(trial.Peer) == trial.PeerUse &&
            start.Windows.Any(w => w.Id == trial.Peer && w.Rect == trial.PeerRect) &&
            settled.Windows.Any(w => w.Id == trial.Peer && w.Rect == trial.PeerRect) &&
            edit.End.VerticalOverlapRatio(trial.PeerRect) >= .5)
        {
            static string Role(string use) => use == "playback" ? "media" : use;
            string first = Role(trial.MainUse), second = Role(trial.PeerUse);
            bool reverse = string.CompareOrdinal(first, second) > 0;
            double dx = edit.End.X + edit.End.Width / 2d - trial.PeerRect.X - trial.PeerRect.Width / 2d;
            if (Math.Abs(dx) >= .1 * trial.Area.Width)
                _votes.Add(new("", "Role", Math.Sign(reverse ? -dx : dx), reverse ? trial.Peer : trial.Main,
                    reverse ? trial.Main : trial.Peer, reverse ? second : first, reverse ? first : second,
                    edit.End.HorizontalOverlapRatio(trial.PeerRect)));
        }
        if (_votes.Count == count && !fitted) return;
        if (_votes.Count > 64) _votes.RemoveRange(0, _votes.Count - 64);
        Rebuild();
    }

    private void Rebuild()
    {
        // 三次同向再用一次新选择确认。最近八次至少八成同向，最新一次反例立即撤销，不因旧票多而坚持。
        static int Direction(Vote[] votes) => votes.Length >= 4 &&
            votes.Count(v => v.Direction == votes[^1].Direction) >= .8 * votes.Length ? votes[^1].Direction : 0;
        var scenes = new List<LayoutScene>();
        foreach (string kind in new[] { "opening", "ongoing" })
        for (int size = 1; size <= 3; size++)
        {
            // 会话样本未经跨天回放，限制在一档轻微修正，暂停或清空本机学习后即失效。
            double Weight(string axis) => Math.Pow(1.20, Direction(_votes.Where(v => v.Event == kind && v.Cost == axis).TakeLast(8).ToArray()));
            var weights = _fit.Best(kind, size);
            if (weights == null && size == 1)
                weights = new(Intervention: Weight("Intervention"), Continuity: Weight("Continuity"), Reflow: Weight("Reflow"));
            if (weights != null && weights != new SceneWeights())
                scenes.Add(new($"session-{kind}-{size}", "workspace", Weights: weights, WorkspaceEvent: kind) { SessionSize = size });
        }
        _scenes = scenes.ToArray();
        var pairs = new List<RolePairRule>();
        foreach (var group in _votes.Where(v => v.Cost == "Role").GroupBy(v => (v.First, v.Second)))
        {
            var votes = group.TakeLast(8).ToArray();
            int side = Direction(votes);
            var agree = votes.Where(v => v.Direction == side).ToArray();
            if (side == 0 || agree.Select(v => (v.Main, v.Peer)).Distinct().Count() < 3) continue;
            var depths = agree.Select(v => v.Depth!.Value).Order().ToArray();
            pairs.Add(new(group.Key.First!, group.Key.Second!, side < 0 ? "left" : "right",
                depths[^1] - depths[0] <= .08 ? depths[depths.Length / 2] : null, true));
        }
        _pairs = pairs.ToArray();
    }

    internal CompiledLayoutRules Apply(CompiledLayoutRules rules, int size = 1) => ApplyScenes(ApplyPairs(rules), size);

    internal CompiledLayoutRules ApplyPairs(CompiledLayoutRules rules)
    {
        if (_pairs.Length == 0) return rules;
        var pairs = (rules.RolePairs ?? []).Concat(_pairs).Take(32).ToArray();
        var combined = rules with { Version = 9, RolePairs = pairs };
        return combined.IsValid() ? combined : rules;
    }

    internal CompiledLayoutRules ApplyScenes(CompiledLayoutRules rules, int size)
    {
        // 显式导入优先。仅将本轮同规模的画像送往求解器，回放仍可复现当时实际使用的规则。
        int scope = Math.Min(3, size);
        if (!_scenes.Any(s => s.SessionSize == scope)) return rules;
        var scenes = (rules.Scenes ?? []).Concat(_scenes.Where(s => s.SessionSize == scope)).DistinctBy(s => s.Id).Take(64).ToArray();
        var combined = rules with { Version = 9, Scenes = scenes, RolePairs = rules.RolePairs ?? [] };
        return combined.IsValid() ? combined : rules;
    }
}
