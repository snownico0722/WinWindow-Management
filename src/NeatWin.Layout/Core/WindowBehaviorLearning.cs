using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NeatWin.Core;

public enum WindowBehaviorAction { Minimize, Close }

public sealed record WindowBehaviorRule(string Id, string Name, string SourceApp,
    string[]? NextApps = null, WindowBehaviorAction Action = WindowBehaviorAction.Minimize,
    bool RequireNewProcess = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DelayMilliseconds = null)
{
    internal bool MatchesSource(string executable) =>
        StringComparer.OrdinalIgnoreCase.Equals(executable, SourceApp);

    internal bool MatchesTarget(string executable) =>
        !MatchesSource(executable) && (NextApps is not { Length: > 0 } ||
            NextApps.Contains(executable, StringComparer.OrdinalIgnoreCase));

    // Closing can end a task entirely, so a rule without timing evidence waits longer than minimization.
    internal int InitialDelay => DelayMilliseconds ?? (Action == WindowBehaviorAction.Close ? 4500 : 2000);

    internal bool IsLocal => Id?.StartsWith(WindowBehaviorRules.LearnedPrefix, StringComparison.Ordinal) == true;

    internal string FitKey => $"{Id}|{SourceApp}|{string.Join(',', NextApps ?? [])}|{Action}|{RequireNewProcess}".ToLowerInvariant();

    internal bool IsValid() =>
        Id is { Length: > 0 and <= 48 } && Id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
        Name is { Length: > 0 and <= 96 } && !Name.Any(char.IsControl) &&
        IsExecutable(SourceApp) && Enum.IsDefined(Action) && (DelayMilliseconds is null or >= 1500 and <= 30_000) &&
        (NextApps is null || NextApps is { Length: > 0 and <= 12 } &&
            NextApps.All(app => IsExecutable(app) && !MatchesSource(app))) &&
        (Action != WindowBehaviorAction.Close || NextApps is { Length: > 0 }) &&
        (!RequireNewProcess || NextApps is { Length: > 0 });

    private static bool IsExecutable(string? value) =>
        value is { Length: > 4 and <= 96 } && value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        !value.Any(char.IsControl) && value.IndexOfAny(['/', '\\', '|', ':', '*', '?', '"', '<', '>', ',']) < 0;
}

public sealed record WindowBehaviorRules(int Version = 1, WindowBehaviorRule[]? Rules = null)
{
    internal const string FileName = "behavior-rules.json";
    internal const string LearnedPrefix = "learned-";
    internal const int MaxRules = 32;

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<WindowBehaviorAction>(allowIntegerValues: false) },
    };

    internal bool IsValid() => Version == 1 && Rules is { Length: <= MaxRules } &&
        Rules.All(rule => rule is not null && rule.IsValid() &&
            !rule.Id.StartsWith(LearnedPrefix, StringComparison.OrdinalIgnoreCase)) &&
        Rules.Select(rule => rule.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Rules.Length;

    // 导出规则定义而非本机观察档案。仅可靠且未暂停的学习结果可以转换为需重新授权的导入规则。
    // 已导入的原始规则保留原样，学习产生的规则改用普通 ID，不能携带 learned- 标识或自动执行授权。
    internal static (WindowBehaviorRule[] Rules, int Skipped) PrepareExport(
        IEnumerable<(WindowBehaviorRule Rule, WindowBehaviorFit Fit, bool Supported)> entries)
    {
        var all = entries.ToArray();
        var rules = all.Where(e => !e.Rule.IsLocal).Select(e => e.Rule).ToList();
        var ids = rules.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static string Signature(WindowBehaviorRule rule) =>
            $"{rule.SourceApp}|{string.Join(',', (rule.NextApps ?? []).Order(StringComparer.OrdinalIgnoreCase))}|{rule.Action}|{rule.RequireNewProcess}";
        var semantics = rules.Select(Signature).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int skipped = 0;
        foreach (var (rule, fit, supported) in all.Where(e => e.Rule.IsLocal))
        {
            if (!supported || fit.Suppressed) { skipped++; continue; }
            if (!semantics.Add(Signature(rule))) continue;
            string basis = "export-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rule.FitKey)))[..16].ToLowerInvariant();
            string id = basis;
            for (int suffix = 2; !ids.Add(id); suffix++) id = $"{basis}-{suffix}";
            rules.Add(rule with { Id = id, DelayMilliseconds = fit.DelayFor(rule) });
        }
        // 单文件仍沿用导入格式的 32 条限制；更多规则由界面让用户选取，不能默默截断。
        return (rules.ToArray(), skipped);
    }
}

internal sealed record WindowBehaviorFit(int Observations = 0, int DelayMilliseconds = 2500, int Reopens = 0,
    int[]? RecentDelays = null, bool? Published = null)
{
    // 旧档已有的候选继续可见。是否执行要另查这次交接的分母。
    internal bool Visible => Published ?? Observations >= 3;

    internal WindowBehaviorFit ObserveDismissal(long elapsed)
    {
        int sample = (int)Math.Clamp(elapsed, 1500, 30_000);
        // Learn hesitation sooner than a single fast dismissal, which may be an outlier.
        int delay = Observations == 0 ? sample : sample > DelayMilliseconds
            ? (DelayMilliseconds + sample) / 2 : (DelayMilliseconds * 3 + sample) / 4;
        return new(Math.Min(Observations + 1, 100), delay, Math.Max(0, Reopens - 1),
            (RecentDelays ?? []).Append(sample).TakeLast(8).ToArray(), Published);
    }

    internal WindowBehaviorFit ObserveReopen() => this with { Reopens = Math.Min(Reopens + 1, 2) };

    internal bool Suppressed => Reopens >= 2;
    internal int DelayFor(WindowBehaviorRule rule)
    {
        int baseline = Observations >= 2 ? DelayMilliseconds : rule.InitialDelay;
        // 只对稳定的本机最小化提前一个采样周期。速度离散、刚有反例或关闭操作保留原时机。
        if (rule.IsLocal && rule.Action == WindowBehaviorAction.Minimize && Reopens == 0 &&
            RecentDelays is { Length: >= 3 } samples && samples.Max() - samples.Min() <= 1100)
            baseline = Math.Min(baseline, samples.Order().ElementAt(samples.Length / 2) - 550);
        return Math.Clamp(baseline + Reopens * Math.Max(1500, baseline / 2), 1500, 30_000);
    }
}

internal sealed record WindowBehaviorProfile(Dictionary<string, WindowBehaviorFit>? Fits = null,
    WindowBehaviorRule[]? Candidates = null, Dictionary<string, BehaviorHistory>? History = null);

internal sealed record DiscoveredBehavior(WindowBehaviorRule Rule, long DelayMilliseconds);

/// <summary>Only soft evidence for geometry. No window action or permission is encoded here.</summary>
public sealed record WindowBehaviorHint(double ExitSoon, double ReturnSoon, double SharedUse);

// 同一交接共用一个分母，保留最后 24 个可判断结果。关闭、最小化互为反例。
// k 是完整观察结束时仍在场，r 是返回，s 是在新窗停留后又切回。未知不占有效样本。
internal sealed record BehaviorHistory(string Recent = "", int Unknown = 0)
{
    internal bool Valid => Recent is { Length: <= 24 } && Recent.All(c => "mckrs".Contains(c)) && Unknown is >= 0 and <= 1000;
    internal BehaviorHistory Add(char outcome) => outcome == '?'
        ? this with { Unknown = Math.Min(1000, Unknown + 1) }
        : this with { Recent = (Recent.Length == 24 ? Recent[1..] : Recent) + outcome };

    internal bool Supports(WindowBehaviorAction action)
    {
        char match = action == WindowBehaviorAction.Close ? 'c' : 'm';
        int hits = Recent.AsSpan().Count(match);
        // 最近一次出现反向操作立即让步。关闭需要更一致的观察，且必须逐条授权。
        return hits >= 3 && Recent[^1] == match &&
            hits >= Recent.Length * (action == WindowBehaviorAction.Close ? .90 : .80);
    }

    internal WindowBehaviorFit FitLocal(WindowBehaviorFit before, WindowBehaviorAction action, long delay) =>
        before.ObserveDismissal(delay) with { Published = before.Visible || Supports(action) };

    internal WindowBehaviorHint? Hint()
    {
        int count = Recent.Length;
        if (count < 2) return null;
        // 只给多次出现的同方向证据加权，小样本向零收缩。临时瞥一眼不会增加共同阅读需求。
        double Strength(int hits) => hits >= 2 && hits * 2 > count ? hits / (count + 1d) : 0;
        double exit = Recent[^1] is 'c' or 'm' ? Strength(Recent.Count(c => c is 'c' or 'm')) : 0;
        double returns = Strength(Recent.Count(c => c is 'r' or 's'));
        double shared = Strength(Recent.Count(c => c == 's'));
        return exit + returns == 0 ? null : new(exit, returns, shared);
    }
}

internal sealed class WindowBehaviorDiscovery
{
    private sealed record Handoff(BehaviorWindow Source, BehaviorWindow Target, long Tick, bool Fresh, string Key, bool Direct);
    private sealed record Pending(Handoff Edge, WindowBehaviorAction Action, long Tick);
    private Handoff? _handoff, _chain;
    private readonly List<Pending> _pending = [];
    private BehaviorWindow? _foreground;
    private long _focusedAt, _focusedUtc;

    internal const int HistoryLimit = 128;
    internal Dictionary<string, BehaviorHistory> History { get; } = [];
    internal bool Changed { get; private set; }

    private static string Key(string source, string target, bool fresh, string? via = null,
        string? sourceClass = null, string? targetClass = null)
    {
        string input = JsonSerializer.Serialize(new[] { source, via, target, sourceClass, targetClass, fresh.ToString() });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input.ToLowerInvariant())))[..32];
    }

    internal static string? PatternKey(WindowBehaviorRule rule) =>
        rule.IsLocal && rule.NextApps is [var target] ? Key(rule.SourceApp, target, rule.RequireNewProcess) : null;

    internal BehaviorHistory? Evidence(WindowBehaviorRule rule) =>
        PatternKey(rule) is { } key ? History.GetValueOrDefault(key) : null;

    internal IEnumerable<(int Source, WindowBehaviorHint Hint)> Hints(int foreground)
    {
        foreach (var edge in new[] { _handoff, _chain })
            if (edge != null && edge.Target.Id == foreground && History.GetValueOrDefault(edge.Key)?.Hint() is { } hint)
                yield return (edge.Source.Id, hint);
    }

    private static bool SameApp(BehaviorWindow a, BehaviorWindow b) => StringComparer.OrdinalIgnoreCase.Equals(a.App, b.App);

    private Handoff Start(BehaviorWindow source, BehaviorWindow target, long tick, string? via = null)
    {
        bool fresh = target.ProcessStartedUtc >= _focusedUtc;
        bool same = SameApp(source, target);
        return new(source, target, tick, fresh, Key(source.App, target.App, fresh, via,
            same ? source.Class : null, same ? target.Class : null), via == null);
    }

    // 自动布局常赶在定时采样前。只查询上一帧已见过的两扇窗，不提前确认交接或改写序列。
    internal (int Source, WindowBehaviorHint Hint)? Preview(BehaviorWindow next, long tick, IEnumerable<BehaviorWindow> cached)
    {
        if (_foreground is not { Independent: true } old || !next.Independent || old.Id == next.Id ||
            tick - _focusedAt < 1000 || (!SameApp(old, next) && cached.Count(w => SameApp(old, w)) != 1))
            return null;
        var edge = Start(old, next, tick);
        return History.GetValueOrDefault(edge.Key)?.Hint() is { } hint ? (old.Id, hint) : null;
    }

    internal void Correct(WindowBehaviorRule rule)
    {
        if (PatternKey(rule) is { } key) Count(key, 'r');
    }

    private void Count(Handoff edge, char outcome) => Count(edge.Key, outcome);

    private void Count(string key, char outcome)
    {
        if (!History.TryGetValue(key, out var previous) && History.Count >= HistoryLimit)
            History.Remove(History.MinBy(p => p.Value.Recent.Length).Key);
        History[key] = (previous ?? new BehaviorHistory()).Add(outcome);
        Changed = true;
    }

    internal IReadOnlyList<DiscoveredBehavior> Observe(long tick, long utc, IReadOnlyList<BehaviorWindow> windows,
        IReadOnlyDictionary<int, BehaviorDeparture> departures, IReadOnlySet<int> automaticDepartures)
    {
        Changed = false;
        var foreground = windows.FirstOrDefault(window => window.Foreground);
        bool Present(BehaviorWindow w) => windows.Any(item => item.Id == w.Id && item.Independent);
        var learned = new List<DiscoveredBehavior>();
        foreach (var p in _pending.ToArray())
        {
            bool returned = windows.Any(w => w.Id == p.Edge.Source.Id ||
                (!SameApp(p.Edge.Source, p.Edge.Target) && SameApp(w, p.Edge.Source)));
            if (!returned && tick - p.Tick < 10_000) continue;
            _pending.Remove(p);
            if (returned) { Count(p.Edge, 'r'); continue; }
            Count(p.Edge, p.Action == WindowBehaviorAction.Close ? 'c' : 'm');
            // 同程序及跨两次切换的推断只影响几何。绝不把 A→B→C 扩大为 A→C 的退出许可。
            if (!p.Edge.Direct || SameApp(p.Edge.Source, p.Edge.Target)) continue;
            var rule = CreateRule(p.Edge, p.Action);
            if (rule.IsValid()) learned.Add(new(rule, p.Tick - p.Edge.Tick));
        }

        Handoff? Update(Handoff? edge)
        {
            if (edge == null) return null;
            if (foreground is not { Independent: true } || foreground.Id != edge.Target.Id)
            {
                Count(edge, foreground is { Independent: true } && foreground.Id == edge.Source.Id && Present(edge.Target)
                    ? tick - edge.Tick >= 1000 ? 's' : 'r' : '?');
                return null;
            }
            // 交接后短暂出现第二个源窗也会让离场归因失效。与执行路径一样，本次不再恢复。
            if (!SameApp(edge.Source, edge.Target) &&
                windows.Any(w => SameApp(w, edge.Source) && (w.Id != edge.Source.Id || !w.Independent)))
            {
                Count(edge, '?');
                return null;
            }
            if (Present(edge.Source))
            {
                if (tick - edge.Tick < 30_000) return edge;
                Count(edge, 'k');
            }
            else if (tick - edge.Tick <= 30_000 && !automaticDepartures.Contains(edge.Source.Id) &&
                departures.TryGetValue(edge.Source.Id, out var departure) && departure != BehaviorDeparture.Hidden)
                _pending.Add(new(edge, departure == BehaviorDeparture.Closed ? WindowBehaviorAction.Close : WindowBehaviorAction.Minimize, tick));
            else Count(edge, '?');
            return null;
        }

        // 先结算上一轮。切换当帧旧窗已经离开，可能只是下层露出，不能发明一次交接。
        var previous = _handoff;
        _chain = Update(_chain);
        _handoff = Update(_handoff);
        if (foreground?.Id != _foreground?.Id)
        {
            if (_foreground is { Independent: true } old && foreground is { Independent: true } next && Present(old))
            {
                if (tick - _focusedAt >= 1000 &&
                    (SameApp(old, next) || windows.Count(w => SameApp(old, w)) == 1))
                    _handoff = Start(old, next, tick);
                if (previous != null && previous.Target.Id == old.Id && previous.Source.Id != next.Id &&
                    tick - previous.Tick <= 10_000 && Present(previous.Source))
                    _chain = Start(previous.Source, next, tick, old.App);
            }
            _foreground = foreground;
            _focusedAt = tick;
            _focusedUtc = utc;
        }
        return learned;
    }

    private static WindowBehaviorRule CreateRule(Handoff handoff, WindowBehaviorAction action)
    {
        string source = handoff.Source.App, target = handoff.Target.App;
        string identity = $"{source}|{target}|{action}|{handoff.Fresh}".ToLowerInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16].ToLowerInvariant();
        string name = $"{Path.GetFileNameWithoutExtension(source)} → {Path.GetFileNameWithoutExtension(target)}";
        return new(WindowBehaviorRules.LearnedPrefix + hash, name.Length <= 96 ? name : name[..96],
            source, [target], action, handoff.Fresh);
    }

    internal void Reset()
    {
        _chain = _handoff = null;
        _pending.Clear();
        _foreground = null;
    }
}

internal sealed record WindowBehaviorEvent(int WindowId, string App, long ProcessStartedUtc, string Event, string Cause, string? Rule, string? Class = null, bool Independent = true);
internal sealed record WindowBehaviorFrame(string Session, long Tick, DateTimeOffset Time, WindowBehaviorEvent[] Events, int Segment = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? NavigationSources = null);

internal sealed record BehaviorWindow(int Id, string App, long ProcessStartedUtc, bool Foreground, string? Class = null, bool Independent = true);
internal enum BehaviorDeparture { Closed, Hidden, Minimized }

internal sealed record BehaviorUpdate(int? Dismiss = null, WindowBehaviorFit? Fit = null, int? Reopened = null);
internal sealed record BehaviorDecision(string Reason, int Source, int? Target, long? Due = null);

/// <summary>One visit to a helper and its following task. Uses only evidence available at the current tick.</summary>
internal sealed class WindowBehaviorSequence(WindowBehaviorRule rule)
{
    private const long VisitTimeout = 120_000;
    private BehaviorWindow? _source, _target;
    private long _visitStarted, _sourceTick, _sourceUtc, _targetTick, _foregroundSince, _actionTick;
    private bool _targetWasForeground, _autoDeparted;
    private int? _sourceForegroundId;
    private int? _autoWindow, _actionTarget, _blockedTarget;
    private long _blockedUntil;

    internal BehaviorDecision? Decision { get; private set; }

    internal bool IsAutomatic(int id) => _autoWindow == id;

    internal void SubmissionFailed(int id)
    {
        if (_autoWindow == id) _autoWindow = null;
    }

    internal BehaviorUpdate Observe(long tick, long utc, IReadOnlyList<BehaviorWindow> windows,
        IReadOnlyDictionary<int, BehaviorDeparture> departures, WindowBehaviorFit fit, bool learn, bool canAct, IReadOnlySet<int>? automaticDepartures = null,
        IReadOnlySet<int>? preservedSources = null)
    {
        Decision = null;
        var foreground = windows.FirstOrDefault(window => window.Foreground);
        var sourceForeground = foreground is not null && rule.MatchesSource(foreground.App);
        int? sourceId = sourceForeground ? foreground!.Id : null;
        bool enteredSource = sourceId.HasValue && _sourceForegroundId != sourceId;
        _sourceForegroundId = sourceId;

        if (_autoWindow is int actionWindow)
        {
            _autoDeparted |= departures.ContainsKey(actionWindow);
            if (_autoDeparted && sourceForeground && tick - _actionTick <= 30_000)
            {
                _autoWindow = null;
                _blockedTarget = _actionTarget;
                _blockedUntil = tick + VisitTimeout;
                return new(Fit: fit.ObserveReopen(), Reopened: actionWindow);
            }
            if (tick - _actionTick <= 30_000)
            {
                Decision = new("observing-departure", actionWindow, _actionTarget, _actionTick + 30_000);
                return new();
            }
            _autoWindow = null;
        }

        if (_source is not null && tick - _sourceTick > VisitTimeout) ClearVisit();
        if (enteredSource)
        {
            ClearVisit(); // Returning to the source starts a new visit and invalidates the old launch time.
            _source = foreground;
            _visitStarted = _sourceTick = tick;
            _sourceUtc = utc;
        }
        if (_source is null) return new();
        if (foreground is null || (_target != null && foreground.Id != _target.Id) ||
            (!sourceForeground && !rule.MatchesTarget(foreground.App)))
        {
            ClearVisit();
            return new();
        }
        if (sourceForeground && foreground!.Id == _source.Id && _target is null)
            _sourceTick = tick;

        // 本机只在独立窗之间学习。交接时有多个源实例，即使稍后只剩一扇也不再推断退出。
        if (rule.IsLocal && !sourceForeground && (!foreground.Independent || !_source.Independent ||
            windows.Any(w => rule.MatchesSource(w.App) && (w.Id != _source.Id || !w.Independent))))
        {
            ClearVisit();
            return new();
        }
        if (_target is null && !sourceForeground)
        {
            // 本机采样将已有进程与新进程分开，不能把旧进程学成的规则放宽到所有新进程。
            // 同一帧切换并离开也不能给导入规则贡献一个零延迟样本。
            bool fresh = foreground.ProcessStartedUtc >= _sourceUtc;
            if (tick - _visitStarted < 1000 || !windows.Any(w => w.Id == _source.Id) ||
                (rule.RequireNewProcess || rule.IsLocal) && fresh != rule.RequireNewProcess)
            {
                ClearVisit();
                return new();
            }
            _target = foreground;
            _targetTick = tick;
        }
        if (!windows.Any(window => window.Id == _source.Id))
        {
            var observed = departures.GetValueOrDefault(_source.Id);
            bool fitsAction = departures.ContainsKey(_source.Id) && (rule.Action == WindowBehaviorAction.Close
                ? observed == BehaviorDeparture.Closed
                : observed == BehaviorDeparture.Minimized);
            bool relevant = _target is not null && tick - _targetTick <= 30_000 && automaticDepartures?.Contains(_source.Id) != true;
            var learned = learn && fitsAction && relevant ? fit.ObserveDismissal(tick - _targetTick) : null;
            ClearVisit();
            return new(Fit: learned);
        }
        bool targetInFront = _target is not null && foreground?.Id == _target.Id;
        if (targetInFront && !_targetWasForeground) _foregroundSince = tick;
        _targetWasForeground = targetInFront;
        long due = _foregroundSince + fit.DelayFor(rule);
        string? reason = !targetInFront ? "awaiting-target" : !canAct ? "automation-not-authorized" :
            preservedSources?.Contains(_source.Id) == true ? "navigation-protected" : fit.Suppressed ? "reopen-suppressed" :
            _target?.Id == _blockedTarget && tick < _blockedUntil ? "reopen-cooldown" : tick < due ? "observing-target" :
            windows.Count(window => rule.MatchesSource(window.App)) != 1 ? "ambiguous-source" : null;
        Decision = new(reason ?? "ready", _source.Id, _target?.Id, reason == "observing-target" ? due : null);
        if (reason != null) return new();
        int dismiss = _source.Id;
        _actionTick = tick;
        _autoWindow = dismiss;
        _actionTarget = _target?.Id;
        _autoDeparted = false;
        ClearVisit();
        return new(Dismiss: dismiss);
    }

    internal void Reset()
    {
        ClearVisit();
        _autoWindow = null;
        _sourceForegroundId = null;
        _blockedTarget = null;
        _blockedUntil = 0;
    }

    private void ClearVisit()
    {
        _source = _target = null;
        _targetWasForeground = false;
    }
}
