namespace NeatWin.Core;

// 每一位代表一组预设价格在同一轮现场是否更接近用户的手动落点。没有身份、坐标和应用名。
internal sealed record FitSample(string Event, int Day, int Better, int Worse);
internal sealed record FitHistory(int Version, FitSample[] Samples);

internal sealed class LocalParameterFit
{
    // 第 0 项固定为中性对照。顺序、语义或取值变化时一并升级存储版本。
    private static readonly SceneWeights[] Profiles = [
        new(), new(Intervention: 1 / 1.2), new(Intervention: 1.2),
        new(Continuity: 1.2), new(Continuity: 1 / 1.2),
        new(Reflow: 1.2), new(Reflow: 1 / 1.2),
        new(Information: 1.15, Switching: 1.1), new(Switching: 1.2, Continuity: 1.1)
    ];
    private readonly List<FitSample> _samples = [];
    internal FitHistory Snapshot() => new(1, _samples.ToArray());
    private static int Day(DateTimeOffset time) => (int)(time.ToUnixTimeSeconds() / 86400);

    internal void Load(FitHistory? history, DateTimeOffset now)
    {
        _samples.Clear();
        if (history is not { Version: 1, Samples.Length: <= 32 }) return;
        foreach (var s in history.Samples)
        {
            if (s is not { Event: "opening" or "ongoing" } || Day(now) - s.Day is < 0 or > 30 ||
                s.Better < 0 || s.Worse < 0 || (s.Better & s.Worse) != 0 ||
                (s.Better | s.Worse) >= 1 << Profiles.Length || ((s.Better | s.Worse) & 1) != 0) continue;
            _samples.Add(s);
        }
    }

    // 只在发生可归因的手动纠正时重排，无需再求解。冻结候选、原层序、其他窗口及门槛以外的排序项。
    internal bool Observe(string kind, DateTimeOffset now, PlannedGroup group, int main, RectI end)
    {
        if (group.Portfolio is not { SuppressFit: false, Ballots.Length: > 1 } p ||
            p.Ballots[0].Components is not { } baseline || !group.Ids.Contains(main)) return false;
        int index = Array.IndexOf(group.Ids, main);
        var active = p.Applied ?? Profiles[0];
        if (!Profiles.Contains(active)) return false;
        var keep = p.Ballots[0];
        var rows = p.Ballots.Where(b => b.Feasible && b.Components != null && b.Rank != null &&
            b.Order.AsSpan().SequenceEqual(keep.Order) && b.Frames.Length == group.Ids.Length &&
            !b.Frames.Where((f, i) => i != index && f != keep.Frames[i]).Any()).Take(257).ToArray();
        if (rows.Length is < 2 or > 256 || !rows.Contains(p.Ballots[p.Selected])) return false;

        // 已有价格先还原到中性尺度。只允许替换在预设表中出现的项，绝不把上轮学习再乘一次。
        double Cost(TaskCostBreakdown c, SceneWeights w) => c.Total +
            c.InformationLoss * (w.Information / active.Information - 1) +
            c.Switching * (w.Switching / active.Switching - 1) +
            c.Continuity * (w.Continuity / active.Continuity - 1) +
            c.Reflow * (w.Reflow / active.Reflow - 1);
        RectI Winner(SceneWeights w)
        {
            double best = double.PositiveInfinity, original = Cost(baseline, w);
            var choice = keep;
            foreach (var b in rows)
            {
                if (b == keep) continue;
                var c = b.Components!;
                double score = Cost(c, w);
                if (score >= original - b.Threshold * active.Intervention / w.Intervention) continue;
                double rank = score + (b.Rank!.Value - c.Total);
                if (rank < best) { best = rank; choice = b; }
            }
            return SolverFeedbackSession.Box(p, choice, index);
        }
        // 信誉、后继可达性或其他特例左右了真实选择时，不把它误归因给价格。
        if (Winner(active) != SolverFeedbackSession.Box(p, p.Ballots[p.Selected], index)) return false;
        int better = 0, worse = 0;
        var neutral = Winner(Profiles[0]);
        for (int i = 1; i < Profiles.Length; i++)
        {
            var alternative = Winner(Profiles[i]);
            if (WindowStateRules.Near(alternative, neutral)) continue;
            // 只给明确选中一种可行结果的操作记票，避免像素距离把完全不同的手摆强行解释为偏好。
            bool matches = WindowStateRules.Near(alternative, end), control = WindowStateRules.Near(neutral, end);
            if (matches && !control) better |= 1 << i;
            if (control && !matches) worse |= 1 << i;
        }
        if ((better | worse) == 0) return false;
        _samples.RemoveAll(s => Day(now) - s.Day is < 0 or > 30);
        _samples.Add(new(kind, Day(now), better, worse));
        if (_samples.Count > 32) _samples.RemoveAt(0);
        return true;
    }

    internal SceneWeights? Best(string kind)
    {
        int leader = 0, margin = 0;
        for (int i = 1; i < Profiles.Length; i++)
        {
            int bit = 1 << i;
            var recent = _samples.Where(s => s.Event == kind && ((s.Better | s.Worse) & bit) != 0).TakeLast(8).ToArray();
            if (recent.Length < 4 || (recent[^1].Worse & bit) != 0) continue;
            int wins = recent.Count(s => (s.Better & bit) != 0);
            if (wins < 4 || wins < .8 * recent.Length) continue;
            int score = 2 * wins - recent.Length;
            if (score > margin) { leader = i; margin = score; }
        }
        return leader == 0 ? null : Profiles[leader];
    }
}
