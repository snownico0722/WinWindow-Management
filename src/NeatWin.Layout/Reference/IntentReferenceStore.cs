using System.Text.Json;
using System.IO.Compression;
using NeatWin.Core;
using NeatWin.Recording;

namespace NeatWin.Reference;

public sealed class IntentReferenceStore
{
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NeatWin", "Recorder");
    private readonly string _directory;
    private readonly object _diagnosticFiles = new();
    private int _prunedLogs;
    private string TimingPath => Path.Combine(_directory, "workspace-timing.json");

    private string FitPath => Path.Combine(_directory, "parameter-fit.json");
    internal FitHistory? ReadFit()
    {
        if (!Enabled) return null;
        try { return ReadCandidate<FitHistory>(FitPath, LayoutRuleFile.Json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal void SaveFit(FitHistory history)
    {
        if (!Enabled) return;
        if (Placement.Writes is { } writes)
            writes.Submit(FitPath, () => WriteCandidate(FitPath, history, LayoutRuleFile.Json));
        else WriteCandidate(FitPath, history, LayoutRuleFile.Json);
    }

    internal WorkspaceTimingProfile? ReadTiming()
    {
        try { return ReadCandidate<WorkspaceTimingProfile>(TimingPath, LayoutRuleFile.Json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal void SaveTiming(WorkspaceTimingProfile profile)
    {
        lock (_diagnosticFiles) WriteCandidate(TimingPath, profile, LayoutRuleFile.Json);
    }
    internal string DirectoryPath => _directory;
    internal PlacementHistoryStore Placement { get; }
    internal LayoutRuleFile Rules { get; }
    private IntentReferenceDocument? _liveReference;
    private Task<IntentReferenceDocument?>? _preparedReference;

    // 实例只在整理线程读写。intent-reference 由自身学习生成，写盘完成前本轮结果已在内存中可见。
    // 用户可在外部编辑的 compiled-rules 仍按请求核对内容。
    internal void BeginSession()
    {
        Placement.UseBackgroundWrites();
        if (Enabled) _preparedReference = Task.Run(ReadProfile);
    }

    private IntentReferenceDocument? CurrentReference()
    {
        if (Placement.Writes == null) return ReadProfile();
        if (_liveReference != null) return _liveReference;
        // 录制目录临时不可读时不记作空历史，也不覆盖磁盘原件。后台还在读时直接取现场，不等任务。
        var prepared = _preparedReference;
        _preparedReference = null;
        return _liveReference = prepared is { IsCompletedSuccessfully: true, Result: { } document } ? document : ReadProfile();
    }

    internal IntentReferenceDocument ForLayout(bool enabled) =>
        enabled ? CurrentReference() ?? IntentReferenceDocument.Empty : IntentReferenceDocument.Empty;
    private string ProfilePath => Path.Combine(_directory, "intent-reference.json");
    private string DisabledPath => Path.Combine(_directory, "reference-disabled");
    public IntentReferenceStore(string? directory = null)
    {
        _directory = directory ?? DefaultDirectory;
        Placement = new(_directory);
        Rules = new(_directory);
    }
    public bool Enabled => !File.Exists(DisabledPath);

    public void SetEnabled(bool enabled)
    {
        Directory.CreateDirectory(_directory);
        if (enabled)
        {
            File.Delete(DisabledPath);
            if (Placement.Writes != null && _liveReference == null) _preparedReference ??= Task.Run(ReadProfile);
        }
        else File.WriteAllText(DisabledPath, "Reference disabled by user.");
    }

    public IntentReferenceDocument Read(bool respectEnabled = true)
    {
        if (respectEnabled && !Enabled) return IntentReferenceDocument.Empty;
        return ReadProfile() ?? IntentReferenceDocument.Empty;
    }

    private IntentReferenceDocument? ReadProfile()
    {
        try
        {
            using var stream = new FileStream(ProfilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 512 * 1024) return null;
            return IntentEvidence.Normalize(JsonSerializer.Deserialize<IntentReferenceDocument>(stream), DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return IntentReferenceDocument.Empty; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        { return null; }
    }

    // Recorder is the only profile writer. The main application is strictly a reader.
    public void Append(WindowAdjustmentObservation observation)
    {
        AppendAdjustment(observation);
        Placement.Learn(observation);
        LearnGeometry(observation);
    }

    internal void AppendAdjustment(WindowAdjustmentObservation observation)
    {
        Directory.CreateDirectory(_directory);
        var prefix = $"adjustments-{DateTime.UtcNow:yyyyMMdd}";
        var index = 0;
        string log;
        do { log = Path.Combine(_directory, $"{prefix}-{index++:D3}.jsonl"); }
        while (File.Exists(log) && new FileInfo(log).Length > 2 * 1024 * 1024 && index < 1000);
        using (var writer = new StreamWriter(new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.Read)))
            writer.WriteLine(JsonSerializer.Serialize(observation));
        CheckRotation(log);
    }

    internal void LearnGeometry(WindowAdjustmentObservation observation)
    {
        if (LayoutHabits.HasLinkedReversal(observation)) return;
        var sample = IntentEvidence.Extract(observation);
        var relation = IntentEvidence.ExtractRelation(observation);
        if (sample is not null || relation is not null)
        {
            if (CurrentReference() is not { } document) return;
            if (sample is not null) document = IntentEvidence.Add(document, sample, DateTimeOffset.UtcNow);
            if (relation is not null) document = IntentEvidence.AddRelation(document, relation, DateTimeOffset.UtcNow);
            if (Placement.Writes is { } writes)
            {
                _liveReference = document;
                writes.Submit(ProfilePath, () => SaveReference(document));
            }
            else SaveReference(document);
        }
    }

    private void SaveReference(IntentReferenceDocument document)
    {
        var temporary = ProfilePath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, document);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, ProfilePath, overwrite: true);
    }

    public void ExportReference(string destination) =>
        File.WriteAllText(destination, JsonSerializer.Serialize(ForLayout(enabled: true), new JsonSerializerOptions { WriteIndented = true }));

    private string BehaviorFitsPath => Path.Combine(_directory, "behavior-fit.json");

    internal WindowBehaviorProfile ReadBehaviorProfile()
    {
        try
        {
            var profile = ReadCandidate<WindowBehaviorProfile>(BehaviorFitsPath, LayoutRuleFile.Json, 512 * 1024);
            var fits = (profile.Fits ?? []).Where(pair => pair.Value is
                { Observations: >= 0 and <= 100, DelayMilliseconds: >= 1500 and <= 30_000, Reopens: >= 0 and <= 2 } &&
                (pair.Value.RecentDelays is not { } samples ||
                    samples.Length <= 8 && samples.All(d => d is >= 1500 and <= 30_000)))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            var rules = (profile.Candidates ?? []).Where(rule => rule is { IsLocal: true } && rule.IsValid())
                .DistinctBy(rule => rule.Id).Take(48).ToArray();
            var history = (profile.History ?? []).Where(p => p.Key.Length == 32 && p.Value is { Valid: true })
                .Take(WindowBehaviorDiscovery.HistoryLimit).ToDictionary(pair => pair.Key, pair => pair.Value);
            return new(fits, rules, history);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    internal void SaveBehaviorProfile(WindowBehaviorProfile profile) =>
        WriteCandidate(BehaviorFitsPath, profile, LayoutRuleFile.Json);

    internal WindowBehaviorRules ReadBehaviorRules()
    {
        try
        {
            var rules = ReadCandidate<WindowBehaviorRules>(Path.Combine(_directory, WindowBehaviorRules.FileName), WindowBehaviorRules.Json);
            if (rules.IsValid()) return rules;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new(Rules: []);
    }

    internal void ImportBehaviorRules(string source)
    {
        var rules = ReadCandidate<WindowBehaviorRules>(source, WindowBehaviorRules.Json);
        if (!rules.IsValid()) throw new JsonException("Invalid behavior rules.");
        WriteCandidate(Path.Combine(_directory, WindowBehaviorRules.FileName), rules, WindowBehaviorRules.Json);
    }

    internal void ExportBehaviorRules(string destination, WindowBehaviorRules rules)
    {
        if (!rules.IsValid()) throw new JsonException("Invalid behavior rules.");
        // 导出是副本，不能绕过导入路径改写运行时正在使用的规则。
        if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(destination),
            Path.GetFullPath(Path.Combine(_directory, WindowBehaviorRules.FileName))))
            throw new IOException(NeatWin.App.LayoutStrings.LayoutText.Get("ExportLiveRulesRejected"));
        WriteCandidate(destination, rules, WindowBehaviorRules.Json);
    }

    internal void ImportPlacementRules(string source)
    {
        var rules = ReadCandidate<CompiledLayoutRules>(source, LayoutRuleFile.Json);
        if (!rules.IsValid()) throw new JsonException("Invalid placement rules.");
        WriteCandidate(Path.Combine(_directory, LayoutRuleFile.Name), rules, LayoutRuleFile.Json);
    }

    private static T ReadCandidate<T>(string path, JsonSerializerOptions json, int limit = 65536) where T : class
    {
        using var stream = File.OpenRead(path);
        if (stream.Length <= 0 || stream.Length > limit) throw new JsonException("Invalid rules file size.");
        return JsonSerializer.Deserialize<T>(stream, json) ?? throw new JsonException("Empty rules file.");
    }

    private static void WriteCandidate<T>(string path, T value, JsonSerializerOptions json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        try
        {
            using (var stream = File.Create(temporary)) JsonSerializer.Serialize(stream, value, json);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public void Clear()
    {
        ClearRecords();
        ClearPersonalization(preserveIdentity: false);
    }

    internal void ClearRecords()
    {
        // 原始记录单独清理，不能误删本机画像、规则文件或配置。
        lock (_diagnosticFiles)
        {
            if (Directory.Exists(_directory))
                foreach (var path in LogFiles()) File.Delete(path);
            Interlocked.Exchange(ref _prunedLogs, 0);
        }
    }

    internal void ClearPersonalization(bool preserveIdentity = true)
    {
        // 等后台学习档案写入结束；保留日志、用户导入的规则、设置及开关状态。
        Placement.Clear(preserveIdentity);
        _preparedReference = null;
        if (Placement.Writes != null) _liveReference = IntentReferenceDocument.Empty;
        if (!Directory.Exists(_directory)) return;
        foreach (var path in new[] { ProfilePath, BehaviorFitsPath, TimingPath, FitPath })
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
    }

    public void ExportRecords(string destination) => ExportRecords(destination, null);

    internal void ExportRecords(string destination, object? diagnosticsCoverage)
    {
        if (Placement.Writes?.Flush() == false) throw new IOException("Could not save the latest layout history.");
        using var archive = ZipFile.Open(destination, ZipArchiveMode.Create);
        var copied = new List<string>();
        var vanished = new List<string>();
        if (Directory.Exists(_directory))
            foreach (var file in LogFiles())
            {
                try
                {
                    using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var output = archive.CreateEntry(Path.GetFileName(file)).Open();
                    input.CopyTo(output);
                    copied.Add(Path.GetFileName(file));
                }
                catch (FileNotFoundException) { vanished.Add(Path.GetFileName(file)); }
            }
        using (var guide = typeof(IntentReferenceStore).Assembly.GetManifestResourceStream("NeatWin.Layout.RecordingGuide")!)
        using (var output = archive.CreateEntry("layout-guide.md").Open())
            guide.CopyTo(output);
        using (var rules = archive.CreateEntry(LayoutRuleFile.Name).Open())
            JsonSerializer.Serialize(rules, Rules.Read(), LayoutRuleFile.Json);
        using (var rules = archive.CreateEntry(WindowBehaviorRules.FileName).Open())
            JsonSerializer.Serialize(rules, ReadBehaviorRules(), WindowBehaviorRules.Json);
        using (var skill = typeof(IntentReferenceStore).Assembly.GetManifestResourceStream("NeatWin.Layout.LearningSkill")!)
        using (var output = archive.CreateEntry("SKILL.md").Open())
            skill.CopyTo(output);
        using (var script = typeof(IntentReferenceStore).Assembly.GetManifestResourceStream("NeatWin.Layout.RecordingAnalysis")!)
        using (var output = archive.CreateEntry("analyze_recording.py").Open())
            script.CopyTo(output);
        using (var preferences = archive.CreateEntry("placement-v1.json").Open())
            JsonSerializer.Serialize(preferences, Placement.Read());
        using (var feedback = archive.CreateEntry(PlacementHistoryStore.FeedbackFile).Open())
            JsonSerializer.Serialize(feedback, Placement.DurableFeedback());
        using (var fit = archive.CreateEntry("behavior-fit.json").Open())
            JsonSerializer.Serialize(fit, ReadBehaviorProfile(), LayoutRuleFile.Json);
        if (ReadTiming() is { } timing)
            using (var profile = archive.CreateEntry("workspace-timing.json").Open())
                JsonSerializer.Serialize(profile, timing, LayoutRuleFile.Json);
        using (var coverage = archive.CreateEntry("layout-coverage.json").Open())
            JsonSerializer.Serialize(coverage, new { Version = 1, ExportedAt = DateTimeOffset.UtcNow, Diagnostics = diagnosticsCoverage,
                Files = copied.Order().ToArray(), VanishedDuringExport = vanished.ToArray(),
                PrunedDuringProcess = Volatile.Read(ref _prunedLogs) });
        using var writer = new StreamWriter(archive.CreateEntry("intent-reference.json").Open());
        writer.Write(JsonSerializer.Serialize(Read(respectEnabled: false)));
    }

    private IEnumerable<string> LogFiles() => new[] { "adjustments-*.jsonl", "workspace-*.jsonl", "plans-*.jsonl", "activity-*.jsonl", "behavior-*.jsonl", "gestures-*.jsonl", "focus-*.jsonl", "surfaces-*.jsonl", "interactions-*.jsonl", "pointer-stream-*.jsonl", "layout-lifecycle-*.jsonl" }
        .SelectMany(pattern => Directory.EnumerateFiles(_directory, pattern));

    internal void AppendActivity(ActivitySample sample, WorkspaceFrame? geometry, long geometryTick) =>
        AppendJson("activity", new { sample.Version, sample.Session, sample.Tick, sample.Frame.Time, sample.ObservedMilliseconds,
            GeometryTick = geometryTick, Frame = geometry, sample.Processes, sample.Windows, sample.Media, sample.InputIdleMilliseconds, sample.AudioTick, sample.DisplayRequired, sample.Usage, sample.CoUse, sample.FocusCoverage });
    internal void AppendFocusBoundary(string session, string reason, FocusCoverage coverage) =>
        AppendJson("focus", new { Version = 1, Session = session, Time = DateTimeOffset.UtcNow, Reason = reason, FocusCoverage = coverage });
    internal void AppendInteractions(string session, List<DesktopInteraction> events, int dropped) =>
        AppendJson("interactions", new { Version = 1, Session = session, Events = events, Dropped = dropped });
    internal void AppendPointerStrokes(string session, List<DesktopInteraction> events, int dropped) =>
        AppendJson("pointer-stream", new { Version = 1, Session = session, Events = events, Dropped = dropped });
    internal void AppendSurface(object row) => AppendJson("surfaces", row);
    internal void AppendGestures(GestureBatch batch) => AppendJson("gestures", batch);
    internal void AppendBehavior(WindowBehaviorFrame frame) => AppendJson("behavior", frame);
    public void AppendTransition(WorkspaceTransition observation) => AppendJson("workspace", observation);
    public void AppendPlan(LayoutRunObservation observation) => AppendJson("plans", observation);

    internal void AppendDiagnosticBatch(string prefix, IReadOnlyList<string> rows)
    {
        lock (_diagnosticFiles)
        {
            // 诊断与主线程的活动日志可能同轮轮换。追加句柄允许读取，同时禁止删除正在写入的段。
            Directory.CreateDirectory(_directory);
            var index = 0;
            string path;
            do { path = Path.Combine(_directory, $"{prefix}-{DateTime.UtcNow:yyyyMMdd}-{index++:D3}.jsonl"); }
            while (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024 && index < 1000);
            using (var writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)))
                foreach (string row in rows) writer.WriteLine(row);
            CheckRotation(path);
        }
    }

    private void AppendJson<T>(string prefix, T value)
    {
        Directory.CreateDirectory(_directory);
        var index = 0; string path;
        do { path = Path.Combine(_directory, $"{prefix}-{DateTime.UtcNow:yyyyMMdd}-{index++:D3}.jsonl"); }
        while (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024 && index < 1000);
        using (var writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)))
            writer.WriteLine(JsonSerializer.Serialize(value));
        CheckRotation(path);
    }

    private void CheckRotation(string path)
    {
        // 写入线程只在分段轮换时清理。定时维护仍处理长期未轮换的文件。
        if (new FileInfo(path).Length > 2 * 1024 * 1024) Prune();
    }

    public void Prune()
    {
        if (!Directory.Exists(_directory)) return;
        var files = LogFiles().Select(p => new FileInfo(p)).Where(f => f.Exists)
            .OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
        // 高频指针流单独轮换。游戏中的大量点击不能把用于长期学习的手势和决策提前挤掉。
        foreach (var group in files.GroupBy(f => f.Name.StartsWith("pointer-stream-", StringComparison.Ordinal) ? "pointer-stream" :
            f.Name.StartsWith("interactions-", StringComparison.Ordinal) ? "interactions" :
            f.Name.StartsWith("layout-lifecycle-", StringComparison.Ordinal) || f.Name.StartsWith("plans-", StringComparison.Ordinal)
                ? "layout-diagnostics" : "activity-and-learning"))
        {
            int segmentLimit = group.Key == "pointer-stream" ? 256 : 128;
            long byteLimit = (group.Key == "pointer-stream" ? 512L : 128L) * 1024 * 1024;
            long retainedBytes = 0;
            int count = 0;
            foreach (var file in group)
            {
                try
                {
                    retainedBytes += file.Length;
                    if (++count > segmentLimit || retainedBytes > byteLimit || file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30))
                    {
                        file.Delete();
                        Interlocked.Increment(ref _prunedLogs);
                    }
                }
                catch (IOException) { } // 另一个记录流可能正在写入或轮换此段。
            }
        }
    }
}
