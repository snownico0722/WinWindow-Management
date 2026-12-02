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

    internal SolverFeedback[] DurableFeedback() => ReadFeedback() ?? [];

    private SolverFeedback[]? ReadFeedback()
    {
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
        if (!_feedbackDirty) return;
        try
        {
            Directory.CreateDirectory(directory);
            using (var file = File.Create(FeedbackPath + ".tmp")) JsonSerializer.Serialize(file, _durableFeedback);
            File.Move(FeedbackPath + ".tmp", FeedbackPath, true);
            _feedbackDirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning($"Solver feedback deferred: {ex.Message}"); }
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
        Directory.CreateDirectory(directory);
        File.WriteAllText(HistoryPath + ".tmp", JsonSerializer.Serialize(next));
        File.Move(HistoryPath + ".tmp", HistoryPath, true);
        _samples = next;
    }

    internal void Clear()
    {
        _legacyKeys.Clear();
        _key = null; _samples = null; _durableFeedback = null; _ratings = null; _feedbackDirty = false; _sessionFeedback.Clear();
        if (!Directory.Exists(directory)) return;
        foreach (var p in new[] { HistoryPath, KeyPath, FeedbackPath }) { File.Delete(p); File.Delete(p + ".tmp"); }
    }
}
