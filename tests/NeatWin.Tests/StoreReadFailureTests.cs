using System.Text.Json;
using NeatWin.App;
using NeatWin.Core;
using NeatWin.Reference;

namespace NeatWin.Tests;

public sealed class StoreReadFailureTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    // 允许替换但暂时禁止读取：旧实现仍可用默认值成功覆盖文件。
    private static FileStream BlockReads(string path) => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Delete);

    [Fact]
    public void ParameterHistorySurvivesRestartAndHonorsDisableAndClear()
    {
        var store = new IntentReferenceStore(_dir);
        var entry = new FitSample("ongoing", 101, 2, 4, Size: 2);
        store.SaveFit(new(2, [entry]));
        var next = new IntentReferenceStore(_dir);
        Assert.Equal(entry, Assert.Single(next.ReadFit()!.Samples));
        next.SetEnabled(false);
        Assert.Null(next.ReadFit());
        next.SaveFit(new(2, []));
        next.SetEnabled(true);
        Assert.Equal(entry, Assert.Single(next.ReadFit()!.Samples));
        next.Clear();
        Assert.Null(next.ReadFit());
        Assert.False(File.Exists(Path.Combine(_dir, "parameter-fit.json")));
    }

    [Fact]
    public void SettingsWriteSkipsUnreadableFileAndRetriesAfterUnlock()
    {
        var path = Path.Combine(_dir, "settings.json");
        const string original = """{"RescueOffscreenWindows":false,"RecordingEnabled":true}""";
        File.WriteAllText(path, original);
        var store = new SettingsStore(path);
        using (BlockReads(path)) store.VisualSampling = true;
        Assert.Equal(original, File.ReadAllText(path));
        store.VisualSampling = true;
        Assert.True(store.VisualSampling);
        Assert.True(store.RecordingEnabled);
        Assert.True(store.LoadTidyOptions().RescueOffscreenWindows);
        using var persisted = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        Assert.False(persisted.RootElement.GetProperty("RescueOffscreenWindows").GetBoolean());
    }

    [Fact]
    public void LayoutSettingsCanBeSavedWhileCompatibleReadersHoldPreviousVersions()
    {
        var path = Path.Combine(_dir, "布局设置.json");
        const string original = """{"SmartStrength":1,"RecordingEnabled":true}""";
        File.WriteAllText(path, original);
        var store = new SettingsStore(path);

        using var previous = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        Assert.True(store.SaveLayoutOptions(new(SmartStrength: SmartTidyStrength.Assertive), new()));

        using var intermediate = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        Assert.True(store.SaveLayoutOptions(new(SmartStrength: SmartTidyStrength.Gentle), new()));

        Assert.Equal(original, previous.ReadToEnd());
        using var snapshot = JsonDocument.Parse(intermediate.ReadToEnd());
        Assert.Equal((int)SmartTidyStrength.Assertive, snapshot.RootElement.GetProperty("SmartStrength").GetInt32());
        var reloaded = new SettingsStore(path);
        Assert.Equal(SmartTidyStrength.Gentle, reloaded.LoadTidyOptions().SmartStrength);
        Assert.True(reloaded.RecordingEnabled);
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void FailedHistoryReadIsNotCachedOrUsedAsWriteBaseline()
    {
        var store = new PlacementHistoryStore(_dir);
        var first = new LayoutHabit(DateTimeOffset.UtcNow, "display", "old", null, .25, .4, 0, -1, false);
        var next = first with { App = "new" };
        string original = JsonSerializer.Serialize(new[] { first });
        var path = Path.Combine(_dir, "placement-v1.json");
        File.WriteAllText(path, original);
        using (BlockReads(path))
        {
            Assert.Empty(store.Read());
            store.Learn(next);
        }
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(first, Assert.Single(store.Read()));
        store.Learn(next);
        Assert.Equal(new[] { "old", "new" }, new PlacementHistoryStore(_dir).Read().Select(s => s.App));
    }

    [Fact]
    public void FailedFeedbackReadIsNotCachedAsEmptyRatingsOrFlushedAsEmptyHistory()
    {
        var store = new PlacementHistoryStore(_dir);
        var first = new SolverFeedback("old", DateTimeOffset.UtcNow, "desktop", true,
            [new(0, "width", 100, 120, 2)], new() { ["a"] = 1, ["b"] = -1 });
        var next = first with { RequestId = "new" };
        string original = JsonSerializer.Serialize(new[] { first });
        var path = Path.Combine(_dir, PlacementHistoryStore.FeedbackFile);
        File.WriteAllText(path, original);
        using (BlockReads(path))
        {
            Assert.Empty(store.DurableFeedback());
            Assert.Empty(store.Ratings());
            store.LearnFeedback(next, durable: true);
            store.FlushFeedback();
        }
        Assert.Equal(original, File.ReadAllText(path));
        Assert.NotEmpty(store.Ratings());
        store.LearnFeedback(next, durable: true);
        store.FlushFeedback();
        Assert.Equal(new[] { "old", "new" }, new PlacementHistoryStore(_dir).DurableFeedback().Select(s => s.RequestId));
    }
}
