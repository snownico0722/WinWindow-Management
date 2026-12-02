namespace NeatWin.Core;

internal enum WorkspaceTimingIntent { Structural, FocusTransfer, Navigation }

internal sealed record WorkspaceTimingProfile(double[][] Outcomes);
internal readonly record struct WorkspaceTimingDecision(WorkspaceTimingIntent Intent, int WaitMs,
    double ContinuationProbability, double PersonalWeight, int NavigationDepth, int SharedWaitMs,
    int? UnadjustedWaitMs = null, MousePhase? Mouse = null);
internal readonly record struct WorkspaceTimingSample(long Started, long Ended, WorkspaceTimingIntent Intent,
    long Window, string Outcome, int? GapMs, WorkspaceTimingDecision Prediction);
internal readonly record struct LayoutScheduleEvent(Guid Id, int Attempt, long Tick, long Started,
    string Stage, WorkspaceChangeCause Cause, long? Due = null, WorkspaceTimingDecision? Decision = null)
{
    internal long[]? ChangeEvents { get; init; }
    internal int OmittedChanges { get; init; }
    internal int PointerRetries { get; init; }
}

// 每个样本记录同一活动紧接着发生的动作，或完整观察后没有续动作。布置回声、菜单及按住期间的时间不参与拟合。
internal sealed class WorkspaceTiming
{
    private static readonly int[] Boundaries = [0, 16, 32, 64, 120, 200, 320, 500, 800];
    internal const int HorizonMs = 800;
    private readonly double[][] _outcomes = Enumerable.Range(0, Enum.GetValues<WorkspaceTimingIntent>().Length)
        .Select(_ => new double[Boundaries.Length]).ToArray();
    private (WorkspaceTimingIntent Intent, long Tick, nint Window, bool Learn, WorkspaceTimingDecision Prediction)? _pending;
    internal Action<WorkspaceTimingSample>? RecordSample { get; init; }
    internal long? ObserveUntil => _pending is { } pending ? pending.Tick + HorizonMs : null;
    internal int Revision { get; private set; }

    internal void Restore(WorkspaceTimingProfile? profile)
    {
        Cancel();
        for (int i = 0; i < _outcomes.Length; i++)
        {
            Array.Clear(_outcomes[i]);
            if (profile?.Outcomes is not { } rows || i >= rows.Length || rows[i] is not { } row ||
                row.Length != Boundaries.Length) continue;
            for (int j = 0; j < row.Length; j++)
                if (double.IsFinite(row[j])) _outcomes[i][j] = Math.Clamp(row[j], 0, 40);
        }
        Revision++;
    }

    internal WorkspaceTimingProfile Snapshot() => new(_outcomes.Select(row => row.ToArray()).ToArray());
    internal void Cancel(long? now = null)
    {
        if (now is long end) Finish(end, "censored", null);
        else _pending = null;
    }

    internal void Observe(WorkspaceTimingIntent intent, long tick, nint window, bool learn, int depth = 0)
    {
        Advance(tick);
        if (window == 0 || !learn && RecordSample == null) { Cancel(tick); return; }
        if (_pending is { } previous)
        {
            // 结构变化可能是应用自己的迟到事件。只有焦点续接能标注下一次操作。
            if (intent != WorkspaceTimingIntent.Structural && tick > previous.Tick)
                Finish(tick, "focus-continuation", (int)(tick - previous.Tick));
            else if (window == previous.Window) return;
            else Cancel(tick);
        }
        _pending = (intent, tick, window, learn, Predict(intent, depth, learn));
    }

    internal void Interact(nint window, long tick)
    {
        Advance(tick);
        if (_pending is not { } pending || pending.Window != window || tick <= pending.Tick) return;
        Finish(tick, "target-input", (int)(tick - pending.Tick));
    }

    internal void Advance(long tick)
    {
        if (_pending is not { } pending || tick < pending.Tick + HorizonMs) return;
        Finish(pending.Tick + HorizonMs, "quiet-through-horizon", null);
    }

    private void Finish(long end, string outcome, int? gap)
    {
        if (_pending is not { } pending) return;
        _pending = null;
        if (pending.Learn && outcome != "censored") Add(pending.Intent, gap);
        RecordSample?.Invoke(new(pending.Tick, end, pending.Intent, pending.Window.ToInt64(), outcome, gap, pending.Prediction));
    }

    private void Add(WorkspaceTimingIntent intent, int? gap)
    {
        var outcomes = _outcomes[(int)intent];
        int bin = gap is int elapsed ? Array.FindIndex(Boundaries, bound => bound >= elapsed) - 1 : outcomes.Length - 1;
        for (int i = 0; i < outcomes.Length; i++) outcomes[i] *= .97;
        outcomes[bin]++;
        Revision++;
    }

    internal WorkspaceTimingDecision Predict(WorkspaceTimingIntent intent, int depth, bool personalize, MousePhase? mouse = null)
    {
        var outcomes = _outcomes[(int)intent];
        double samples = personalize ? outcomes.Sum() : 0;
        // 通用先验给快速单次动作更高优先级。弱样本只缓慢改变代价，导航链越深越可能还有下一步。
        double prior = intent switch
        {
            WorkspaceTimingIntent.Structural => .18,
            WorkspaceTimingIntent.FocusTransfer => .42,
            _ => Math.Min(.76, .49 + .065 * depth),
        };
        const double priorWeight = 8;
        double Weight(double count) => count / (count + priorWeight);
        double Continuation(double count) => (priorWeight * prior + (count > 0 ? count - outcomes[^1] : 0)) / (count + priorWeight);
        int Wait(double count)
        {
            double best = double.PositiveInfinity;
            int chosen = Boundaries[1];
            double covered = 0, continuation = Continuation(count);
            // 一个短等待只在它能覆盖足够多的下一步动作时有价值。剩下的迟到动作由现场保护处理。
            for (int i = 1; i < Boundaries.Length - 1; i++)
            {
                covered += count > 0 ? outcomes[i - 1] : 0;
                double sharedCovered = prior * (1 - Math.Exp(-Boundaries[i] / (intent == WorkspaceTimingIntent.Navigation ? 170d : 85d)));
                double remaining = continuation - (priorWeight * sharedCovered + covered) / (count + priorWeight);
                double cost = Boundaries[i] / (intent == WorkspaceTimingIntent.Structural ? 180d : 400d) + Math.Max(0, remaining);
                if (cost < best) { best = cost; chosen = Boundaries[i]; }
            }
            return chosen;
        }
        int sharedWait = Wait(0);
        int wait = samples > 0 ? Wait(samples) : sharedWait;
        return new(intent, intent != WorkspaceTimingIntent.Navigation ? mouse?.Wait(wait) ?? wait : wait, Continuation(samples), Weight(samples), depth, sharedWait,
            mouse == null ? null : wait, mouse);
    }
}
