using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using NeatWin.Reference;

namespace NeatWin.Core;

/// <summary>
/// Unified headless replay engine shared by `WinWindow.exe --replay` and `tests/LayoutModel`.
/// Supports rule validation, behavior replay, paired static request replay, and stateful
/// multi-step session trajectory rollout (`--session-rollout`) that propagates candidate geometry
/// across consecutive workspace decisions when no external manual move intervened.
/// </summary>
internal static class LayoutReplayEngine
{
    public static int RunCli(string[] args, TextWriter? output = null)
    {
        output ??= Console.Out;
        try
        {
            if (args.Length == 0)
            {
                output.WriteLine("Usage: --replay [--validate <rules.json> | --behavior <zip> <behavior.json> [session] | --mouse-policy <legacy|shared|personal> <zip> [personal-rules.json] [session] | --session-rollout <zip> [rules.json] [session] [eval.json] | [--with-continuation|--without-continuation|--search-translations] <zip> [rules.json] [session] [eval.json]]");
                return 1;
            }
            if (args is ["--validate", var candidatePath])
            {
                var candidate = ReadRules(candidatePath)!;
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    candidate.Version,
                    Scenes = candidate.Scenes?.Select(r => r.Id),
                    SurfaceRules = candidate.SurfaceRules?.Select(r => r.Id),
                    Pairs = candidate.Pairs?.Length ?? 0,
                    RolePairs = candidate.RolePairs?.Length ?? 0,
                }));
                return 0;
            }
            if (args is ["--mouse-policy", var name, var mouseRecording, ..])
            {
                if (name is not ("legacy" or "shared" or "personal"))
                    throw new ArgumentException("Mouse policy must be legacy, shared, or personal.");
                var profile = name == "personal" ? ReadRules(args.ElementAtOrDefault(3))?.Mouse ??
                    throw new InvalidDataException("Personal mouse replay requires Version 8 or newer rules with a mouse profile.") : null;
                Replay(mouseRecording, null, args.ElementAtOrDefault(name == "personal" ? 4 : 3), null,
                    continuation: null, searchPositions: false, output: output, mousePolicy: name, mouseProfile: profile);
                return 0;
            }
            if (args is ["--behavior", var zip, var behaviorRules, ..])
            {
                BehaviorReplay.Run(zip, behaviorRules, args.ElementAtOrDefault(3), output);
                return 0;
            }
            if (args is ["--session-rollout", var rolloutZip, ..])
            {
                RunSessionRollout(rolloutZip, args.ElementAtOrDefault(2), args.ElementAtOrDefault(3), args.ElementAtOrDefault(4), output);
                return 0;
            }
            if (args is ["--search-translations", var searchRecording, ..])
            {
                Replay(searchRecording, args.ElementAtOrDefault(2), args.ElementAtOrDefault(3), args.ElementAtOrDefault(4),
                    continuation: null, searchPositions: true, output: output);
                return 0;
            }
            if (args is ["--with-continuation" or "--without-continuation", var recording, ..])
            {
                Replay(recording, args.ElementAtOrDefault(2), args.ElementAtOrDefault(3), args.ElementAtOrDefault(4),
                    continuation: args[0] == "--with-continuation", searchPositions: false, output: output);
                return 0;
            }
            Replay(args[0], args.ElementAtOrDefault(1), args.ElementAtOrDefault(2), args.ElementAtOrDefault(3), continuation: null, searchPositions: false, output: output);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static CompiledLayoutRules? ReadRules(string? path)
    {
        if (path == null) return null;
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 65536) throw new InvalidDataException("Invalid layout rule file size.");
        var rules = JsonSerializer.Deserialize<CompiledLayoutRules>(file, LayoutRuleFile.Json);
        return rules?.IsValid() == true ? rules : throw new InvalidDataException("Invalid layout rules.");
    }

    private static Dictionary<nint, int>? WindowIds(RecordedLayoutInput? input)
    {
        if (input?.WindowIds is not { } ids || ids.Length != input.Desktop.Length) return null;
        var mapping = new Dictionary<nint, int>();
        var assigned = new HashSet<int>();
        for (int i = 0; i < ids.Length; i++)
        {
            // 有缺失或重复时不猜对应关系。窗口顺序会因前台变化改变，不能直接与重建桌面按序配对。
            var handle = input.Desktop[i].Handle;
            if (handle == 0 || ids[i] <= 0 || !assigned.Add(ids[i]) || !mapping.TryAdd(handle, ids[i])) return null;
        }
        return mapping;
    }

    private static (WindowSnapshot window, string? AppKey)[] KeyedWindows(IReadOnlyList<WindowSnapshot> desktop,
        LayoutRunObservation run, CompiledLayoutRules rules, Dictionary<nint, int>? mapping)
    {
        var keys = run.Before.Windows.ToDictionary(w => (nint)w.Id, w => w.AppKey);
        if (mapping != null && run.Input?.Context?.AppKeys is { } archived)
            foreach (var (handle, id) in mapping)
                if (archived.TryGetValue(handle, out var alias) && alias != null &&
                    rules.MentionsAppKey(alias) && (keys.GetValueOrDefault(id) is not { } current || !rules.MentionsAppKey(current)))
                    keys[id] = alias;
        return desktop.Select(w => (w, keys.GetValueOrDefault(w.Handle))).ToArray();
    }

    // 换规则或沿会话推演时，桌面句柄已变成会话 ID。只移植与规则无关的请求时证据，
    // 不能把旧规则合并后的摆位、热区或已经确认的任务再带回来。
    private static TaskLayoutContext WithRecordedWindowEvidence(TaskLayoutContext context,
        TaskLayoutContext? recorded, Dictionary<nint, int>? mapping, IReadOnlyList<WindowSnapshot> desktop)
    {
        if (mapping == null || recorded == null) return context;
        context = context with { Profile = recorded.Profile, Calibration = recorded.Calibration,
            PreferReversibleVerticalFill = recorded.PreferReversibleVerticalFill };
        if (recorded.BehaviorHints == null && recorded.ReturnAnchors == null) return context;
        var visible = desktop.Select(w => w.Handle).ToHashSet();
        Dictionary<nint, T>? Bind<T>(IReadOnlyDictionary<nint, T>? evidence) where T : class
        {
            Dictionary<nint, T>? result = null;
            if (evidence != null)
                foreach (var (handle, value) in evidence)
                    if (value != null && mapping.TryGetValue(handle, out var id) && visible.Contains(id))
                        (result ??= [])[id] = value;
            return result;
        }

        var anchors = Bind(recorded.ReturnAnchors);
        if (recorded.LocalPlacementWindow != 0 && mapping.TryGetValue(recorded.LocalPlacementWindow, out var only) &&
            anchors?.GetValueOrDefault(only)?.Restore != null && context.Decision.Occasion == LayoutOccasion.Departure)
            context = context with { LocalPlacementWindow = only };
        return context with { BehaviorHints = Bind(recorded.BehaviorHints), ReturnAnchors = anchors };
    }

    private sealed record ReplayRuleBinding(string Field, int Index, nint[] Handles);
    private sealed record ReplayCorrection(int Id, DateTimeOffset Time, double? Position, double? Width, double? Height);

    private static TaskLayoutContext WithMousePolicy(TaskLayoutContext context, MouseHabitProfile? profile, bool legacy = false)
    {
        if (!context.IsWorkspaceObservation && !context.ExplicitArrange) return context;
        return context with
        {
            MouseProfile = profile,
            MousePhase = context.IsWorkspaceObservation && !legacy ? context.MouseFeatures?.Evaluate(profile) : null,
        };
    }

    private static void Replay(string path, string? rulesPath, string? sessionFilter, string? evaluationPath,
        bool? continuation, bool searchPositions, TextWriter output, string? mousePolicy = null, MouseHabitProfile? mouseProfile = null)
    {
        var overrideRules = ReadRules(rulesPath);
        var evaluation = ReadRules(evaluationPath);
        if (sessionFilter == "*") sessionFilter = null;
        using var archive = ZipFile.OpenRead(path);
        var snapshotRoles = new SnapshotRoles(archive);
        var edits = ReplayEffort.Read(archive, sessionFilter);
        var planEntries = archive.Entries.Where(e => e.Name == "layout-decisions.jsonl" ||
            e.Name.StartsWith("plans-") && e.Name.EndsWith(".jsonl")).ToArray();
        edits.ReadUndo(planEntries, sessionFilter);
        var seen = new HashSet<(string, string)>();
        var analyzer = new VisibilityAnalyzer();
        int correctedRuns = 0;
        double totalReleaseDistance = 0;
        int distanceSamples = 0;
        foreach (var entry in planEntries)
        {
            using var reader = new StreamReader(entry.Open());
            while (reader.ReadLine() is { } line)
            {
                var run = JsonSerializer.Deserialize<LayoutRunObservation>(line);
                // Only the before-frame and the evidence collected at request time feed the solver.
                // A snapshot may end before the last native request has been verified.
                if (run is not { Trigger: "explicit" or "automatic-gesture" or "automatic-workspace" or "automatic-opening" or "offline-activity-probe" } ||
                    (sessionFilter is not null && run.Session != sessionFilter) || !seen.Add((run.Session, run.RequestId))) continue;
                var frame = run.Before;
                // Fingerprint only request-time inputs shared by A/B. Later frames and
                // gestures label the observation and never enter this prediction.
                var inputFingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    run.Input == null ? (object)new { run.Before, run.Trigger, run.Signals, run.Strength, run.FullDesktop } : run.Input)));
                bool shellForeground = run.Trigger.StartsWith("automatic-", StringComparison.Ordinal) &&
                    WindowClassification.IsSystemSurface(frame.Windows.FirstOrDefault(w => w.Foreground)?.Identity?.ClassName);
                var areas = frame.Windows.Select(w => w.WorkArea).Distinct().ToArray();
                bool explicitRun = run.Trigger is "explicit" or "explicit-classic" or "explicit-tiling";
                bool localOpening = run.Trigger == "automatic-opening";
                if (localOpening && run.Signals is not { FirstPlacementWindow: > 0 }) continue;
                var mapping = WindowIds(run.Input);
                var exact = overrideRules == null && mapping != null && run.Input?.Context != null ? run.Input : null;
                int DisplayId(nint handle) => exact == null ? (int)handle : mapping!.GetValueOrDefault(handle);
                foreach (bool assumeResizable in exact == null ? new[] { true, false } : new[] { true })
                {
                    var desktop = exact?.Desktop ?? TaskSurfaces.ResolveLocalRoots(frame.Windows.OrderBy(w => w.ZOrder).Select(w => new WindowSnapshot(w.Id, w.Rect, w.Rect,
                        w.WorkArea, Array.IndexOf(areas, w.WorkArea) + 1, default, w.Resizable ?? (assumeResizable && w.Manageable),
                        w.Foreground, w.Manageable && !w.LocalSurface, w.ZOrder, w.Dpi, IsTopmost: w.Topmost,
                        SurfaceState: w.LocalSurface ? null : w.SurfaceState) { Owner = w.OwnerId }).ToArray());
                    var displays = areas.Select((a, i) => new TaskDisplay(i + 1, a,
                        frame.Displays?.FirstOrDefault(d => d.WorkArea == a)?.Bounds ?? a)).ToArray();
                    var focus = desktop.FirstOrDefault(w => w.IsForeground);
                    var ctx = new TaskLayoutContext(Displays: displays, ExplicitArrange: explicitRun, UseWorkingPairs: true,
                        PreferReversibleVerticalFill: true, Focus: new(focus?.Handle ?? 0, 0, 0));
                    ctx = (run.Signals?.ApplyToReplay(ctx, run.Version) ?? ctx) with
                    {
                        ShadowTime = frame.Time,
                        AllowGestureAssist = run.Trigger == "automatic-gesture", Diagnostics = new(TraceCandidateAxes: true),
                        DisableContinuation = run.Trigger == "offline-activity-probe" ||
                            (continuation.HasValue ? !continuation.Value : run.Version < LayoutRunObservation.ContinuationVersion),
                        // 活动快照探针只复用工作区求解，缺少运行时授权、注意力和触发置信度。
                        IsWorkspaceObservation = run.Trigger is "automatic-workspace" or "automatic-opening" or "offline-activity-probe",
                        LocalPlacementWindow = localOpening && run.Signals?.StandardWorkspace != true ? run.Signals!.FirstPlacementWindow : ctx.LocalPlacementWindow,
                    };
                    var activeRules = overrideRules ?? run.Rules ?? CompiledLayoutRules.Default;
                    var keyed = exact == null ? KeyedWindows(desktop, run, activeRules, mapping) : [];
                    var observedPair = ctx.GestureAnchor != 0 && ctx.AllowGestureAssist && ctx.GestureAnchor != ctx.Focus?.Main ? null : ctx.Focus;
                    List<ReplayRuleBinding>? bindings = evaluation != null && overrideRules != null ? [] : null;
                    var slotPrefs = activeRules.BindSlots(keyed, observedPair, ctx.InstanceUses,
                        bindings == null ? null : (slot, window) => bindings.Add(new("AppSlots", Array.IndexOf(activeRules.AppSlots!, slot), [window])));
                    var learned = ctx.Placement ?? [];
                    var mergedPrefs = CompiledLayoutRules.ApplySlots(learned, slotPrefs);
                    var ruleCells = activeRules.BindCellWeights(keyed, observedPair, ctx.InstanceUses);
                    var pairs = activeRules.Bind(keyed, ctx.WindowHints, ctx.Activities, observedPair, ctx.InstanceUses,
                        bindings == null ? null : (pair, first, second) => bindings.Add(new("Pairs", Array.IndexOf(activeRules.Pairs!, pair), [first, second])),
                        bindings == null ? null : (pair, first, second) => bindings.Add(new("RolePairs", Array.IndexOf(activeRules.RolePairs!, pair), [first, second])));
                    ctx = ctx with { AppKeys = keyed.ToDictionary(k => k.window.Handle, k => k.AppKey), Rules = activeRules,
                        RulePairs = pairs, Placement = mergedPrefs, InteractionCells = CompiledLayoutRules.MergeCellWeights(
                        ruleCells, ctx.InteractionCells) };
                    ctx = ctx with { WindowHints = snapshotRoles.Enrich(run.Session, run.RequestId, frame.Time, desktop, ctx) };
                    var fullDesktop = run.FullDesktop ?? explicitRun;
                    var workingSet = fullDesktop ? analyzer.SelectForManualArrange(desktop, true) : analyzer.SelectVisibleWorkingSet(desktop, includeStackAccess: true);
                    var replayRoute = explicitRun ? LayoutRoute.ManualAlgorithm : localOpening ? LayoutRoute.LocalOpening : LayoutRoute.Smart;
                    var replayOptions = run.Input?.Options ?? new(SmartStrength: run.Strength ?? SmartTidyStrength.Balanced);
                    if (exact != null)
                    {
                        ctx = exact.Context!.WithScoringHandoff() with { Diagnostics = new(TraceCandidateAxes: true),
                            DisableContinuation = continuation.HasValue ? !continuation.Value : exact.Context!.DisableContinuation };
                        displays = ctx.Displays ?? displays;
                        workingSet = exact.Visible();
                        replayRoute = exact.Route;
                    }
                    else ctx = WithRecordedWindowEvidence(ctx, run.Input?.Context, mapping, desktop);
                    // 三组共用同一份采集输入、几何与非鼠标规则，只替换鼠标策略。
                    if (mousePolicy != null || overrideRules != null)
                        ctx = WithMousePolicy(ctx, mousePolicy == null ? activeRules.Mouse : mouseProfile, mousePolicy == "legacy");
                    var plan = shellForeground ? new IntentLayoutPlan([], [], []) :
                        LayoutDispatch.Create(replayRoute, workingSet, replayOptions, run.Input?.Reference, desktop, ctx);
                    if (searchPositions && !shellForeground && !frame.Truncated && !localOpening && (explicitRun || run.Trigger == "automatic-workspace"))
                    {
                        var expanded = LayoutDispatch.Create(explicitRun ? LayoutRoute.ManualAlgorithm : LayoutRoute.Smart,
                            workingSet, replayOptions, run.Input?.Reference, desktop,
                            ctx with { SearchReplayPositions = true });
                        var standardWindows = TaskLayoutSession.Project(desktop, plan);
                        var expandedWindows = TaskLayoutSession.Project(desktop, expanded);
                        var screens = displays.Select(d => d.Bounds).ToArray();
                        RectI Reading(WindowSnapshot w, IReadOnlyList<WindowSnapshot> scene) =>
                            WindowExposure.Measure(w.VisualRect, screens, scene.Where(o => o.ZOrder < w.ZOrder)
                                .Select(o => o.VisualRect)).LargestFragment;
                        output.WriteLine(JsonSerializer.Serialize(new { ReplayTranslationSearch = true, run.Session, run.RequestId,
                            InputFingerprint = inputFingerprint, assumeResizable,
                            Candidates = expanded.Groups.Sum(g => g.Candidates.Count(c => c.Kind == "replay-translation")),
                            Changed = !standardWindows.Select(w => (w.VisualRect, w.ZOrder)).SequenceEqual(expandedWindows.Select(w => (w.VisualRect, w.ZOrder))),
                            Windows = standardWindows.Zip(expandedWindows, (a, b) => new { Id = DisplayId(a.Handle), Standard = a.VisualRect,
                                Expanded = b.VisualRect, StandardLayer = a.ZOrder, ExpandedLayer = b.ZOrder,
                                StandardReading = Reading(a, standardWindows), ExpandedReading = Reading(b, expandedWindows) }),
                            StandardContinuations = plan.Groups.Count(g => g.Portfolio?.Continuation != null),
                            ExpandedContinuations = expanded.Groups.Count(g => g.Portfolio?.Continuation != null),
                            Selected = expanded.Groups.Select(g => g.Selected) }));
                    }
                    var projected = TaskLayoutSession.Project(desktop, plan);
                    // 衡量 A/B 两个方案时使用完全相同的观察人群。评估规则只看决策前的状态，不参与生成任何候选。
                    var evaluator = evaluation == null || frame.Truncated ? null :
                        ActiveLayoutScene.Resolve(desktop, ctx with { Rules = evaluation }, includeDefaults: false);
                    bool? regionsPreserved = !frame.Truncated && ctx.WindowHints?.Any(h => h.ProtectedRegions is { Length: > 0 }) == true
                        ? IntentLayoutPlanner.DesktopRegionsPreserved(desktop, projected, ctx) : null;
                    double? horizontalDistance = null, verticalDistance = null;
                    List<ReplayCorrection>? observedCorrections = bindings == null ? null : [];
                    if (edits.Linked.TryGetValue((run.Session, run.RequestId), out var followups))
                    {
                        double horizontal = 0, vertical = 0;
                        int matched = 0;
                        foreach (var edit in followups)
                        {
                            if (edit.WorkArea.IsEmpty || projected.FirstOrDefault(w => DisplayId(w.Handle) == edit.WindowId) is not { } predicted)
                                continue;
                            var r = predicted.VisualRect;
                            horizontal += (Math.Abs(r.X + r.Width / 2d - edit.End.X - edit.End.Width / 2d) +
                                .5 * Math.Abs(r.Width - edit.End.Width)) / edit.WorkArea.Width;
                            vertical += (Math.Abs(r.Y + r.Height / 2d - edit.End.Y - edit.End.Height / 2d) +
                                .5 * Math.Abs(r.Height - edit.End.Height)) / edit.WorkArea.Height;
                            if (observedCorrections != null)
                            {
                                var edited = LayoutHabits.EditedAxes(edit);
                                observedCorrections.Add(new(edit.WindowId, edit.Time,
                                    edited.HasFlag(HabitAxes.Position) ? Math.Abs(r.X + r.Width / 2d - edit.End.X - edit.End.Width / 2d) / edit.WorkArea.Width : null,
                                    edited.HasFlag(HabitAxes.Width) ? Math.Abs(r.Width - edit.End.Width) / (double)edit.WorkArea.Width : null,
                                    edited.HasFlag(HabitAxes.Height) ? Math.Abs(r.Height - edit.End.Height) / (double)edit.WorkArea.Height : null));
                            }
                            matched++;
                        }
                        if (matched > 0)
                        {
                            horizontalDistance = Math.Round(horizontal / matched, 4);
                            verticalDistance = Math.Round(vertical / matched, 4);
                            if (assumeResizable) { correctedRuns++; totalReleaseDistance += horizontal; distanceSamples += matched; }
                        }
                    }
                    IEnumerable<string> AppliedRuleAxes(ReplayRuleBinding binding)
                    {
                        // 唯一的窗口匹配还不足以说明规则生效。已学到的更强偏好可以盖过导入轴。
                        PlacementPreference? Slot(nint handle) => slotPrefs.FirstOrDefault(p => p.Window == handle);
                        PlacementPreference? Prior(nint handle) => learned.FirstOrDefault(p => p.Window == handle);
                        var handle = binding.Handles[0];
                        if (binding.Field == "RolePairs")
                        {
                            yield return "Relation";
                            yield break;
                        }
                        if (binding.Field == "Pairs")
                        {
                            yield return "Relation";
                            var pair = activeRules.Pairs![binding.Index];
                            var second = binding.Handles[1];
                            if (pair.FirstWidthBand is { } first && Slot(handle) is { } wide &&
                                wide.Bands?.Width == first && wide.WidthConfidence > (Prior(handle)?.WidthConfidence ?? 0))
                                yield return "FirstWidth";
                            if (pair.SecondWidthBand is { } other && Slot(second) is { } narrow &&
                                narrow.Bands?.Width == other && narrow.WidthConfidence > (Prior(second)?.WidthConfidence ?? 0))
                                yield return "SecondWidth";
                            yield break;
                        }
                        var slot = activeRules.AppSlots![binding.Index];
                        if (slot.CellWeights != null && ruleCells?.ContainsKey(handle) == true)
                            yield return "Cells";
                        if (Slot(handle) is not { } bound) yield break;
                        var prior = Prior(handle);
                        if ((slot.Side != "either" || slot.CenterBand != null) &&
                            bound.PositionConfidence > (prior?.PositionConfidence ?? 0) && bound.Bands?.Center == slot.CenterBand)
                            yield return "Position";
                        if ((slot.Width.HasValue || slot.WidthBand != null) &&
                            bound.WidthConfidence > (prior?.WidthConfidence ?? 0) && bound.Bands?.Width == slot.WidthBand &&
                            (slot.WidthBand != null || bound.Width == slot.Width))
                            yield return "Width";
                        if ((slot.Height.HasValue || slot.HeightBand != null) &&
                            bound.HeightConfidence > (prior?.HeightConfidence ?? 0) && bound.Bands?.Height == slot.HeightBand &&
                            (slot.HeightBand != null || bound.Height == slot.Height))
                            yield return "Height";
                    }
                    // 用相同的历史热区评估两侧。诊断读取旧输入，导入的热区不能给自己当证据。
                    var empiricalVisibility = bindings == null || frame.Truncated ? null : run.Signals?.InteractionCells?
                        .Where(e => UserCellWeights.IsValid(e.Value))
                        .Select(e => (e.Key, e.Value, Window: projected.FirstOrDefault(w => DisplayId(w.Handle) == e.Key)))
                        .Where(e => e.Window != null).ToDictionary(e => e.Key, e =>
                        {
                            var window = e.Window!;
                            var blockers = projected.Where(o => o.ZOrder < window.ZOrder && !o.IsLocalTo(window)).Select(o => o.VisualRect);
                            return IntentLayoutPlanner.ScreenExposure(window.VisualRect, blockers, window.WorkArea, window.Dpi, e.Value).WeightedVisible;
                        });
                    output.WriteLine(JsonSerializer.Serialize(new { run.Session, run.RequestId, run.Trigger, assumeResizable, frame.Truncated,
                        BeforeTime = frame.Time, InputFingerprint = inputFingerprint, CapturedSolverInput = exact != null, SuspendedForShell = shellForeground,
                        BehaviorHintIds = ctx.BehaviorHints?.Keys.Select(DisplayId).Order(),
                        ReturnAnchorIds = ctx.ReturnAnchors?.Keys.Select(DisplayId).Order(),
                        MousePolicy = mousePolicy ?? "recorded", ctx.MousePhase, MouseProfileApplied = ctx.MouseProfile != null,
                        BarEvidence = run.Signals?.BrowserBars?.Decision ?? (run.Signals?.Video != null ? "legacy-bars-only" : null),
                        VerifiedTaskRepeat = run.Signals?.VerifiedTaskRepeat == true,
                        ProjectedWindows = desktop.Zip(projected, (before, after) =>
                            new { Id = DisplayId(before.Handle), Before = before.VisualRect, Rect = after.VisualRect }),
                        run.GestureTiming, run.ShadowReplay, ObservedReleaseDetails = edits.Releases.GetValueOrDefault((run.Session, run.RequestId))?
                            .OrderBy(g => g.Tick).Select(g => new { g.GestureId, g.WindowId, g.AutomationMarked, ElapsedMs = g.Prior!.ElapsedMs, g.Change }),
                        RecordedManualFollowups = followups?.Count,
                        RecordedLayerReturns = edits.LayerReturns.GetValueOrDefault((run.Session, run.RequestId))?.Count, RecordedUndoOfThisRequest =
                            edits.Undone.Contains((run.Session, run.RequestId)) ? true : (bool?)null,
                        RuleBindings = bindings?.Where(b => plan.Groups.Any(g => b.Handles.All(h => g.Handles.Contains(h))))
                            .Select(b => new { b.Field, b.Index, Windows = b.Handles.Select(DisplayId), Axes = AppliedRuleAxes(b) }),
                        ObservedCorrections = observedCorrections, EmpiricalVisibility = empiricalVisibility,
                        HorizontalReleaseDistance = horizontalDistance, VerticalReleaseDistance = verticalDistance, ProtectedRegionsPreserved = regionsPreserved,
                        Layers = plan.Layers.Select(l => l.FrontToBack.Select(w => DisplayId(w.Handle))),
                        SceneEffects = plan.Scene?.Effects(projected, DisplayId),
                        EvaluationEffects = evaluation == null || frame.Truncated ? null : evaluator?.Effects(projected, DisplayId) ?? [],
                        Roles = (ctx.WindowHints ?? []).Where(h => h.Role != WindowUseRole.Unknown || h.FloatingAffinity > 0 || h.TextFocus)
                            .Select(h => new { Id = DisplayId(h.Handle), Role = h.Role.ToString(), h.FloatingAffinity, h.TextFocus }),
                        Moves = plan.Moves.Select(m => new { Id = DisplayId(m.Window.Handle), Before = m.Window.VisualRect, After = m.TargetVisualRect }),
                        CandidateGroups = plan.Groups.Select(g => new { Ids = g.Handles.Select(DisplayId), g.Selected, g.AxisCoverage, Limits = g.Task?.Limits,
                            Relations = g.Task?.Relations, Objectives = g.Task?.Objectives, g.Portfolio,
                            HeldAxes = g.Candidates.Where(c => c.Held != null).Select(c => new { c.Held, c.Rejection }) }),
                        Selected = plan.Groups.Select(g => g.Selected) }));
                }
            }
        }
        output.WriteLine(JsonSerializer.Serialize(new { RecordedManualGestures = edits.Total,
            ObservedGestureStarts = edits.Starts, ObservedReleases = edits.Starts.HasValue ? edits.CompletedReleases : (int?)null,
            AutomationMarkedReleases = edits.Starts.HasValue ? edits.MarkedReleases : (int?)null,
            DroppedGestureEvents = edits.Starts.HasValue ? edits.DroppedEvents : (int?)null,
            RecordedLayerReturns = edits.LayerReturns.Values.Sum(returns => returns.Count),
            WithoutLinkedRequest = edits.Total.HasValue ? edits.Unlinked : (int?)null, ExplicitUndoRequests = edits.UndoCount, UndoWithKnownSource = edits.Undone.Count }));
        output.WriteLine($"Replayed {seen.Count} distinct requests ({correctedRuns} with post-arrange corrections, mean normalized horizontal release distance={(distanceSamples > 0 ? (totalReleaseDistance / distanceSamples).ToString("F4") : "n/a")}).");
    }

    private static WindowSnapshot ReplayWindow(ObservedWindow w, RectI rect, RectI[] areas) =>
        new(w.Id, rect, rect, w.WorkArea, Array.IndexOf(areas, w.WorkArea) + 1,
            default, w.Resizable ?? w.Manageable, w.Foreground, w.Manageable && !w.LocalSurface,
            w.ZOrder, w.Dpi, IsTopmost: w.Topmost, SurfaceState: w.LocalSurface ? null : w.SurfaceState)
            { Owner = w.OwnerId };

    // 反事实坐标可以向后传播，历史回执只能为同一份实际请求提供验证。
    private static bool SameSubmission(IntentLayoutPlan plan, LayoutRunObservation run) =>
        plan.Moves.Count == run.Targets.Length && plan.Layers.Count == run.Layers.Length &&
        plan.Moves.All(m => run.Targets.Any(t => t.Id == (int)m.Window.Handle && m.TargetVisualRect == t.Target)) &&
        plan.Layers.All(l => run.Layers.Any(order => l.FrontToBack.Select(w => (int)w.Handle).SequenceEqual(order)));

    private static void RunSessionRollout(string path, string? rulesPath, string? sessionFilter, string? evaluationPath, TextWriter? output = null)
    {
        output ??= Console.Out;
        var overrideRules = ReadRules(rulesPath);
        var evaluation = ReadRules(evaluationPath);
        if (sessionFilter == "*") sessionFilter = null;
        using var archive = ZipFile.OpenRead(path);
        var snapshotRoles = new SnapshotRoles(archive);
        var edits = ReplayEffort.Read(archive, sessionFilter);
        var planEntries = archive.Entries.Where(e => e.Name == "layout-decisions.jsonl" ||
            e.Name.StartsWith("plans-", StringComparison.Ordinal) && e.Name.EndsWith(".jsonl", StringComparison.Ordinal)).ToArray();
        edits.ReadUndo(planEntries, sessionFilter);

        var runs = new Dictionary<(string Session, string Request), LayoutRunObservation>();
        foreach (var entry in planEntries)
        {
            using var reader = new StreamReader(entry.Open());
            while (reader.ReadLine() is { } line)
            {
                var run = JsonSerializer.Deserialize<LayoutRunObservation>(line);
                if (run is not { Trigger: "explicit" or "automatic-gesture" or "automatic-workspace" or "automatic-opening" } ||
                    (sessionFilter is not null && run.Session != sessionFilter)) continue;
                var key = (run.Session, run.RequestId);
                if (!runs.TryAdd(key, run) && run.Actual != null && runs[key].Actual == null)
                    runs[key] = run; // 采用完整回执，保留 intervened、失败和最终层序等证据。
            }
        }

        var analyzer = new VisibilityAnalyzer();
        foreach (var sessionGroup in runs.Values.GroupBy(r => r.Session))
        {
            var ordered = sessionGroup.OrderBy(r => r.Before.Time).ToArray();
            var simRects = new Dictionary<int, (RectI Simulated, RectI Requested, RectI? Actual, DateTimeOffset? ReadAt, RectI WorkArea)>();
            var taskSession = new TaskLayoutSession();
            LayoutRunObservation? pending = null;
            int totalSteps = 0, settledSkips = 0, totalMoves = 0, propagatedWindows = 0;
            double totalDisplacement = 0;

            foreach (var run in ordered)
            {
                var frame = run.Before;
                // 同一轮回读之前的切窗，现场尚未确认，回放也不能提前跳过。
                if (pending?.Actual is { } actual && actual.Time <= frame.Time)
                {
                    var monitors = pending.Before.Windows.Select(w => w.WorkArea).Distinct().ToArray();
                    var observed = actual.Windows.OrderBy(w => w.ZOrder).Select(w => ReplayWindow(w, w.Rect, monitors)).ToArray();
                    taskSession.CompleteRequest(pending, TaskSurfaces.ResolveLocalRoots(observed));
                    pending = null;
                }
                if (run.Trigger == "automatic-gesture")
                {
                    pending = null;
                    taskSession.CancelVerification();
                    taskSession.InvalidateExactRepeat();
                    if (run.Signals is { GestureAnchor: > 0 } gesture) taskSession.Retire(gesture.GestureAnchor);
                }
                bool explicitRun = run.Trigger is "explicit" or "explicit-classic" or "explicit-tiling";
                bool localOpening = run.Trigger == "automatic-opening";
                if (localOpening && run.Signals is not { FirstPlacementWindow: > 0 }) continue;
                var areas = frame.Windows.Select(w => w.WorkArea).Distinct().ToArray();
                bool propagatedAny = false;

                var rawWindows = frame.Windows.OrderBy(w => w.ZOrder).Select(w =>
                {
                    var rect = w.Rect;
                    if (run.Trigger != "automatic-gesture" &&
                        simRects.TryGetValue(w.Id, out var prior) && prior.WorkArea == w.WorkArea &&
                        prior.Simulated != w.Rect && GesturePreview.Within(w.Rect,
                            prior.ReadAt <= frame.Time && prior.Actual is { } seen ? seen : prior.Requested, 4))
                    {
                        propagatedAny = true;
                        rect = prior.Simulated;
                        propagatedWindows++;
                    }
                    return ReplayWindow(w, rect, areas);
                }).ToArray();

                var desktop = TaskSurfaces.ResolveLocalRoots(rawWindows);
                var displays = areas.Select((a, i) => new TaskDisplay(i + 1, a,
                    frame.Displays?.FirstOrDefault(d => d.WorkArea == a)?.Bounds ?? a)).ToArray();
                var recorded = run.Input?.Context;
                var mapping = WindowIds(run.Input);
                var baseCtx = taskSession.Capture(desktop, recorded?.Profile ?? new(), displays, null, frame.Time, explicitRun) with
                {
                    UseWorkingPairs = recorded?.UseWorkingPairs ?? true,
                    PreferReversibleVerticalFill = recorded?.PreferReversibleVerticalFill ?? true,
                };
                var ctx = (run.Signals?.ApplyToReplay(baseCtx, run.Version) ?? baseCtx) with
                {
                    ShadowTime = frame.Time,
                    AllowGestureAssist = run.Trigger == "automatic-gesture",
                    Diagnostics = new(TraceCandidateAxes: true),
                    IsWorkspaceObservation = run.Trigger is "automatic-workspace" or "automatic-opening",
                    LocalPlacementWindow = localOpening && run.Signals?.StandardWorkspace != true ? run.Signals!.FirstPlacementWindow : baseCtx.LocalPlacementWindow,
                };
                var activeRules = overrideRules ?? run.Rules ?? CompiledLayoutRules.Default;
                var keyed = KeyedWindows(desktop, run, activeRules, mapping);
                var observedPair = ctx.GestureAnchor != 0 && ctx.AllowGestureAssist && ctx.GestureAnchor != ctx.Focus?.Main ? null : ctx.Focus;
                var slotPrefs = activeRules.BindSlots(keyed, observedPair, ctx.InstanceUses);
                var mergedPrefs = CompiledLayoutRules.ApplySlots(ctx.Placement ?? [], slotPrefs);
                ctx = ctx with
                {
                    AppKeys = keyed.ToDictionary(k => k.window.Handle, k => k.AppKey),
                    Rules = activeRules,
                    RulePairs = activeRules.Bind(keyed, ctx.WindowHints, ctx.Activities, observedPair, ctx.InstanceUses),
                    Placement = mergedPrefs,
                    InteractionCells = CompiledLayoutRules.MergeCellWeights(
                        activeRules.BindCellWeights(keyed, observedPair, ctx.InstanceUses), ctx.InteractionCells),
                    WindowHints = snapshotRoles.Enrich(run.Session, run.RequestId, frame.Time, desktop, ctx),
                };
                ctx = WithRecordedWindowEvidence(ctx, run.Input?.Context, mapping, desktop);
                if (overrideRules != null) ctx = WithMousePolicy(ctx, activeRules.Mouse);
                // 历史的已确认布局取决于旧求解器。只用回放会话内推演的状态确认重复。
                ctx = taskSession.PreserveVerifiedTask(desktop, ctx with
                    { VerifiedRepeat = baseCtx.VerifiedRepeat, VerifiedTaskRepeat = false });

                var fullDesktop = run.FullDesktop ?? explicitRun;
                var workingSet = fullDesktop ? analyzer.SelectForManualArrange(desktop, true) : analyzer.SelectVisibleWorkingSet(desktop, includeStackAccess: true);
                var replayRoute = explicitRun ? LayoutRoute.ManualAlgorithm : localOpening ? LayoutRoute.LocalOpening : LayoutRoute.Smart;
                var replayOptions = run.Input?.Options ?? new(SmartStrength: run.Strength ?? SmartTidyStrength.Balanced);
                bool shellForeground = run.Trigger.StartsWith("automatic-", StringComparison.Ordinal) &&
                    WindowClassification.IsSystemSurface(frame.Windows.FirstOrDefault(w => w.Foreground)?.Identity?.ClassName);

                var plan = shellForeground ? new IntentLayoutPlan([], [], []) :
                    LayoutDispatch.Create(replayRoute, workingSet, replayOptions, run.Input?.Reference, desktop, ctx);
                var projected = TaskLayoutSession.Project(desktop, plan);
                if (taskSession.Requested(desktop, plan, frame.Time, explicitRun, ctx))
                {
                    pending = run.Actual?.Time >= frame.Time && SameSubmission(plan, run) ? run : null;
                    taskSession.BindRequest(pending?.RequestId);
                }

                totalSteps++;
                // 已核对的任务仍可能按现场要求重算。只有规划器实际跳过搜索才计一次。
                bool settledSkip = plan.Groups.Any(g => g.Task is { ViewingModel: "search-skipped",
                    Limits: ["verified-exact-repeat" or "verified-task-repeat"] });
                if (settledSkip) settledSkips++;
                totalMoves += plan.Moves.Count;
                foreach (var move in plan.Moves)
                {
                    var wArea = move.Window.WorkArea;
                    if (!wArea.IsEmpty)
                    {
                        totalDisplacement += (Math.Abs(move.TargetVisualRect.X - move.Window.VisualRect.X) +
                            Math.Abs(move.TargetVisualRect.Width - move.Window.VisualRect.Width)) / (double)wArea.Width +
                            (Math.Abs(move.TargetVisualRect.Y - move.Window.VisualRect.Y) +
                            Math.Abs(move.TargetVisualRect.Height - move.Window.VisualRect.Height)) / (double)wArea.Height;
                    }
                }

                // 只有不同于历史命令的坐标才需要传播。两边同样没动时，以后续实测为准，
                // 不能在下一拍把用户的一像素调整覆盖成原位。回读到达之前只比较当时的命令。
                var histTargets = run.Targets.ToDictionary(t => t.Id, t => t.Target);
                var actualRects = run.Actual?.Windows.ToDictionary(w => w.Id, w => w.Rect);
                simRects.Clear();
                foreach (var simWin in projected)
                {
                    int winId = (int)simWin.Handle;
                    var origObs = frame.Windows.First(w => w.Id == winId);
                    var requested = histTargets.GetValueOrDefault(winId, origObs.Rect);
                    if (simWin.VisualRect == requested) continue;
                    RectI? measured = actualRects != null && actualRects.TryGetValue(winId, out var act) ? act : null;
                    simRects[winId] = (simWin.VisualRect, requested, measured, run.Actual?.Time, simWin.WorkArea);
                }

                var evaluator = evaluation == null || frame.Truncated ? null :
                    ActiveLayoutScene.Resolve(desktop, ctx with { Rules = evaluation }, includeDefaults: false);
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    SessionRollout = true,
                    run.Session,
                    run.RequestId,
                    run.Trigger,
                    BehaviorHintIds = ctx.BehaviorHints?.Keys.Select(h => (int)h).Order(),
                    ReturnAnchorIds = ctx.ReturnAnchors?.Keys.Select(h => (int)h).Order(),
                    PropagatedState = propagatedAny,
                    SettledSkip = settledSkip,
                    MovesCount = plan.Moves.Count,
                    Selected = plan.Groups.Select(g => g.Selected),
                    EvaluationEffects = evaluation == null || frame.Truncated ? null : evaluator?.Effects(projected, h => (int)h) ?? [],
                    RecordedManualFollowups = edits.Linked.GetValueOrDefault((run.Session, run.RequestId))?.Count,
                    RecordedLayerReturns = edits.LayerReturns.GetValueOrDefault((run.Session, run.RequestId))?.Count,
                }));
            }

            output.WriteLine(JsonSerializer.Serialize(new
            {
                SessionRolloutSummary = true,
                Session = sessionGroup.Key,
                TotalSteps = totalSteps,
                RecordedLayerReturns = edits.LayerReturns.Where(e => e.Key.Item1 == sessionGroup.Key).Sum(e => e.Value.Count),
                PropagatedWindowInstances = propagatedWindows,
                SettledSkipSteps = settledSkips,
                TotalMoves = totalMoves,
                MeanNormalizedDisplacement = totalSteps > 0 ? Math.Round(totalDisplacement / totalSteps, 4) : 0,
            }));
        }
    }
}
