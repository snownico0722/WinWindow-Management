using System.Text.Json.Serialization;

namespace NeatWin.Core;

// Match installed rule keys or behavioral roles so title changes do not break an existing preference.
// Version 8 adds [Low, High] tolerance bands, vertical height priors, 16-cell empirical user interaction
// weights/revealed cells, and pure behavioral/geometric twin-window disambiguators.
public sealed record AppPairRule(string FirstApp, string SecondApp, string FirstSide = "either",
    double? Overlap = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OnlyWhenPaired = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FirstWidth = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SecondWidth = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FirstUse = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SecondUse = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlacementBand? FirstWidthBand = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlacementBand? SecondWidthBand = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FirstHeight = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SecondHeight = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SecondRevealedCell = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FirstDisambiguator = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SecondDisambiguator = null)
{
    internal bool HasV8Fields => FirstWidthBand != null || SecondWidthBand != null ||
        FirstHeight != null || SecondHeight != null || SecondRevealedCell != null ||
        FirstDisambiguator != null || SecondDisambiguator != null;
}

public sealed record RolePairRule(string FirstRole, string SecondRole, string FirstSide = "left",
    double? Overlap = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OnlyWhenPaired = false);

public sealed record AppSlotRule(string App, string Side = "either", double? Width = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Use = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlacementBand? CenterBand = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlacementBand? WidthBand = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Height = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlacementBand? HeightBand = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RevealedCell = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? CellWeights = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Disambiguator = null)
{
    internal bool HasV8Fields => CenterBand != null || WidthBand != null || Height != null ||
        HeightBand != null || RevealedCell != null || CellWeights != null || Disambiguator != null;
}

public sealed record CompiledLayoutRules(int Version = 1, double MediaOverlap = .31, double AudioPeakThreshold = .02,
    double FragmentChangeThreshold = .08, AppPairRule[]? Pairs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RolePairRule[]? RolePairs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppSlotRule[]? AppSlots = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LayoutScene[]? Scenes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SurfaceRule[]? SurfaceRules = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MouseHabitProfile? Mouse = null)
{
    public static CompiledLayoutRules Default { get; } = new(Pairs: []);

    private static readonly HashSet<string> ValidRoles = new(StringComparer.Ordinal)
        { "game", "media", "passive", "foreground", "companion", "any" };

    internal bool IsValid()
    {
        static bool Key(string? key) => key is { Length: 24 } && key.All(char.IsAsciiHexDigit);
        static bool ValidWidthBand(PlacementBand? b) => b == null || b.IsValid && b.Low >= .18 && b.High <= .88;
        static bool ValidHeightBand(PlacementBand? b) => b == null || b.IsValid && b.Low >= .18 && b.High <= .98;
        static bool ValidCenterBand(PlacementBand? b) => b == null || b.IsValid && b.Low >= .08 && b.High <= .92;
        if (SurfaceRules != null && (Version < 4 || SurfaceRules.Length > 64 || SurfaceRules.Any(r => r == null || !r.IsValid()) ||
            SurfaceRules.Select(r => r.Id).Distinct().Count() != SurfaceRules.Length)) return false;
        if (Version is < 1 or > 9 || Mouse != null && (Version < 8 || !Mouse.IsValid()) ||
            Scenes != null && (Version < 4 || Scenes.Length > 64 ||
            Scenes.Any(s => s == null || !s.IsValid() || Version < 7 && s.HasSemanticFields || Version < 8 && s.HasV8Fields ||
                Version < 9 && s.WorkspaceEvent != null) ||
            Scenes.Select(s => s.Id).Distinct().Count() != Scenes.Length) || MediaOverlap is not (>= 0 and <= 1) ||
            AudioPeakThreshold is not (> 0 and <= 1) || FragmentChangeThreshold is not (> 0 and <= 1) ||
            Pairs?.Length > 64 || RolePairs?.Length > 32 || AppSlots?.Length > 64) return false;
        bool ValidUse(string? use) => use == null || Version >= 6 && IsInstanceUse(use);
        bool ValidDisambiguator(string? d) => d == null || Version >= 8 && IsDisambiguator(d);
        var seen = new HashSet<(string, string)>();
        foreach (var pair in Pairs ?? [])
        {
            if (pair is null || pair.OnlyWhenPaired && Version < 3 || !Key(pair.FirstApp) || !Key(pair.SecondApp) ||
                ((pair.FirstWidth != null || pair.SecondWidth != null) && Version < 5) ||
                (pair.HasV8Fields && Version < 8) ||
                pair.FirstWidth is not (null or >= .18 and <= .88) || pair.SecondWidth is not (null or >= .18 and <= .88) ||
                pair.FirstHeight is not (null or >= .18 and <= .98) || pair.SecondHeight is not (null or >= .18 and <= .98) ||
                !ValidWidthBand(pair.FirstWidthBand) || !ValidWidthBand(pair.SecondWidthBand) ||
                pair.SecondRevealedCell is not (null or >= 0 and < 16) ||
                !ValidDisambiguator(pair.FirstDisambiguator) || !ValidDisambiguator(pair.SecondDisambiguator) ||
                pair.FirstSide is not ("left" or "right" or "either") ||
                pair.Overlap is not (null or (>= 0 and <= 1))) return false;
            if (!ValidUse(pair.FirstUse) || !ValidUse(pair.SecondUse) ||
                string.Equals(pair.FirstApp, pair.SecondApp, StringComparison.OrdinalIgnoreCase) &&
                (pair.FirstUse == null || pair.SecondUse == null) &&
                (pair.FirstDisambiguator == null || pair.SecondDisambiguator == null)) return false;
            string a = $"{pair.FirstApp.ToUpperInvariant()}/{pair.FirstUse}/{pair.FirstDisambiguator}";
            string b = $"{pair.SecondApp.ToUpperInvariant()}/{pair.SecondUse}/{pair.SecondDisambiguator}";
            if (a == b || !seen.Add(string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a))) return false;
        }
        bool RoleAllowed(string? role) => role != null &&
            (ValidRoles.Contains(role) || Version >= 9 && role is "editing" or "reading");
        foreach (var rolePair in RolePairs ?? [])
        {
            if (rolePair is null || !RoleAllowed(rolePair.FirstRole) || !RoleAllowed(rolePair.SecondRole) ||
                rolePair.OnlyWhenPaired && (Version < 9 || rolePair.FirstRole == rolePair.SecondRole ||
                    rolePair.FirstSide == "either" && rolePair.Overlap == null) ||
                (rolePair.FirstRole == "any" && rolePair.SecondRole == "any") ||
                rolePair.FirstSide is not ("left" or "right" or "either") ||
                rolePair.Overlap is not (null or (>= 0 and <= 1))) return false;
        }
        var seenApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in AppSlots ?? [])
        {
            if (slot is null || !Key(slot.App) || (slot.HasV8Fields && Version < 8) ||
                slot.Side is not ("left" or "right" or "center" or "either") ||
                slot.Width is not (null or (>= .18 and <= .88)) ||
                slot.Height is not (null or >= .18 and <= .98) ||
                !ValidCenterBand(slot.CenterBand) || !ValidWidthBand(slot.WidthBand) || !ValidHeightBand(slot.HeightBand) ||
                slot.RevealedCell is not (null or >= 0 and < 16) ||
                (slot.CellWeights != null && !UserCellWeights.IsValid(slot.CellWeights)) ||
                !ValidUse(slot.Use) || !ValidDisambiguator(slot.Disambiguator) ||
                !seenApps.Add($"{slot.App}/{slot.Use}/{slot.Disambiguator}")) return false;
        }
        return true;
    }

    internal static bool IsInstanceUse(string? use) => use is "editing" or "reading" or "playback";

    // 纯行为与几何消歧：仅依据实测窗口宽窄分离、本次导航打开关系或当前主窗身份区分同应用双窗，绝不猜测软件内部语义。
    internal static bool IsDisambiguator(string? value) => value is "wide" or "narrow" or "opener" or "opened" or "primary";

    internal bool MentionsAppKey(string key) =>
        (AppSlots?.Any(s => string.Equals(s.App, key, StringComparison.OrdinalIgnoreCase)) == true) ||
        (Pairs?.Any(p => string.Equals(p.FirstApp, key, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.SecondApp, key, StringComparison.OrdinalIgnoreCase)) == true) ||
        (Scenes?.Any(s => (s.ForegroundApps?.Any(a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase)) == true) ||
            string.Equals(s.ReferenceApp, key, StringComparison.OrdinalIgnoreCase) ||
            (s.ReferenceApps?.Any(a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase)) == true)) == true) ||
        (SurfaceRules?.Any(s => string.Equals(s.HostApp, key, StringComparison.OrdinalIgnoreCase) || string.Equals(s.ChildApp, key, StringComparison.OrdinalIgnoreCase)) == true);

    internal static WindowSnapshot? Resolve(IEnumerable<(WindowSnapshot Window, string? Key)> members,
        string app, string? use, IReadOnlyDictionary<nint, string>? uses,
        string? disambiguator = null, LayoutFocus? focus = null)
    {
        var matched = new List<WindowSnapshot>();
        foreach (var member in members)
        {
            if (!string.Equals(member.Key, app, StringComparison.OrdinalIgnoreCase) ||
                use != null && uses?.GetValueOrDefault(member.Window.Handle) != use) continue;
            matched.Add(member.Window);
        }
        if (matched.Count == 0) return null;
        if (disambiguator == null) return matched.Count == 1 ? matched[0] : null;
        return disambiguator switch
        {
            "primary" => matched.Where(w => focus is { Main: not 0 } ? w.Handle == focus.Main : w.IsForeground)
                .Take(2).ToArray() is [var only] ? only : null,
            "opener" => focus?.Navigation is { Length: > 0 } nav &&
                matched.Where(w => nav.Any(h => h.Source == w.Handle) && nav[^1].Target != w.Handle).Take(2).ToArray() is [var src] ? src : null,
            "opened" => focus?.Navigation is { Length: > 0 } nav &&
                matched.Where(w => nav[^1].Target == w.Handle).Take(2).ToArray() is [var dst] ? dst : null,
            "wide" or "narrow" when matched.Count >= 2 => ResolveByWidthRegime(matched, disambiguator == "wide"),
            _ => null,
        };
    }

    private static WindowSnapshot? ResolveByWidthRegime(List<WindowSnapshot> matched, bool pickWide)
    {
        var ordered = (pickWide
            ? matched.OrderByDescending(w => w.VisualRect.Width / (double)Math.Max(1, w.WorkArea.Width))
            : matched.OrderBy(w => w.VisualRect.Width / (double)Math.Max(1, w.WorkArea.Width))).ToArray();
        double first = ordered[0].VisualRect.Width / (double)Math.Max(1, ordered[0].WorkArea.Width);
        double second = ordered[1].VisualRect.Width / (double)Math.Max(1, ordered[1].WorkArea.Width);
        return Math.Abs(first - second) >= 0.12 ? ordered[0] : null;
    }

    internal WorkingPairRule[] Bind(IEnumerable<(WindowSnapshot Window, string? Key)> entries,
        IReadOnlyList<TaskWindowHint>? hints = null, IReadOnlyDictionary<nint, string>? activities = null, LayoutFocus? focus = null,
        IReadOnlyDictionary<nint, string>? uses = null, Action<AppPairRule, nint, nint>? boundPair = null,
        Action<RolePairRule, nint, nint>? boundRole = null)
    {
        var matches = new List<WorkingPairRule>();
        var hintByHandle = (hints ?? []).ToDictionary(h => h.Handle);
        foreach (var screen in entries.Where(e => e.Window.IsManageable).GroupBy(e => e.Window.MonitorHandle))
        {
            var members = screen.ToArray();
            foreach (var pair in (Pairs ?? []).OrderByDescending(p =>
                (p.FirstUse != null ? 1 : 0) + (p.SecondUse != null ? 1 : 0) +
                (p.FirstDisambiguator != null ? 1 : 0) + (p.SecondDisambiguator != null ? 1 : 0)))
            {
                var first = Resolve(members, pair.FirstApp, pair.FirstUse, uses, pair.FirstDisambiguator, focus);
                var second = Resolve(members, pair.SecondApp, pair.SecondUse, uses, pair.SecondDisambiguator, focus);
                if (first == null || second == null || first.Handle == second.Handle ||
                    matches.Any(m => m.Matches(first.Handle, second.Handle))) continue;
                // 仅给定尺寸时不建立任务关系，也不借机分栏。尺寸的消费端单独匹配当前真实交接。
                bool sizeOnly = (pair.FirstWidth.HasValue || pair.SecondWidth.HasValue ||
                    pair.FirstWidthBand != null || pair.SecondWidthBand != null ||
                    pair.FirstHeight.HasValue || pair.SecondHeight.HasValue) &&
                    pair.FirstSide == "either" && pair.Overlap == null && pair.SecondRevealedCell == null;
                if (sizeOnly) continue;
                var bound = new WorkingPairRule(first.Handle, second.Handle, pair.FirstSide, pair.Overlap, pair.OnlyWhenPaired);
                // 两个应用同时存在只能识别窗口。条件规则只描述已被观察到的搭配，不从后台拉出搭档，也不拆开导航链。
                if (!pair.OnlyWhenPaired || focus is { IsConfirmedWorkingPair: true, Navigation: not { Length: > 0 } } &&
                    bound.Matches(focus.Main, focus.Companion))
                {
                    matches.Add(bound);
                    boundPair?.Invoke(pair, first.Handle, second.Handle);
                }
            }

            if (RolePairs is not { Length: > 0 }) continue;
            foreach (var roleRule in RolePairs)
            {
                // 迁移的是已确认搭档的排列习惯。角色相符不能让两个仅仅共存的窗口开始协作。
                bool conditional = roleRule.OnlyWhenPaired;
                if (conditional && (focus is not { IsConfirmedWorkingPair: true, Main: not 0, Companion: not 0 } ||
                    focus.Navigation is { Length: > 0 } || focus.NavigationAncestors is { Length: > 0 })) continue;
                bool Accept(string role, WindowSnapshot w) => (!conditional || !w.IsTopmost && w.Owner == 0) &&
                    ActivityHints.MatchesRole(role, w, hintByHandle.GetValueOrDefault(w.Handle),
                        activities?.GetValueOrDefault(w.Handle), Version >= 9 ? uses?.GetValueOrDefault(w.Handle) : null);
                var firstCandidates = members.Where(m => Accept(roleRule.FirstRole, m.Window)).ToArray();
                var secondCandidates = members.Where(m => Accept(roleRule.SecondRole, m.Window)).ToArray();
                if (firstCandidates.Length != 1) continue;
                var firstWin = firstCandidates[0].Window;
                var remainingSeconds = secondCandidates.Where(s => s.Window.Handle != firstWin.Handle).ToArray();
                if (remainingSeconds.Length != 1) continue;
                var secondWin = remainingSeconds[0].Window;
                // 历史的主动媒体规则保留缺省叠放深度。仅学到方向时不凭空增加叠放偏好。
                var rule = new WorkingPairRule(firstWin.Handle, secondWin.Handle, roleRule.FirstSide,
                    conditional ? roleRule.Overlap : roleRule.Overlap ?? MediaOverlap, conditional);
                if (conditional && (!rule.Matches(focus!.Main, focus.Companion) ||
                    !(focus.Main == firstWin.Handle ? firstWin : secondWin).IsForeground)) continue;
                if (matches.Any(m => m.Matches(firstWin.Handle, secondWin.Handle))) continue;
                matches.Add(rule);
                boundRole?.Invoke(roleRule, firstWin.Handle, secondWin.Handle);
            }
        }
        return matches.ToArray();
    }

    internal static PlacementPreference[] ApplySlots(PlacementPreference[] learned, PlacementPreference[] slots)
    {
        if (slots.Length == 0) return learned;
        var result = learned.ToDictionary(p => p.Window);
        foreach (var slot in slots)
        {
            if (!result.TryGetValue(slot.Window, out var prior)) { result[slot.Window] = slot; continue; }
            // A rule choosing only one dimension leaves evidence on the other dimensions available.
            var position = prior.PositionConfidence >= slot.PositionConfidence ? prior : slot;
            var size = prior.WidthConfidence >= slot.WidthConfidence ? prior : slot;
            var height = prior.HeightConfidence >= slot.HeightConfidence ? prior : slot;
            var region = slot.RegionConfidence > prior.RegionConfidence ? slot :
                (position.Partner == 0 || position.Partner == prior.Partner ? prior : position);
            result[slot.Window] = position with
            {
                Width = size.Width, PreferWidth = size.PreferWidth, Height = height.Height,
                Partner = position.Partner == 0 && (region.RegionConfidence > 0 || region.OverlapConfidence > 0) ? region.Partner : position.Partner,
                InnerOverlap = region.InnerOverlap,
                RevealedCell = region.RevealedCell,
                Confidence = Math.Max(region.OverlapConfidence, Math.Max(region.RegionConfidence, Math.Max(position.PositionConfidence, Math.Max(size.WidthConfidence, height.HeightConfidence)))),
                AxisConfidence = new(position.PositionConfidence, size.WidthConfidence, height.HeightConfidence, region.RegionConfidence, region.InnerOverlap.HasValue ? region.OverlapConfidence : null),
                Usage = prior.Usage,
                Bands = PlacementBands.From(position.Bands?.Center, size.Bands?.Width, height.Bands?.Height),
            };
        }
        return result.Values.ToArray();
    }

    internal PlacementPreference[] BindSlots(IEnumerable<(WindowSnapshot Window, string? Key)> entries, LayoutFocus? focus = null,
        IReadOnlyDictionary<nint, string>? uses = null, Action<AppSlotRule, nint>? boundSlot = null)
    {
        bool paired = focus is { Main: not 0, Companion: not 0, Navigation: not { Length: > 0 } } &&
            (focus.OpeningResidentLeft.HasValue || focus.IsConfirmedWorkingPair);
        bool hasPairDims = Pairs?.Any(p => p.FirstWidth.HasValue || p.SecondWidth.HasValue ||
            p.FirstWidthBand != null || p.SecondWidthBand != null ||
            p.FirstHeight.HasValue || p.SecondHeight.HasValue || p.SecondRevealedCell.HasValue) == true;
        if (AppSlots is not { Length: > 0 } && !(paired && hasPairDims)) return [];
        var list = new List<PlacementPreference>();
        foreach (var screen in entries.Where(e => e.Key != null && e.Window.IsManageable).GroupBy(e => e.Window.MonitorHandle))
        {
            var members = screen.ToArray();
            foreach (var slot in (AppSlots ?? []).OrderBy(s => (s.Use != null ? 1 : 0) + (s.Disambiguator != null ? 1 : 0)))
            {
                var w = Resolve(members, slot.App, slot.Use, uses, slot.Disambiguator, focus);
                if (w == null) continue;
                int existing = list.FindIndex(p => p.Window == w.Handle);
                var prior = existing < 0 ? null : list[existing];
                double currentWidthRatio = Math.Clamp(w.VisualRect.Width / (double)Math.Max(1, w.WorkArea.Width), .22, .80);
                double currentCenterRatio = Math.Clamp((w.VisualRect.X + w.VisualRect.Width / 2d - w.WorkArea.X) / Math.Max(1, w.WorkArea.Width), 0, 1);
                double currentHeightRatio = Math.Clamp(w.VisualRect.Height / (double)Math.Max(1, w.WorkArea.Height), .22, .98);

                bool hasWidth = slot.Width.HasValue || slot.WidthBand != null;
                double width = slot.WidthBand?.Nearest(currentWidthRatio, slot.Width ?? (slot.WidthBand.Low + slot.WidthBand.High) / 2d)
                    ?? slot.Width ?? prior?.Width ?? currentWidthRatio;

                bool hasCenter = slot.Side != "either" || slot.CenterBand != null;
                double defaultSideCenter = slot.Side switch
                {
                    "left" => Math.Clamp(width / 2d, .15, .45),
                    "right" => Math.Clamp(1 - width / 2d, .55, .85),
                    "center" => .50,
                    _ => prior?.Center ?? currentCenterRatio,
                };
                double center = slot.CenterBand?.Nearest(currentCenterRatio, slot.Side != "either" ? defaultSideCenter : (slot.CenterBand.Low + slot.CenterBand.High) / 2d)
                    ?? defaultSideCenter;

                bool hasHeight = slot.Height.HasValue || slot.HeightBand != null;
                double? height = hasHeight
                    ? (slot.HeightBand?.Nearest(currentHeightRatio, slot.Height ?? (slot.HeightBand.Low + slot.HeightBand.High) / 2d) ?? slot.Height)
                    : prior?.Height;

                double order = slot.Side switch { "left" => -1, "right" => 1, "center" => 0, _ => prior?.Order ?? 0 };
                int revealed = slot.RevealedCell ?? prior?.RevealedCell ?? -1;
                if (hasCenter || hasWidth || hasHeight || revealed >= 0 || slot.CellWeights != null)
                    boundSlot?.Invoke(slot, w.Handle);
                if (hasCenter || hasWidth || hasHeight || revealed >= 0)
                {
                    bool preferCenter = hasCenter || prior?.PreferCenter == true;
                    bool preferWidth = hasWidth || prior?.PreferWidth == true;
                    var bands = PlacementBands.From(
                        slot.CenterBand ?? prior?.Bands?.Center,
                        slot.WidthBand ?? prior?.Bands?.Width,
                        slot.HeightBand ?? prior?.Bands?.Height);
                    var axisConf = new PlacementConfidence(
                        preferCenter ? .46 : 0,
                        preferWidth ? .46 : 0,
                        height.HasValue ? .46 : 0,
                        revealed >= 0 ? .46 : null);
                    var preference = new PlacementPreference(w.Handle, 0, center, width, order, revealed, .46,
                        Height: height, PreferWidth: preferWidth, PreferCenter: preferCenter,
                        AxisConfidence: axisConf, Bands: bands);
                    if (existing >= 0) list[existing] = preference;
                    else list.Add(preference);
                }
            }
            if (!paired) continue;
            foreach (var pair in (Pairs ?? []).OrderBy(p =>
                (p.FirstUse != null ? 1 : 0) + (p.SecondUse != null ? 1 : 0) +
                (p.FirstDisambiguator != null ? 1 : 0) + (p.SecondDisambiguator != null ? 1 : 0)))
            {
                var first = Resolve(members, pair.FirstApp, pair.FirstUse, uses, pair.FirstDisambiguator, focus);
                var second = Resolve(members, pair.SecondApp, pair.SecondUse, uses, pair.SecondDisambiguator, focus);
                if (first == null || second == null || first.Handle == second.Handle ||
                    !(focus!.Main == first.Handle && focus.Companion == second.Handle ||
                      focus.Main == second.Handle && focus.Companion == first.Handle)) continue;
                AddPairDimensions(first, second.Handle, pair.FirstWidth, pair.FirstWidthBand, pair.FirstHeight, null);
                AddPairDimensions(second, first.Handle, pair.SecondWidth, pair.SecondWidthBand, pair.SecondHeight, pair.SecondRevealedCell);
            }
            void AddPairDimensions(WindowSnapshot window, nint partnerHandle, double? width, PlacementBand? widthBand,
                double? height, int? revealedCell)
            {
                if (width == null && widthBand == null && height == null && revealedCell == null) return;
                int index = list.FindIndex(p => p.Window == window.Handle);
                var prior = index < 0 ? null : list[index];
                double currentW = Math.Clamp(window.VisualRect.Width / (double)Math.Max(1, window.WorkArea.Width), .18, .88);
                bool hasW = width.HasValue || widthBand != null;
                double resolvedW = widthBand?.Nearest(currentW, width ?? (widthBand.Low + widthBand.High) / 2d)
                    ?? width ?? prior?.Width ?? currentW;
                double? resolvedH = height ?? prior?.Height;
                int resolvedCell = revealedCell ?? prior?.RevealedCell ?? -1;
                double posConf = prior?.PositionConfidence ?? 0;
                double wConf = hasW ? .72 : (prior?.WidthConfidence ?? 0);
                double hConf = height.HasValue ? .72 : (prior?.HeightConfidence ?? 0);
                double rConf = revealedCell.HasValue ? .72 : (prior?.RegionConfidence ?? 0);
                var bands = PlacementBands.From(prior?.Bands?.Center, widthBand ?? prior?.Bands?.Width, prior?.Bands?.Height);
                var value = new PlacementPreference(
                    window.Handle,
                    revealedCell.HasValue ? partnerHandle : (prior?.Partner ?? 0),
                    prior?.Center ?? .5,
                    resolvedW,
                    prior?.Order ?? 0,
                    resolvedCell,
                    Math.Max(Math.Max(posConf, wConf), Math.Max(hConf, rConf)),
                    Height: resolvedH,
                    PreferWidth: hasW || prior?.PreferWidth == true,
                    PreferCenter: prior?.PreferCenter == true,
                    AxisConfidence: new(posConf, wConf, hConf, rConf > 0 ? rConf : null, prior?.InnerOverlap.HasValue == true ? prior.OverlapConfidence : null),
                    Bands: bands);
                if (index < 0) list.Add(value);
                else list[index] = value;
            }
        }
        return list.ToArray();
    }

    internal Dictionary<nint, double[]>? BindCellWeights(IEnumerable<(WindowSnapshot Window, string? Key)> entries,
        LayoutFocus? focus = null, IReadOnlyDictionary<nint, string>? uses = null)
    {
        if (AppSlots is not { Length: > 0 } || !AppSlots.Any(s => s.CellWeights != null)) return null;
        var map = new Dictionary<nint, double[]>();
        foreach (var screen in entries.Where(e => e.Key != null && e.Window.IsManageable).GroupBy(e => e.Window.MonitorHandle))
        {
            var members = screen.ToArray();
            foreach (var slot in AppSlots.Where(s => s.CellWeights != null)
                .OrderBy(s => (s.Use != null ? 1 : 0) + (s.Disambiguator != null ? 1 : 0)))
            {
                var w = Resolve(members, slot.App, slot.Use, uses, slot.Disambiguator, focus);
                if (w != null && UserCellWeights.Normalize(slot.CellWeights) is { } weights)
                    map[w.Handle] = weights;
            }
        }
        return map.Count > 0 ? map : null;
    }

    internal static Dictionary<nint, double[]>? MergeCellWeights(
        IReadOnlyDictionary<nint, double[]>? ruleWeights,
        IReadOnlyDictionary<nint, double[]>? liveWeights)
    {
        if ((ruleWeights == null || ruleWeights.Count == 0) && (liveWeights == null || liveWeights.Count == 0))
            return null;
        var merged = new Dictionary<nint, double[]>();
        if (ruleWeights != null)
            foreach (var (handle, weights) in ruleWeights)
                merged[handle] = weights;
        if (liveWeights != null)
            foreach (var (handle, live) in liveWeights)
            {
                if (merged.TryGetValue(handle, out var prior) && prior.Length == UserCellWeights.GridCount && live.Length == UserCellWeights.GridCount)
                {
                    var blended = new double[UserCellWeights.GridCount];
                    for (int i = 0; i < blended.Length; i++) blended[i] = Math.Round(0.60 * live[i] + 0.40 * prior[i], 6);
                    merged[handle] = blended;
                }
                else merged[handle] = live;
            }
        return merged.Count > 0 ? merged : null;
    }
}

public sealed record WorkingPairRule(nint First, nint Second, string FirstSide, double? Overlap, bool OnlyWhenPaired = false)
{
    internal bool Matches(nint a, nint b) => First == a && Second == b || First == b && Second == a;
}
