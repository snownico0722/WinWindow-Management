using NeatWin.Core;
using NeatWin.Reference;
using System.Text.Json;

namespace NeatWin.Tests;

public sealed class IntentEvidenceTests
{
    private static readonly RectI Area = new(0, 0, 1920, 1080);
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static WindowAdjustmentObservation Observation => new(Now, "test-session", 1,
        new(160, 100, 600, 500), new(186, 100, 600, 500), Area, Area, 96, 500,
        [new(800, 100, 600, 500)], "stable");

    [Fact]
    public void NoActionIsNotPositiveEvidence()
    {
        var unchanged = Observation with { Start = Observation.End };
        Assert.Null(IntentEvidence.Extract(unchanged));
    }
    [Theory]
    [InlineData("unconfirmed")]
    [InlineData("superseded")]
    [InlineData("automation")]
    [InlineData("changed-after-release")]
    [InlineData("cross-monitor")]
    [InlineData("unavailable")]
    public void AmbiguousOrInterferedEndpointsAreNotTrainingLabels(string outcome) =>
        Assert.Null(IntentEvidence.Extract(Observation with { Outcome = outcome }));

    [Fact]
    public void DeliberateCompletedRelationProducesOnlyGeometryHint()
    {
        var sample = IntentEvidence.Extract(Observation);
        Assert.NotNull(sample);
        Assert.Equal(14, sample!.GapDip);
        Assert.True(sample.Horizontal);
    }
    [Fact]
    public void CrossMonitorGestureDoesNotPolluteWithinMonitorGap()
    {
        Assert.Null(IntentEvidence.Extract(Observation with { StartWorkArea = new RectI(-1920, 0, 1920, 1080) }));
    }
    [Fact]
    public void OneCorrectionHasZeroReferenceInfluence()
    {
        var sample = IntentEvidence.Extract(Observation)!;
        var hint = IntentEvidence.Resolve(new(1, [sample]), Area, 96, Now);
        Assert.Equal(0, hint.Confidence);
        Assert.Equal(0, hint.GapPixels);
    }
    [Fact]
    public void RepeatedMovesInOneBurstDoNotCreateConfidence()
    {
        var document = new IntentReferenceDocument(1, Enumerable.Range(0, 20)
            .Select(i => new IntentReferenceSample(Now.AddSeconds(-i), "standard", 32, true)).ToArray());
        Assert.Equal(0, IntentEvidence.Resolve(document, Area, 96, Now).Confidence);
    }
    [Fact]
    public void SameSessionSampleFloodIsDeduplicated()
    {
        var document = IntentReferenceDocument.Empty;
        for (var i = 0; i < 20; i++) document = IntentEvidence.Add(document,
            new(Now.AddSeconds(-i), "standard", 32, true), Now);
        Assert.Single(document.Samples);
    }
    [Fact]
    public void InfluenceIsBoundedEvenForManySamples()
    {
        var document = ManySamples(48);
        var hint = IntentEvidence.Resolve(document, Area, 96, Now);
        Assert.InRange(hint.Confidence, 0, 0.25);
        Assert.Equal(0, hint.GapPixels);
    }
    [Fact]
    public void AdjacentWindowsHaveZeroGapAtDifferentDpiAndAspectRatios()
    {
        var document = ManySamples(24);
        Assert.Equal(0, IntentEvidence.Resolve(document, new RectI(0, 0, 5120, 1440), 96, Now).GapPixels);
        Assert.Equal(0, IntentEvidence.Resolve(document, Area, 192, Now).GapPixels);
    }
    [Fact]
    public void OldFutureAndNonFiniteEvidenceIsIgnored()
    {
        var document = new IntentReferenceDocument(1,
            [new(Now.AddDays(-31), "standard", 8, true), new(Now.AddDays(1), "standard", 8, true), new(Now, "standard", double.NaN, true)]);
        Assert.Empty(IntentEvidence.Normalize(document, Now).Samples);
    }
    [Fact]
    public void UnsupportedSchemaCannotInfluenceLayout() =>
        Assert.Empty(IntentEvidence.Normalize(ManySamples(48) with { Version = 99 }, Now).Samples);

    [Fact]
    public void ReferenceStorageRoundTripsAndDisableDoesNotDeleteData()
    {
        WithStore((store, path) =>
        {
            store.Append(Observation);
            Assert.Single(store.Read().Samples);
            store.SetEnabled(false);
            Assert.Empty(store.Read().Samples);
            Assert.Single(store.Read(respectEnabled: false).Samples);
            store.SetEnabled(true);
            Assert.Single(store.Read().Samples);
            Assert.Single(Directory.GetFiles(path, "adjustments-*.jsonl"));
        });
    }
    [Fact]
    public void InMemoryLearningIsAvailableBeforeExportAndCannotReappearAfterClear()
    {
        WithStore((store, path) =>
        {
            store.BeginSession();
            store.Append(Observation);
            Assert.Single(store.ForLayout(enabled: true).Samples);
            Assert.Empty(store.ForLayout(enabled: false).Samples);
            Assert.True(store.Placement.Writes!.Flush());
            Assert.Single(new IntentReferenceStore(path).Read().Samples);
            store.Clear();
            Assert.Empty(store.ForLayout(enabled: true).Samples);
            Assert.Empty(new IntentReferenceStore(path).Read().Samples);
        });
    }

    [Fact]
    public void UnreadableReferenceIsNeitherCachedAsEmptyNorReplaced()
    {
        WithStore((store, path) =>
        {
            Directory.CreateDirectory(path);
            var file = Path.Combine(path, "intent-reference.json");
            File.WriteAllText(file, "{ partial");
            store.BeginSession();
            Assert.Empty(store.ForLayout(enabled: true).Samples);
            store.LearnGeometry(Observation);
            Assert.True(store.Placement.Writes!.Flush());
            Assert.Equal("{ partial", File.ReadAllText(file));
            File.WriteAllText(file, JsonSerializer.Serialize(ManySamples(8)));
            Assert.NotEmpty(store.ForLayout(enabled: true).Samples);
        });
    }

    [Fact]
    public void CorruptAndOversizeProfileFallBackWithoutCrashing()
    {
        WithStore((store, path) =>
        {
            File.WriteAllText(Path.Combine(path, "intent-reference.json"), "{ broken");
            Assert.Empty(store.Read().Samples);
            File.WriteAllText(Path.Combine(path, "intent-reference.json"), new string(' ', 600 * 1024));
            Assert.Empty(store.Read().Samples);
        });
    }
    [Fact]
    public void ClearOnlyRemovesRecorderData()
    {
        WithStore((store, path) =>
        {
            var unrelated = Path.Combine(path, "settings.json");
            File.WriteAllText(unrelated, "keep");
            store.Append(Observation);
            store.Clear();
            Assert.Equal("keep", File.ReadAllText(unrelated));
            Assert.Empty(store.Read().Samples);
            Assert.Empty(Directory.GetFiles(path, "adjustments-*.jsonl"));
        });
    }
    [Fact]
    public void ClearingRecordsAndPersonalizationHaveIndependentStorageBoundaries()
    {
        WithStore((store, path) =>
        {
            store.BeginSession();
            string? stableKey = store.Placement.Key("sample-app", create: true);
            Assert.NotNull(stableKey);
            store.Append(Observation);
            var learned = new WindowBehaviorRule("learned-test", "A → B", "a.exe", ["b.exe"]);
            var imported = new WindowBehaviorRule("manual-test", "B → C", "b.exe", ["c.exe"], WindowBehaviorAction.Close);
            store.SaveBehaviorProfile(new(new() { [learned.FitKey] = new(3, 2500) }, [learned]));
            var source = Path.Combine(path, "import.json");
            File.WriteAllText(source, JsonSerializer.Serialize(new WindowBehaviorRules(Rules: [imported]), WindowBehaviorRules.Json));
            store.ImportBehaviorRules(source);
            var configured = Path.Combine(path, "settings.json");
            File.WriteAllText(configured, "keep settings");
            var placement = Path.Combine(path, "compiled-rules.json");
            File.WriteAllText(placement, "keep explicitly imported placement rules");
            Assert.True(store.Placement.Writes!.Flush());
            Assert.Single(store.ForLayout(enabled: true).Samples);

            store.ClearRecords();
            Assert.Empty(Directory.GetFiles(path, "adjustments-*.jsonl"));
            Assert.Single(store.ForLayout(enabled: true).Samples);
            Assert.Single(new IntentReferenceStore(path).Read().Samples);
            Assert.Single(store.ReadBehaviorProfile().Candidates!);
            Assert.Equal(imported.Id, Assert.Single(store.ReadBehaviorRules().Rules!).Id);

            store.AppendAdjustment(Observation);
            string log = Assert.Single(Directory.GetFiles(path, "adjustments-*.jsonl"));
            string raw = File.ReadAllText(log);
            store.ClearPersonalization();
            Assert.True(store.Placement.Writes!.Flush());
            Assert.Empty(store.ForLayout(enabled: true).Samples);
            Assert.Empty(new IntentReferenceStore(path).Read().Samples);
            Assert.Null(store.ReadBehaviorProfile().Candidates);
            Assert.False(File.Exists(Path.Combine(path, "behavior-fit.json")));
            Assert.Equal(raw, File.ReadAllText(log));
            Assert.Equal(imported.Id, Assert.Single(store.ReadBehaviorRules().Rules!).Id);
            Assert.Equal(stableKey, new IntentReferenceStore(path).Placement.Key("sample-app", create: false));
            Assert.Equal("keep settings", File.ReadAllText(configured));
            Assert.Equal("keep explicitly imported placement rules", File.ReadAllText(placement));
        });
    }

    [Fact]
    public void SwitchingRuleExportIsPortableWithoutTransferringLocalExecutionPermission()
    {
        WithStore((store, path) =>
        {
            var imported = new WindowBehaviorRule("manual-existing", "Existing", "a.exe", ["b.exe"], WindowBehaviorAction.Close);
            var learned = new WindowBehaviorRule("learned-reliable", "Reliable", "c.exe", ["d.exe"]);
            var duplicate = imported with { Id = "learned-same" };
            var unsupported = learned with { Id = "learned-unsupported", SourceApp = "e.exe" };
            var paused = learned with { Id = "learned-paused", SourceApp = "f.exe" };
            var fit = new WindowBehaviorFit(4, 3100, RecentDelays: [3000, 3100, 3200], Published: true);
            var export = WindowBehaviorRules.PrepareExport([
                (imported, new WindowBehaviorFit(), true), (learned, fit, true), (duplicate, fit, true),
                (unsupported, fit, false), (paused, fit with { Reopens = 2 }, true)]);
            Assert.Equal(2, export.Skipped);
            Assert.Equal(2, export.Rules.Length);
            Assert.Equal(imported, export.Rules[0]);
            var portable = export.Rules[1];
            Assert.False(portable.IsLocal);
            Assert.NotEqual(learned.FitKey, portable.FitKey);
            Assert.Equal(2550, portable.DelayMilliseconds);
            Assert.Equal(learned.SourceApp, portable.SourceApp);
            Assert.Equal(learned.NextApps, portable.NextApps);
            Assert.True(new WindowBehaviorRules(Rules: export.Rules).IsValid());

            var file = Path.Combine(path, "portable.json");
            store.ExportBehaviorRules(file, new(Rules: export.Rules));
            store.ImportBehaviorRules(file);
            Assert.Equal(export.Rules.Select(r => r.FitKey), store.ReadBehaviorRules().Rules!.Select(r => r.FitKey));
            Assert.Throws<IOException>(() => store.ExportBehaviorRules(Path.Combine(path, "behavior-rules.json"), new(Rules: [])));
            Assert.Equal(2, store.ReadBehaviorRules().Rules!.Length);
        });
    }

    [Fact]
    public void SwitchingRuleExportDoesNotSilentlyTruncateLargerSelections()
    {
        var learned = Enumerable.Range(0, WindowBehaviorRules.MaxRules + 3).Select(i =>
            (new WindowBehaviorRule($"learned-{i}", $"Rule {i}", $"source{i}.exe", ["target.exe"]),
                new WindowBehaviorFit(3, 2500), true)).ToArray();
        var export = WindowBehaviorRules.PrepareExport(learned);
        Assert.Equal(learned.Length, export.Rules.Length);
        Assert.False(new WindowBehaviorRules(Rules: export.Rules).IsValid());
        Assert.True(new WindowBehaviorRules(Rules: export.Rules.Take(WindowBehaviorRules.MaxRules).ToArray()).IsValid());
    }

    [Fact]
    public void RecordedEventRetainsOriginalWindowIdentityAndClick()
    {
        var identity = new RawWindowIdentity("0x123", 42, "Sample", @"C:\Test\Sample.exe", null, "WindowClass", "笔记.md");
        var item = new DesktopInteraction("session", 1, 270, "right-up", 7, 42, identity.Handle,
            Point: new(13, 57), Identity: identity);
        WithStore((store, path) =>
        {
            store.AppendInteractions("session", [item], 0);
            var zip = Path.Combine(path, "interactions.zip");
            store.ExportRecords(zip);
            using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
            using var stream = archive.Entries.Single(e => e.Name.StartsWith("interactions-")).Open();
            using var row = JsonDocument.Parse(stream);
            Assert.Equal(item, row.RootElement.GetProperty("Events")[0].Deserialize<DesktopInteraction>());
        });
    }
    [Fact]
    public void OldLogsArePrunedWithoutNeedingAnotherGesture()
    {
        WithStore((store, path) =>
        {
            var old = Path.Combine(path, "adjustments-old.jsonl");
            File.WriteAllText(old, "{}");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-31));
            store.Prune();
            Assert.False(File.Exists(old));
        });
    }
    [Fact]
    public void RawExportIncludesObservationsAndReferenceButNotOtherSettings()
    {
        WithStore((store, path) =>
        {
            store.Append(Observation);
            File.WriteAllText(Path.Combine(path, "settings.json"), "not exported");
            var zip = Path.Combine(path, "export.zip");
            store.ExportRecords(zip);
            using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
            Assert.Contains(archive.Entries, e => e.Name.EndsWith(".jsonl", StringComparison.Ordinal));
            Assert.Contains(archive.Entries, e => e.Name == "intent-reference.json");
            Assert.Contains(archive.Entries, e => e.Name == "layout-guide.md");
            Assert.Contains(archive.Entries, e => e.Name == "compiled-rules.json");
            Assert.Contains(archive.Entries, e => e.Name == "placement-v1.json");
            Assert.DoesNotContain(archive.Entries, e => e.Name == "settings.json");
        });
    }

    private static IntentReferenceDocument ManySamples(double gap) => new(1,
        Enumerable.Range(1, 100).Select(i => new IntentReferenceSample(Now.AddMinutes(-i), "standard", gap, true)).ToArray());
    private static void WithStore(Action<IntentReferenceStore, string> test)
    {
        var path = Path.Combine(Path.GetTempPath(), "NeatWin.Tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try { test(new IntentReferenceStore(path), path); }
        finally { Directory.Delete(path, recursive: true); }
    }
}
