using System.Text.Json;
using NeatWin.Core;
using NeatWin.Reference;

internal static class V3IntegrationChecks
{
    private static readonly RectI Area = new(0, 0, 1920, 1040);
    private const string MainKey = "AAAAAAAAAAAAAAAAAAAAAAAA";
    private const string PeerKey = "BBBBBBBBBBBBBBBBBBBBBBBB";
    private const string ReferenceKey = "CCCCCCCCCCCCCCCCCCCCCCCC";

    private static WindowSnapshot Window(int id, RectI bounds, bool front = false) =>
        new(id, bounds, bounds, Area, 1, default, true, front, true, id - 1, 96, (uint)id);

    internal static void Run(Action<bool, string> check)
    {
        var main = Window(1, new(0, 40, 1200, 880), true);
        var peer = Window(2, new(1200, 40, 520, 480));
        var reference = Window(3, new(1200, 540, 500, 440));
        WindowSnapshot[] desktop = [main, peer, reference];

        var desk = Guid.NewGuid();
        var secondDesk = Guid.NewGuid();
        var changes = new List<string>();
        var scheduler = new AutomaticLayoutScheduler
        {
            RecordChange = (_, change) => { changes.Add(change); return changes.Count; },
        };
        scheduler.Reset(AutomaticLayoutMode.AutoFullAssist, desktop, 100);
        scheduler.SwitchVirtualDesktop(desk, desktop, 100);
        scheduler.SwitchVirtualDesktop(secondDesk, [reference with { IsForeground = true }], 1200);
        scheduler.Observe([reference with { IsForeground = true }], 1800, false);
        scheduler.SwitchVirtualDesktop(Guid.Empty, [], 2200, shellCloakTransition: true);
        scheduler.Observe([], 2200, false, desktopFocused: true);
        scheduler.SwitchVirtualDesktop(desk, desktop, 3000);
        check(scheduler.Observe(desktop, 4000, false) == null && changes.Count == 0 && !scheduler.HasPending,
            "switching across populated and unidentified empty virtual desktops retains the original baseline");
        scheduler.SwitchVirtualDesktop(Guid.Empty, [], 4500, shellCloakTransition: true);
        scheduler.SwitchVirtualDesktop(desk, [main, peer], 5000);
        scheduler.Observe([main, peer], 5000, false);
        check(changes.Contains("removed"), "returning to a virtual desktop reports a real removal that happened while away");

        var history = new DesktopInteractionHistory();
        history.KeyboardInput(1, 1, 1000);
        bool singleIsQuiet = history.Read(desktop, 1050).Count == 0;
        history.KeyboardInput(1, 1, 1200);
        var reading = history.Read(desktop, 1300);
        var ctx = new TaskLayoutContext { IsWorkspaceObservation = true, ReadingInput = reading };
        check(singleIsQuiet && reading[1].KeyboardActivity > .5 && reading[1].CaretMotion == 0 && ctx.HoldsTextView(main) &&
              !ctx.HoldsTextView(main with { IsForeground = false }) && history.Read(desktop, 2700).Count == 0,
            "repeated non-pointer input protects only the foreground temporarily and leaves caret evidence untouched");

        var focusHistory = new ForegroundHistory();
        focusHistory.Visit(2, 2, 1000);
        focusHistory.ClipboardChanged(2, 2, 1200);
        focusHistory.Visit(1, 1, 1400);
        focusHistory.Interact(1, 1, 1500); // Wheel or focus activity.
        bool withoutClick = focusHistory.Resolve(desktop, 1550).Evidence != "possible-data-handoff";
        focusHistory.Interact(1, 1, 1575, click: true);
        withoutClick &= focusHistory.Resolve(desktop, 1590).Evidence != "possible-data-handoff";
        focusHistory.Interact(1, 1, 1600, click: true, clientHandoffClick: true);
        var clipboard = focusHistory.Resolve(desktop, 1700);
        focusHistory.CrossWindowGesture(3, 3, 1, 1, 1800);
        var drag = focusHistory.Resolve(desktop, 1900);
        check(withoutClick && clipboard is { Companion: 2, Evidence: "possible-data-handoff", IsConfirmedWorkingPair: false } &&
              drag is { Companion: 3, Evidence: "possible-data-handoff", IsConfirmedWorkingPair: false } &&
              focusHistory.Resolve([main, reference with { ProcessId = 44 }], 2000).Evidence != "possible-data-handoff",
            "first clipboard and drag handoffs are bounded hints that require valid window lifetimes");

        var weights = new double[16]; weights[15] = 1;
        var rules = new CompiledLayoutRules(8,
            Pairs: [new AppPairRule(MainKey, MainKey, "left", OnlyWhenPaired: true,
                FirstDisambiguator: "wide", SecondDisambiguator: "narrow")],
            AppSlots: [new(MainKey, "left", WidthBand: new(.58, .68), HeightBand: new(.80, .96),
                CellWeights: weights, Disambiguator: "wide")],
            Scenes: [new("references", "workspace", [MainKey], MinWindows: 3, MaxVisibleLoss: .08,
                Intent: "keep-in-view", ReferenceApps: [PeerKey, ReferenceKey])]);
        (WindowSnapshot, string?)[] twins = [(main, MainKey), (peer, MainKey)];
        var focus = new LayoutFocus(1, 2, 3);
        var bound = rules.BindSlots(twins, focus);
        check(rules.IsValid() && !(rules with { Version = 7 }).IsValid() &&
              bound is [{ Window: 1, Width: .625, Height: not null }] && rules.BindCellWeights(twins, focus)?[1][15] > .80 &&
              rules.Bind(twins, focus: focus).Length == 1 &&
              rules.Bind(twins, focus: clipboard).Length == 0 &&
              CompiledLayoutRules.Resolve(twins, MainKey, null, uses: null, disambiguator: "primary")?.Handle == 1 &&
              rules.BindSlots([(main, MainKey), (main with { Handle = 2 }, MainKey)], focus).Length == 0,
            "v8 bands preserve in-band geometry and bind confirmed pairs and heatmaps only to distinguishable twins");
        var sceneContext = ctx with { Focus = focus, Rules = rules,
            AppKeys = new Dictionary<nint, string?> { [1] = MainKey, [2] = PeerKey, [3] = ReferenceKey } };
        check(ActiveLayoutScene.Resolve(desktop, sceneContext, includeDefaults: false)?.References.Length == 2,
            "a v8 scene protects both independently identified background references");

        CheckIdentity(check);
    }

    private static void CheckIdentity(Action<bool, string> check)
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var oldExe = Path.Combine(directory, "app-1.2.3", "editor.exe");
            var newExe = Path.Combine(directory, "app-1.3.8", "editor.exe");
            var otherExe = Path.Combine(directory, "app-1.3.8", "helper.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(newExe)!);
            File.WriteAllText(newExe, "");
            File.WriteAllText(otherExe, "");
            var store = new PlacementHistoryStore(directory);
            var legacy = store.Key(ExecutableIdentity.LegacyIdentity(oldExe, "Editor"), create: true)!;
            var canonical = store.Key(ExecutableIdentity.CanonicalIdentity(newExe, "Editor"), create: false)!;
            var raw = new RawWindowIdentity("0xFF", 11, "Editor", oldExe, DateTime.UtcNow, "Editor", "Document");
            var sample = new LayoutHabit(DateTimeOffset.UtcNow, "1920x1040", legacy, null, .3, .6, 0, -1, true, Identity: raw);
            File.WriteAllText(Path.Combine(directory, "placement-v1.json"), JsonSerializer.Serialize(new[] { sample }));
            var reloaded = new PlacementHistoryStore(directory);
            check(legacy != canonical && reloaded.Read().Single().App == canonical && reloaded.LegacyKeys(canonical).Contains(legacy) &&
                  ExecutableIdentity.ResolveExistingExecutable(oldExe) == newExe &&
                  !ExecutableIdentity.PathsReferToSameApp(oldExe, otherExe) &&
                  !ExecutableIdentity.PathsReferToSameApp(@"C:\\WindowsApps\\App_1.0.0.0_x64__Publisher\\app.exe",
                      @"C:\\WindowsApps\\App_1.1.0.0_arm64__Publisher\\app.exe"),
                "updater identities retain aliases and resolve an existing executable within the same app and install root");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
