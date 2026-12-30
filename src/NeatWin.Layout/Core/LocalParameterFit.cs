namespace NeatWin.Core;

// 每一位代表一组预设价格在同一轮现场是否更接近用户的手动落点。没有身份、坐标和应用名。
internal sealed record FitSample(string Event, int Day, int Better, int Worse, int Size = 1);
internal sealed record FitHistory(int Version, FitSample[] Samples);

internal enum FitOutcome { Excluded, SameChoice, Unmatched, Voted }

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
    internal FitHistory Snapshot() => new(2, _samples.ToArray());
    private static int Day(DateTimeOffset time) => (int)(time.ToUnixTimeSeconds() / 86400);

    internal void Load(FitHistory? history, DateTimeOffset now)
    {
        _samples.Clear();
        if (history is not { Version: 2, Samples.Length: <= 192 }) return;
        foreach (var s in history.Samples)
        {
            if (s is not { Event: "opening" or "ongoing" } || Day(now) - s.Day is < 0 or > 30 ||
                s.Size is < 1 or > 3 || s.Better < 0 || s.Worse < 0 || (s.Better & s.Worse) != 0 ||
                (s.Better | s.Worse) >= 1 << Profiles.Length || ((s.Better | s.Worse) & 1) != 0) continue;
            Add(s);
        }
    }

    private void Add(FitSample sample)
    {
        _samples.Add(sample);
        if (_samples.Count(s => s.Event == sample.Event && s.Size == sample.Size) > 32)
            _samples.RemoveAt(_samples.FindIndex(s => s.Event == sample.Event && s.Size == sample.Size));
    }

    // 只在手动纠正后重排既有可行解。联合分宽、横移让位保留整组选票，局外窗口不许跟着变。
    internal bool Observe(string kind, DateTimeOffset now, PlannedGroup group, int edited, RectI end) =>
        Compare(kind, now, group, edited, end) == FitOutcome.Voted;

    internal FitOutcome Compare(string kind, DateTimeOffset now, PlannedGroup group, int edited, RectI end, RectI? gestureStart = null)
    {
        if (group.Portfolio is not { SuppressFit: false, Ballots.Length: > 1 } p ||
            p.Ballots[0].Components is not { } baseline || p.Selected < 0 || p.Selected >= p.Ballots.Length) return FitOutcome.Excluded;
        int index = Array.IndexOf(group.Ids, edited);
        int[] members = p.Participants ?? Enumerable.Range(0, group.Ids.Length).ToArray();
        if (members.Length is < 1 or > 4 || members.Any(i => (uint)i >= group.Ids.Length) || !members.Contains(index)) return FitOutcome.Excluded;
        var active = p.Applied ?? Profiles[0];
        if (!Profiles.Contains(active)) return FitOutcome.Excluded;
        var keep = p.Ballots[0];
        bool Comparable(SolverBallot ballot)
        {
            if (!ballot.Feasible || ballot.Components == null || ballot.Rank == null ||
                !ballot.Order.AsSpan().SequenceEqual(keep.Order) || ballot.Frames.Length != group.Ids.Length) return false;
            for (int i = 0; i < ballot.Frames.Length; i++)
                if (ballot.Frames[i] != keep.Frames[i] && !members.AsSpan().Contains(i)) return false;
            return true;
        }
        var rows = p.Ballots.Where(Comparable).Take(257).ToArray();
        if (rows.Length is < 2 or > 256 || !rows.Contains(p.Ballots[p.Selected])) return FitOutcome.Excluded;

        // 已有价格先还原到中性尺度。只允许替换在预设表中出现的项，绝不把上轮学习再乘一次。
        double Cost(TaskCostBreakdown c, SceneWeights w) => c.Total +
            c.InformationLoss * (w.Information / active.Information - 1) +
            c.Switching * (w.Switching / active.Switching - 1) +
            c.Continuity * (w.Continuity / active.Continuity - 1) +
            c.Reflow * (w.Reflow / active.Reflow - 1);
        SolverBallot Winner(SceneWeights w)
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
            return choice;
        }
        // 信誉、后继可达性或其他特例左右了真实选择时，不把它误归因给价格。
        var chosen = p.Ballots[p.Selected];
        if (!Winner(active).Frames.SequenceEqual(chosen.Frames)) return FitOutcome.Excluded;
        RectI Box(SceneWeights w) => SolverFeedbackSession.Box(p, Winner(w), index);
        // Windows 回执和拖动起点各自允许几像素舍入差。用户碰了哪一轴只看这次手势本身。
        var start = gestureStart ?? SolverFeedbackSession.Box(p, chosen, index);
        static bool Changed(int a, int b) => Math.Abs((long)a - b) > 3;
        bool width = Changed(start.Width, end.Width), height = Changed(start.Height, end.Height);
        bool x = !width && Changed(start.X, end.X), y = !height && Changed(start.Y, end.Y);
        // 拉左边框连带改变 X 时，只有宽度是独立证据。没有碰过的窗和轴不表达同意或反对。
        bool Matches(RectI a, RectI b) => !(x && Changed(a.X,b.X) || y && Changed(a.Y,b.Y) ||
            width && Changed(a.Width,b.Width) || height && Changed(a.Height,b.Height));
        int better = 0, worse = 0;
        bool different = false;
        var neutral = Box(Profiles[0]);
        for (int i = 1; i < Profiles.Length; i++)
        {
            var alternative = Box(Profiles[i]);
            if (Matches(alternative, neutral)) continue;
            different = true;
            // 只给明确选中一种可行结果的操作记票，避免像素距离把完全不同的手摆强行解释为偏好。
            bool matches = Matches(alternative, end), control = Matches(neutral, end);
            if (matches && !control) better |= 1 << i;
            if (control && !matches) worse |= 1 << i;
        }
        if ((better | worse) == 0) return different ? FitOutcome.Unmatched : FitOutcome.SameChoice;
        _samples.RemoveAll(s => Day(now) - s.Day is < 0 or > 30);
        Add(new(kind, Day(now), better, worse, Math.Min(3, members.Length)));
        return FitOutcome.Voted;
    }

    internal SceneWeights? Best(string kind, int size = 1)
    {
        int leader = 0, margin = 0;
        for (int i = 1; i < Profiles.Length; i++)
        {
            int bit = 1 << i;
            var recent = _samples.Where(s => s.Event == kind && s.Size == Math.Min(3, size) && ((s.Better | s.Worse) & bit) != 0).TakeLast(8).ToArray();
            if (recent.Length < 4 || (recent[^1].Worse & bit) != 0) continue;
            int wins = recent.Count(s => (s.Better & bit) != 0);
            if (wins < 4 || wins < .8 * recent.Length) continue;
            int score = 2 * wins - recent.Length;
            if (score > margin) { leader = i; margin = score; }
        }
        return leader == 0 ? null : Profiles[leader];
    }
}
