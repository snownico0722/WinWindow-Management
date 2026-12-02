using System.Text.Json.Serialization;

namespace NeatWin.Core;

// Match installed rule keys or behavioral roles so title changes do not break an existing preference.
public sealed record AppPairRule(string FirstApp, string SecondApp, string FirstSide = "either",
    double? Overlap = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OnlyWhenPaired = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FirstWidth = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SecondWidth = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FirstUse = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SecondUse = null);

public sealed record RolePairRule(string FirstRole, string SecondRole, string FirstSide = "left",
    double? Overlap = null);

public sealed record AppSlotRule(string App, string Side = "either", double? Width = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Use = null);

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
        if (SurfaceRules != null && (Version < 4 || SurfaceRules.Length > 64 || SurfaceRules.Any(r => r == null || !r.IsValid()) ||
            SurfaceRules.Select(r => r.Id).Distinct().Count() != SurfaceRules.Length)) return false;
        if (Version is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8) || Mouse != null && (Version < 8 || !Mouse.IsValid()) || Scenes != null && (Version < 4 || Scenes.Length > 64 ||
            Scenes.Any(s => s == null || !s.IsValid() || Version < 7 && s.HasSemanticFields) || Scenes.Select(s => s.Id).Distinct().Count() != Scenes.Length) || MediaOverlap is not (>= 0 and <= 1) ||
            AudioPeakThreshold is not (> 0 and <= 1) || FragmentChangeThreshold is not (> 0 and <= 1) ||
            Pairs?.Length > 64 || RolePairs?.Length > 32 || AppSlots?.Length > 64) return false;
        bool ValidUse(string? use) => use == null || Version >= 6 && IsInstanceUse(use);
        var seen = new HashSet<(string, string)>();
        foreach (var pair in Pairs ?? [])
        {
            if (pair is null || pair.OnlyWhenPaired && Version < 3 || !Key(pair.FirstApp) || !Key(pair.SecondApp) ||
                ((pair.FirstWidth != null || pair.SecondWidth != null) && Version < 5) ||
                pair.FirstWidth is not (null or >= .18 and <= .88) || pair.SecondWidth is not (null or >= .18 and <= .88) ||
                pair.FirstSide is not ("left" or "right" or "either") ||
                pair.Overlap is not (null or (>= 0 and <= 1))) return false;
            if (!ValidUse(pair.FirstUse) || !ValidUse(pair.SecondUse) ||
                string.Equals(pair.FirstApp, pair.SecondApp, StringComparison.OrdinalIgnoreCase) &&
                (pair.FirstUse == null || pair.SecondUse == null)) return false;
            string a = pair.FirstApp.ToUpperInvariant() + "/" + pair.FirstUse, b = pair.SecondApp.ToUpperInvariant() + "/" + pair.SecondUse;
            if (a == b || !seen.Add(string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a))) return false;
        }
        foreach (var rolePair in RolePairs ?? [])
        {
            if (rolePair is null || !ValidRoles.Contains(rolePair.FirstRole) || !ValidRoles.Contains(rolePair.SecondRole) ||
                (rolePair.FirstRole == "any" && rolePair.SecondRole == "any") ||
                rolePair.FirstSide is not ("left" or "right" or "either") ||
                rolePair.Overlap is not (null or (>= 0 and <= 1))) return false;
        }
        var seenApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in AppSlots ?? [])
        {
            if (slot is null || !Key(slot.App) || slot.Side is not ("left" or "right" or "center" or "either") ||
                slot.Width is not (null or (>= .18 and <= .88)) || !ValidUse(slot.Use) || !seenApps.Add(slot.App + "/" + slot.Use)) return false;
        }
        return true;
    }

    internal static bool IsInstanceUse(string? use) => use is "editing" or "reading" or "playback";

    // 老规则仍需同屏唯一的应用。限定用途的规则也须唯一命中，不能拿前台顺序代替证据。
    private static WindowSnapshot? Resolve(IEnumerable<(WindowSnapshot Window, string? Key)> members,
        string app, string? use, IReadOnlyDictionary<nint, string>? uses)
    {
        WindowSnapshot? result = null;
        foreach (var member in members)
        {
            if (!string.Equals(member.Key, app, StringComparison.OrdinalIgnoreCase) ||
                use != null && uses?.GetValueOrDefault(member.Window.Handle) != use) continue;
            if (result != null) return null;
            result = member.Window;
        }
        return result;
    }

    internal WorkingPairRule[] Bind(IEnumerable<(WindowSnapshot Window, string? Key)> entries,
        IReadOnlyList<TaskWindowHint>? hints = null, IReadOnlyDictionary<nint, string>? activities = null, LayoutFocus? focus = null,
        IReadOnlyDictionary<nint, string>? uses = null)
    {
        var matches = new List<WorkingPairRule>();
        var hintByHandle = (hints ?? []).ToDictionary(h => h.Handle);
        foreach (var screen in entries.Where(e => e.Window.IsManageable).GroupBy(e => e.Window.MonitorHandle))
        {
            var members = screen.ToArray();
            foreach (var pair in (Pairs ?? []).OrderByDescending(p => (p.FirstUse != null ? 1 : 0) + (p.SecondUse != null ? 1 : 0)))
            {
                var first = Resolve(members, pair.FirstApp, pair.FirstUse, uses);
                var second = Resolve(members, pair.SecondApp, pair.SecondUse, uses);
                if (first == null || second == null || first.Handle == second.Handle ||
                    matches.Any(m => m.Matches(first.Handle, second.Handle))) continue;
                // 仅给定宽度时不建立任务关系，也不借机分栏。宽度的消费端单独匹配当前真实交接。
                if ((pair.FirstWidth.HasValue || pair.SecondWidth.HasValue) && pair.FirstSide == "either" && pair.Overlap == null) continue;
                var bound = new WorkingPairRule(first.Handle, second.Handle, pair.FirstSide, pair.Overlap, pair.OnlyWhenPaired);
                // 两个应用同时存在只能识别窗口。条件规则只描述已被观察到的搭配，不从后台拉出搭档，也不拆开导航链。
                if (!pair.OnlyWhenPaired || focus is { Evidence: "recent-switch-pair", Navigation: not { Length: > 0 } } &&
                    bound.Matches(focus.Main, focus.Companion)) matches.Add(bound);
            }

            if (RolePairs is not { Length: > 0 }) continue;
            foreach (var roleRule in RolePairs)
            {
                var firstCandidates = members.Where(m => ActivityHints.MatchesRole(roleRule.FirstRole, m.Window,
                    hintByHandle.GetValueOrDefault(m.Window.Handle), activities?.GetValueOrDefault(m.Window.Handle))).ToArray();
                var secondCandidates = members.Where(m => ActivityHints.MatchesRole(roleRule.SecondRole, m.Window,
                    hintByHandle.GetValueOrDefault(m.Window.Handle), activities?.GetValueOrDefault(m.Window.Handle))).ToArray();
                if (firstCandidates.Length != 1) continue;
                var firstWin = firstCandidates[0].Window;
                var remainingSeconds = secondCandidates.Where(s => s.Window.Handle != firstWin.Handle).ToArray();
                if (remainingSeconds.Length != 1) continue;
                var secondWin = remainingSeconds[0].Window;
                if (!matches.Any(m => m.Matches(firstWin.Handle, secondWin.Handle)))
                    matches.Add(new(firstWin.Handle, secondWin.Handle, roleRule.FirstSide, roleRule.Overlap ?? MediaOverlap));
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
            var region = position.Partner == 0 || position.Partner == prior.Partner ? prior : position;
            result[slot.Window] = position with
            {
                Width = size.Width, PreferWidth = size.PreferWidth, Height = prior.Height,
                Partner = position.Partner == 0 && (region.RegionConfidence > 0 || region.OverlapConfidence > 0) ? region.Partner : position.Partner,
                InnerOverlap = region.InnerOverlap,
                RevealedCell = region.RevealedCell,
                Confidence = Math.Max(region.OverlapConfidence, Math.Max(region.RegionConfidence, Math.Max(position.PositionConfidence, Math.Max(size.WidthConfidence, prior.HeightConfidence)))),
                AxisConfidence = new(position.PositionConfidence, size.WidthConfidence, prior.HeightConfidence, region.RegionConfidence, region.InnerOverlap.HasValue ? region.OverlapConfidence : null),
                Usage = prior.Usage,
                Bands = PlacementBands.From(position.Bands?.Center, size.Bands?.Width, prior.Bands?.Height),
            };
        }
        return result.Values.ToArray();
    }

    internal PlacementPreference[] BindSlots(IEnumerable<(WindowSnapshot Window, string? Key)> entries, LayoutFocus? focus = null,
        IReadOnlyDictionary<nint, string>? uses = null)
    {
        bool paired = focus is { Main: not 0, Companion: not 0, Navigation: not { Length: > 0 } } &&
            (focus.OpeningResidentLeft.HasValue || focus.Evidence == "recent-switch-pair" && focus.Switches >= 2);
        if (AppSlots is not { Length: > 0 } && !(paired && Pairs?.Any(p => p.FirstWidth.HasValue || p.SecondWidth.HasValue) == true)) return [];
        var list = new List<PlacementPreference>();
        foreach (var screen in entries.Where(e => e.Key != null && e.Window.IsManageable).GroupBy(e => e.Window.MonitorHandle))
        {
            var members = screen.ToArray();
            foreach (var slot in (AppSlots ?? []).OrderBy(s => s.Use != null))
            {
                var w = Resolve(members, slot.App, slot.Use, uses);
                if (w == null) continue;
                int existing = list.FindIndex(p => p.Window == w.Handle);
                var prior = existing < 0 ? null : list[existing];
                // 用途规则只覆盖自己声明的轴，右侧阅读规则可以沿用通用宽度。
                double width = slot.Width ?? prior?.Width ?? Math.Clamp(w.VisualRect.Width / (double)Math.Max(1, w.WorkArea.Width), .22, .80);
                double center = slot.Side switch
                {
                    "left" => Math.Clamp(width / 2d, .15, .45),
                    "right" => Math.Clamp(1 - width / 2d, .55, .85),
                    "center" => .50,
                    _ => prior?.Center ?? Math.Clamp((w.VisualRect.X + w.VisualRect.Width / 2d - w.WorkArea.X) / Math.Max(1, w.WorkArea.Width), 0, 1),
                };
                double order = slot.Side switch { "left" => -1, "right" => 1, "center" => 0, _ => prior?.Order ?? 0 };
                if (slot.Side != "either" || slot.Width.HasValue)
                {
                    var preference = new PlacementPreference(w.Handle, 0, center, width, order, -1, .46,
                        PreferWidth: slot.Width.HasValue || prior?.PreferWidth == true, PreferCenter: slot.Side != "either" || prior?.PreferCenter == true);
                    if (existing >= 0) list[existing] = preference;
                    else list.Add(preference);
                }
            }
            if (!paired) continue;
            foreach (var pair in (Pairs ?? []).OrderBy(p => (p.FirstUse != null ? 1 : 0) + (p.SecondUse != null ? 1 : 0)))
            {
                var first = Resolve(members, pair.FirstApp, pair.FirstUse, uses);
                var second = Resolve(members, pair.SecondApp, pair.SecondUse, uses);
                if (first == null || second == null || first.Handle == second.Handle ||
                    !(focus!.Main == first.Handle && focus.Companion == second.Handle ||
                      focus.Main == second.Handle && focus.Companion == first.Handle)) continue;
                // 情境只增强宽度这一轴的先验。各自的落点、互相的左右关系与是否值得移动仍由本次现场决定。
                AddWidth(first, pair.FirstWidth);
                AddWidth(second, pair.SecondWidth);
            }
            void AddWidth(WindowSnapshot window, double? width)
            {
                if (width == null) return;
                int index = list.FindIndex(p => p.Window == window.Handle);
                var prior = index < 0 ? null : list[index];
                // .72 比无条件应用槽位的 .46 更具体，置信度更高的同轴手动习惯仍可胜出。
                var value = new PlacementPreference(window.Handle, 0, prior?.Center ?? .5, width.Value, prior?.Order ?? 0,
                    -1, .72, PreferCenter: prior?.PreferCenter == true,
                    AxisConfidence: new(prior?.PositionConfidence ?? 0, .72, 0));
                if (index < 0) list.Add(value);
                else list[index] = value;
            }
        }
        return list.ToArray();
    }
}

public sealed record WorkingPairRule(nint First, nint Second, string FirstSide, double? Overlap, bool OnlyWhenPaired = false)
{
    internal bool Matches(nint a, nint b) => First == a && Second == b || First == b && Second == a;
}
