namespace NeatWin.Core;

// 现场和角色只在会话内使用。跨会话只保存预设参数相对中性对照的匿名胜负。
internal sealed class SessionLayoutLearning
{
    internal sealed record Trial(int Epoch, string Request, string Event, DateTimeOffset Verified, int Main,
        RectI Before, RectI Applied, RectI Area, uint Dpi, int Peer, RectI PeerRect, string? MainUse,
        string? PeerUse, RectI[]? Alternatives, Dictionary<int, RectI> Desktop, PlannedGroup? FitGroup);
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
    private Trial? _ready;
    private int _epoch;
    private LayoutScene[] _scenes = [];
    private RolePairRule[] _pairs = [];

    internal void Reset()
    {
        _epoch++;
        Next(null);
        _votes.Clear();
        _fit.Load(null, default);
        _scenes = [];
        _pairs = [];
    }

    internal void Next(string? request)
    {
        _awaiting = request;
        _ready = null;
    }

    internal void Verified(LayoutRunObservation run)
    {
        if (run.RequestId != _awaiting) return;
        _awaiting = null;
        if (run.Trigger is not ("automatic-workspace" or "automatic-opening") ||
            run.Signals is not { Main: > 0, GestureAnchor: 0, DecisionKind: "Switch" or "Opening" } signals ||
            run.SubmitGuard != null || run.SubmissionFailures is { Length: > 0 } || run.MinimizeTarget != null ||
            run.Layers.Length > 0 || run.Before.Truncated || run.Actual is not { Truncated: false } actual ||
            actual.Time < run.Before.Time || run.Targets.Length > 1) return;
        int main = signals.Main;
        var before = run.Before.Windows.FirstOrDefault(w => w.Id == main && w.Foreground && w.Manageable && !w.LocalSurface);
        var front = actual.Windows.FirstOrDefault(w => w.Id == main && w.Foreground && w.Manageable && !w.LocalSurface);
        if (before == null || front == null || before.Dpi != front.Dpi || before.WorkArea != front.WorkArea ||
            run.Before.Windows.Length != actual.Windows.Length || run.Before.Windows.Any(w => w.Id != main &&
            !actual.Windows.Any(a => a.Id == w.Id && a.Rect == w.Rect && a.WorkArea == w.WorkArea && a.ZOrder == w.ZOrder))) return;

        RectI[]? alternatives = null;
        if (run.Targets is [var submitted])
        {
            if (run.Outcome != "observed-match" || submitted.Id != main ||
                !WindowStateRules.Near(submitted.Target, front.Rect) || WindowStateRules.Near(before.Rect, front.Rect)) return;
        }
        else
        {
            // 原位后补摆只有在求解器确实比较过可行落点时，才能证明本轮可能介入不足。
            if (run.Outcome != "kept-original" || before.Rect != front.Rect ||
                run.Proposal is { Targets.Length: > 0 } or { Layers.Length: > 0 } ||
                run.Groups.FirstOrDefault(g => g.Selected == "keep" && g.Ids.Contains(main)) is not { Portfolio: { } portfolio } group) return;
            int index = Array.IndexOf(group.Ids, main);
            var frames = group.Ids.Select(id => actual.Windows.FirstOrDefault(w => w.Id == id)?.Rect).ToArray();
            bool SingleWindow(SolverBallot ballot)
            {
                if (!ballot.Feasible) return false;
                for (int i = 0; i < group.Ids.Length; i++)
                    if (ballot.Order[i] != i || i != index && frames[i] != SolverFeedbackSession.Box(portfolio, ballot, i))
                        return false;
                return true;
            }
            alternatives = portfolio.Ballots.Where(SingleWindow)
                .Select(b => SolverFeedbackSession.Box(portfolio, b, index)).Where(r => r != front.Rect).Distinct().Take(64).ToArray();
        }
        var peer = signals is { Switches: >= 2, FocusEvidence: "recent-switch-pair", Companion: > 0 }
            ? actual.Windows.FirstOrDefault(w => w.Id == signals.Companion && w.Manageable && !w.LocalSurface &&
                !w.Topmost && w.WorkArea == front.WorkArea && w.OwnerId == 0) : null;
        _ready = new(_epoch, run.RequestId, signals.DecisionKind == "Opening" ? "opening" : "ongoing",
            actual.Time, main, before.Rect, front.Rect, front.WorkArea, front.Dpi, peer?.Id ?? 0, peer?.Rect ?? default,
            signals.InstanceUses?.GetValueOrDefault(main), signals.InstanceUses?.GetValueOrDefault(peer?.Id ?? 0), alternatives,
            actual.Windows.Where(w => w.Manageable && !w.LocalSurface).ToDictionary(w => w.Id, w => w.Rect),
            run.Groups.FirstOrDefault(g => g.Ids.Contains(main) && g.Portfolio?.Ballots.FirstOrDefault()?.Components != null));
    }

    // 在用户接手时消费一次。后续松手辅助可能先于稳定回执到达，不能拿它替换用户开始拖动时的现场。
    internal Trial? Take(int instance)
    {
        var trial = _ready;
        Next(null);
        return trial?.Main == instance ? trial : null;
    }

    internal void Learn(Trial? trial, WindowAdjustmentObservation edit, HabitAxes eligible)
    {
        if (trial == null || trial.Epoch != _epoch || trial.Main != edit.WindowId || edit.Outcome != "stable" ||
            edit.StartContext is not { Truncated: false } start || edit.SettledContext is not { Truncated: false } settled ||
            (start.Time - trial.Verified).TotalSeconds is < 0 or > 30 || edit.StartWorkArea != trial.Area ||
            edit.WorkArea != trial.Area || edit.Dpi != trial.Dpi || !WindowStateRules.Near(edit.Start, trial.Applied) ||
            !start.Windows.Any(w => w.Id == trial.Main && w.Foreground && w.Rect == edit.Start) ||
            !settled.Windows.Any(w => w.Id == trial.Main && WindowStateRules.Near(w.Rect, edit.End)) ||
            WindowStateRules.Near(edit.Start, edit.End)) return;
        // 期间另开或移动了独立窗口，补摆就可能是在解决新问题。主窗位置相同仍不足以归因。
        int visible = 0;
        foreach (var w in start.Windows)
        {
            if (!w.Manageable || w.LocalSurface) continue;
            if (!trial.Desktop.TryGetValue(w.Id, out var rect) || !WindowStateRules.Near(rect, w.Rect)) return;
            visible++;
        }
        if (visible != trial.Desktop.Count || settled.Windows.Count(w => w.Manageable && !w.LocalSurface) != visible ||
            settled.Windows.Any(w => w.Manageable && !w.LocalSurface && w.Id != trial.Main &&
                (!trial.Desktop.TryGetValue(w.Id, out var r) || !WindowStateRules.Near(r, w.Rect)))) return;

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

        // 视频比例等后处理可能改变求解器的赢家。真实起点和终点都吻合才有资格比较。
        int index = trial.FitGroup == null ? -1 : Array.IndexOf(trial.FitGroup.Ids, trial.Main);
        bool fitted = index >= 0 && trial.FitGroup is { Portfolio: { } portfolio } fitGroup &&
            SolverFeedbackSession.Box(portfolio, portfolio.Ballots[0], index) == trial.Before &&
            WindowStateRules.Near(SolverFeedbackSession.Box(portfolio, portfolio.Ballots[portfolio.Selected], index), trial.Applied) &&
            _fit.Observe(trial.Event, settled.Time, fitGroup, trial.Main, edit.End);
        if (fitted) Save?.Invoke(_fit.Snapshot());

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
        {
            // 会话样本未经跨天回放，限制在一档轻微修正，暂停或清空本机学习后即失效。
            double Weight(string axis) => Math.Pow(1.20, Direction(_votes.Where(v => v.Event == kind && v.Cost == axis).TakeLast(8).ToArray()));
            var weights = _fit.Best(kind) ?? new SceneWeights(Intervention: Weight("Intervention"), Continuity: Weight("Continuity"), Reflow: Weight("Reflow"));
            if (weights != new SceneWeights()) scenes.Add(new("session-" + kind, "workspace", Weights: weights, WorkspaceEvent: kind));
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

    internal CompiledLayoutRules Apply(CompiledLayoutRules rules)
    {
        if (_scenes.Length == 0 && _pairs.Length == 0) return rules;
        // 显式导入的场景和配对先匹配，禁止同一事件连乘两遍。没有新证据时完全沿用旧规则。
        var scenes = (rules.Scenes ?? []).Concat(_scenes).DistinctBy(s => s.Id).Take(64).ToArray();
        var pairs = (rules.RolePairs ?? []).Concat(_pairs).Take(32).ToArray();
        var combined = rules with { Version = 9, Scenes = scenes, RolePairs = pairs };
        return combined.IsValid() ? combined : rules;
    }
}
