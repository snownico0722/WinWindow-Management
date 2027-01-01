using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NeatWin.Core;

namespace NeatWin.Reference;

// Only the recorder that owns the directory mutex creates keys or updates examples.
internal sealed class PlacementHistoryStore(string directory)
{
    private string HistoryPath => Path.Combine(directory, "placement-v1.json");
    private string KeyPath => Path.Combine(directory, "identity.key");
    private byte[]? _key;
    private LayoutHabit[]? _samples;

    internal const string FeedbackFile = "solver-feedback-v1.json";
    private string FeedbackPath => Path.Combine(directory, FeedbackFile);
    private SolverFeedback[]? _durableFeedback;
    private readonly Queue<SolverFeedback> _sessionFeedback = new();
    private SolverRating[]? _ratings;
    private bool _feedbackDirty;

    private Task<PlacementHistoryStore?>? _warmup;
    internal LayoutProfileWrites? Writes { get; private set; }
    internal void UseBackgroundWrites() => Writes ??= new();

    // 后台只读副本预先解析和归一化样本，绝不在后台改活跃的字典或创建身份键。
    // 首次需要时只取已完成结果。若用户先操作，沿用原读法，不等后台任务。
    internal Task Warmup()
    {
        if (_samples != null && _durableFeedback != null) return Task.CompletedTask;
        return _warmup ??= Task.Run(() =>
        {
            try
            {
                var copy = new PlacementHistoryStore(directory);
                _ = copy.ReadHistory();
                _ = copy.Ratings();
                return copy;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Layout history warmup unavailable: {ex.Message}");
                return null;
            }
        });
    }

    private void TakeWarmup()
    {
        if (_warmup is not { IsCompletedSuccessfully: true } completed) return;
        _warmup = null;
        if (completed.Result is not { } ready) return;
        if (_samples == null && ready._samples != null)
        {
            _samples = ready._samples;
            foreach (var (app, keys) in ready._legacyKeys) _legacyKeys[app] = keys;
        }
        // 会话反馈或新近持久化的纠正比预热结果更新。即使预热晚到，也不可覆盖。
        if (_durableFeedback == null && ready._durableFeedback != null)
        {
            _durableFeedback = ready._durableFeedback;
            if (_sessionFeedback.Count == 0) _ratings = ready._ratings;
        }
    }

    internal SolverFeedback[] DurableFeedback() => ReadFeedback() ?? [];

    private SolverFeedback[]? ReadFeedback()
    {
        TakeWarmup();
        if (_durableFeedback != null) return _durableFeedback;
        try
        {
            using var stream = File.OpenRead(FeedbackPath);
            return _durableFeedback = JsonSerializer.Deserialize<SolverFeedback[]>(stream)?
                .Where(f => f is { RequestId.Length: > 0, Context.Length: > 0, Edits.Length: > 0, Votes.Count: > 1 })
                .DistinctBy(f => f.RequestId).TakeLast(1024).ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return _durableFeedback = []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    internal SolverRating[] Ratings()
    {
        if (_ratings != null) return _ratings;
        var durable = ReadFeedback();
        var ratings = SolverFeedbackSession.Ratings((durable ?? []).Concat(_sessionFeedback));
        if (durable != null) _ratings = ratings;
        return ratings;
    }
    internal void LearnFeedback(SolverFeedback sample, bool durable)
    {
        var previous = ReadFeedback();
        if (previous?.Any(f => f.RequestId == sample.RequestId) == true || _sessionFeedback.Any(f => f.RequestId == sample.RequestId)) return;
        if (durable)
        {
            if (previous == null) return; // 暂时读不到旧反馈，放弃本条，下一次仍会重读。
            _durableFeedback = previous.Append(sample).TakeLast(1024).ToArray();
            _feedbackDirty = true;
            if (Writes != null)
            {
                var next = _durableFeedback;
                Writes.Submit(FeedbackPath, () => Save(FeedbackPath, next));
                _feedbackDirty = false;
            }
        }
        else
        {
            // 暂停记录时仍可在本次会话适应，恢复记录不会把暂停期的样本补写到磁盘。
            _sessionFeedback.Enqueue(sample);
            if (_sessionFeedback.Count > 1024) _sessionFeedback.Dequeue();
        }
        _ratings = null;
    }

    internal void FlushFeedback()
    {
        Writes?.Flush();
        if (!_feedbackDirty) return;
        try { Save(FeedbackPath, _durableFeedback); _feedbackDirty = false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning($"Solver feedback deferred: {ex.Message}"); }
    }

    private static void Save<T>(string path, T contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var file = File.Create(path + ".tmp")) JsonSerializer.Serialize(file, contents);
        File.Move(path + ".tmp", path, true);
    }

    internal string? Key(string identity, bool create)
    {
        if (_key == null)
        {
            if (!File.Exists(KeyPath))
            {
                if (!create) return null;
                Directory.CreateDirectory(directory);
                var key = RandomNumberGenerator.GetBytes(32);
                File.WriteAllBytes(KeyPath + ".tmp", key);
                File.Move(KeyPath + ".tmp", KeyPath, true);
            }
            _key = File.ReadAllBytes(KeyPath);
        }
        if (_key.Length != 32) return null;
        // 同一安装需要跨会话认出同一应用。用本机密钥派生稳定标识，维持既有规则匹配；新样本同时保存可读身份。
        return Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(identity)))[..24];
    }

    private readonly Dictionary<string, HashSet<string>> _legacyKeys = new(StringComparer.OrdinalIgnoreCase);

    internal LayoutHabit[] Read() => ReadHistory() ?? [];

    internal IEnumerable<string> LegacyKeys(string canonical)
    {
        _ = ReadHistory();
        return _legacyKeys.TryGetValue(canonical, out var keys) ? keys : [];
    }

    private string? CanonicalKey(RawWindowIdentity? raw, string? former)
    {
        if (raw is not { ExecutablePath.Length: > 0, ClassName.Length: > 0 }) return former;
        string? canonical = Key(ExecutableIdentity.CanonicalIdentity(raw.ExecutablePath, raw.ClassName), create: false);
        if (canonical == null) return former;
        string? legacy = Key(ExecutableIdentity.LegacyIdentity(raw.ExecutablePath, raw.ClassName), create: false);
        if (legacy != null && !canonical.Equals(legacy, StringComparison.OrdinalIgnoreCase))
        {
            if (!_legacyKeys.TryGetValue(canonical, out var keys)) _legacyKeys[canonical] = keys = new(StringComparer.OrdinalIgnoreCase);
            keys.Add(legacy);
        }
        return canonical;
    }

    private LayoutHabit MigrateSampleIdentity(LayoutHabit sample) => sample with
    {
        App = CanonicalKey(sample.Identity, sample.App) ?? sample.App,
        Partner = sample.Partner == null ? null : CanonicalKey(sample.PartnerIdentity, sample.Partner),
    };

    private LayoutHabit[]? ReadHistory()
    {
        TakeWarmup();
        if (_samples != null) return _samples;
        try
        {
            // 原始标题和路径可使正常的 1024 个样本超过旧字节上限。按样本数限制历史。
            using var input = File.OpenRead(HistoryPath);
            return _samples = JsonSerializer.Deserialize<LayoutHabit[]>(input)?
                .Where(s => s != null && double.IsFinite(s.Center) && double.IsFinite(s.Width) &&
                    s.Center is >= 0 and <= 1 && s.Width is > 0 and <= 1 && s.RevealedCell is >= -1 and < 16)
                .TakeLast(1024).Select(MigrateSampleIdentity).ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return _samples = []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    internal void Learn(WindowAdjustmentObservation observation)
    {
        if (LayoutHabits.Observe(observation) is { } edit) Learn(edit);
    }

    internal void Learn(LayoutHabit edit)
    {
        if (ReadHistory() is not { } previous) return;
        var next = LayoutHabits.Add(previous, MigrateSampleIdentity(edit));
        if (Writes == null) Save(HistoryPath, next);
        else Writes.Submit(HistoryPath, () => Save(HistoryPath, next));
        _samples = next;
    }

    internal void Clear(bool preserveIdentity = false)
    {
        // 清空是一个明确边界。等只读句柄释放和旧写入完成，再清缓存和删文件。
        _warmup?.GetAwaiter().GetResult();
        _warmup = null;
        Writes?.Clear();
        _legacyKeys.Clear();
        if (!preserveIdentity) _key = null;
        _samples = null; _durableFeedback = null; _ratings = null; _feedbackDirty = false; _sessionFeedback.Clear();
        if (!Directory.Exists(directory)) return;
        foreach (var p in new[] { HistoryPath, FeedbackPath }) { File.Delete(p); File.Delete(p + ".tmp"); }
        // 本机密钥并非学习结果。保留导入的规则时必须保留身份映射，否则规则文件虽在却不再命中。
        if (!preserveIdentity) { File.Delete(KeyPath); File.Delete(KeyPath + ".tmp"); }
    }
}

// 仅用于可整体替换的三个学习档案，不合并手势日志。调用者先更新本轮内存视图，
// 后台按文件仅保留最新完整快照。实际写盘不持有队列锁，下一次松手不会排在文件操作之后。
internal sealed class LayoutProfileWrites
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Action> _pending = new();
    private readonly Dictionary<string, Action> _failed = new();
    private Task? _worker;

    internal void Submit(string path, Action save)
    {
        lock (_gate)
        {
            _failed.Remove(path);
            _pending[path] = save;
            _worker ??= Task.Run(Write);
        }
    }

    private void Write()
    {
        while (true)
        {
            KeyValuePair<string, Action> next;
            lock (_gate)
            {
                if (_pending.Count == 0) { _worker = null; return; }
                next = _pending.First();
                _pending.Remove(next.Key);
            }
            try { next.Value(); }
            catch (Exception ex)
            {
                lock (_gate)
                    if (!_pending.ContainsKey(next.Key)) _failed[next.Key] = next.Value;
                System.Diagnostics.Trace.TraceWarning($"Layout profile save deferred: {ex.Message}");
            }
        }
    }

    internal void Retry()
    {
        lock (_gate)
        {
            if (_failed.Count == 0) return;
            foreach (var (path, save) in _failed) _pending.TryAdd(path, save);
            _failed.Clear();
            _worker ??= Task.Run(Write);
        }
    }

    private void Drain()
    {
        Task? task;
        lock (_gate) task = _worker;
        task?.GetAwaiter().GetResult();
    }

    // 导出、退出或清除由唯一生产者发起，此时不会再有新提交。暂时失败只重试一轮。
    internal bool Flush()
    {
        Drain();
        Retry();
        Drain();
        lock (_gate) return _failed.Count == 0;
    }

    internal void Clear()
    {
        lock (_gate) _pending.Clear();
        Drain();
        lock (_gate) _failed.Clear();
    }
}
