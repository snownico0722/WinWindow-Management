namespace NeatWin.Core;

internal enum WorkspaceTimingIntent { Structural, FocusTransfer, Navigation }

internal sealed record WorkspaceTimingProfile(double[][] Outcomes);
internal readonly record struct WorkspaceTimingDecision(WorkspaceTimingIntent Intent, int WaitMs,
    double ContinuationProbability, double PersonalWeight, int NavigationDepth, int SharedWaitMs,
    int? UnadjustedWaitMs = null, MousePhase? Mouse = null, double? RemainingRisk = null,
    double? RiskTolerance = null);
internal readonly record struct WorkspaceTimingSample(long Started, long Ended, WorkspaceTimingIntent Intent,
    long Window, string Outcome, int? GapMs, WorkspaceTimingDecision Prediction);
internal readonly record struct LayoutScheduleEvent(Guid Id, int Attempt, long Tick, long Started,
    string Stage, WorkspaceChangeCause Cause, long? Due = null, WorkspaceTimingDecision? Decision = null)
{
    internal long[]? ChangeEvents { get; init; }
    internal int OmittedChanges { get; init; }
    internal int PointerRetries { get; init; }
    internal RecordedReleaseTiming? ReleaseTiming { get; init; }
}

// 每个样本记录同一活动紧接着发生的动作，或完整观察后没有续动作。布置回声、菜单及按住期间的时间不参与拟合。
internal sealed class WorkspaceTiming
{
    internal const int HorizonMs = 800;
    private const int DelayStepMs = 16;
    private const int ContinuationBins = HorizonMs / DelayStepMs;
    private static readonly int[] LegacyUpperBounds = [16, 32, 64, 120, 200, 320, 500, 800];
    private readonly double[][] _outcomes = Enumerable.Range(0, Enum.GetValues<WorkspaceTimingIntent>().Length)
        .Select(_ => new double[ContinuationBins + 1]).ToArray();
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
            if (profile?.Outcomes is not { } rows || i >= rows.Length || rows[i] is not { } row) continue;
            bool legacy = row.Length == LegacyUpperBounds.Length + 1;
            if (!legacy && row.Length != _outcomes[i].Length) continue;
            for (int j = 0; j < row.Length; j++)
            {
                if (!double.IsFinite(row[j])) continue;
                // 旧桶没有精确间隔，保守地保留到桶上界。最后一格始终表示完整观察后无续接。
                int bin = j == row.Length - 1 ? ContinuationBins : legacy ? GapBin(LegacyUpperBounds[j]) : j;
                _outcomes[i][bin] = Math.Clamp(row[j], 0, 40);
            }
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
        int bin = gap is int elapsed ? GapBin(elapsed) : ContinuationBins;
        for (int i = 0; i < outcomes.Length; i++) outcomes[i] *= .97;
        outcomes[bin]++;
        Revision++;
    }

    private static int GapBin(int elapsed) => (elapsed - 1) / DelayStepMs;

    internal (int Depth, long Due) AssessNavigation(ForegroundHistory.NavigationState? navigation, long now, bool personalize)
    {
        if (navigation is not { Hops.Length: > 0, SettleUntil: > 0 } ||
            navigation.Hops[^1].AgeMilliseconds is < 0 or > HorizonMs) return default;
        int depth = navigation.Hops.Length;
        long latestVisit = now - navigation.Hops[^1].AgeMilliseconds;
        // 新一层开窗才能更新此时钟。历史期限只约束保护的上限，鼠标采样和窗口几何回声不续期。
        long due = Math.Min(navigation.SettleUntil, latestVisit + Predict(WorkspaceTimingIntent.Navigation, depth, personalize).WaitMs);
        return (depth, due);
    }

    internal WorkspaceTimingDecision Predict(WorkspaceTimingIntent intent, int depth, bool personalize, MousePhase? mouse = null)
    {
        var outcomes = _outcomes[(int)intent];
        double samples = personalize ? outcomes.Sum() : 0;
        double prior = intent switch
        {
            WorkspaceTimingIntent.Structural => .18,
            WorkspaceTimingIntent.FocusTransfer => .42,
            _ => Math.Min(.76, .49 + .065 * depth),
        };
        const double priorWeight = 8;
        // 已确认的导航更可能还有下一步，且需要留出辨认新窗口的时间。
        double timeScale = intent == WorkspaceTimingIntent.Navigation ? 120 : 85;
        double priorAtHorizon = Math.Exp(-HorizonMs / timeScale);
        // 独立结构变化优先让窗口可用。焦点移交和导航容许的剩余打断风险更低。
        // 两个数值是待会话校准的通用先验，不是固定等待或每类动作的下限。
        double riskTolerance = intent == WorkspaceTimingIntent.Structural ? .35 : .20;
        double decayPerStep = Math.Exp(-DelayStepMs / timeScale);
        double observedContinuation = samples > 0 ? samples - outcomes[^1] : 0;
        (int Wait, double Risk) Decide(double count, double remainingObserved)
        {
            // 选最早达到风险容忍度的采样点。续接整体推迟时，所选截止时间不会变早。
            double priorSurvival = 1;
            for (int i = 0; i < ContinuationBins; i++)
            {
                priorSurvival *= decayPerStep;
                if (count > 0) remainingObserved -= outcomes[i];
                double shared = prior * (priorSurvival - priorAtHorizon) / (1 - priorAtHorizon);
                double risk = (priorWeight * shared + remainingObserved) / (count + priorWeight);
                if (risk <= riskTolerance) return ((i + 1) * DelayStepMs, Math.Max(0, risk));
            }
            return (HorizonMs, 0);
        }

        var shared = Decide(0, 0);
        var personal = samples > 0 ? Decide(samples, observedContinuation) : shared;
        double continuation = (priorWeight * prior + observedContinuation) / (samples + priorWeight);
        return new(intent, personal.Wait, continuation, samples / (samples + priorWeight), depth, shared.Wait,
            mouse == null ? null : personal.Wait, mouse, personal.Risk, riskTolerance);
    }
}
