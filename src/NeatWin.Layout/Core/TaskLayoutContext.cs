namespace NeatWin.Core;

// 当前默认取舍及可推翻它们的案例见 docs/DECISIONS.md 与 docs/LAYOUT_CASES.md。
public sealed record TaskLayoutProfile(bool AllowUsefulResize = true, bool AllowPeripheralBleed = true,
    double MaximumBleedDip = 24, double JointVisibilityWeight = 1,
    double SpatialContinuityWeight = 1, double ComfortableWidthDip = 1120,
    double ComfortableHeightDip = 800, bool ProtectWindowEdges = false, bool AdaptiveEdges = false)
{
    // 同一轮评分会反复查询该不可变配置。只为需要修正的外部输入构造副本。
    public TaskLayoutProfile Normalize() =>
        MaximumBleedDip is >= 0 and <= 48 && JointVisibilityWeight is >= .5 and <= 2 &&
        SpatialContinuityWeight is >= .5 and <= 2 && ComfortableWidthDip is >= 480 and <= 2400 &&
        ComfortableHeightDip is >= 320 and <= 1600 ? this : this with
    {
        MaximumBleedDip = Bound(MaximumBleedDip, 24, 0, 48),
        JointVisibilityWeight = Bound(JointVisibilityWeight, 1, .5, 2),
        SpatialContinuityWeight = Bound(SpatialContinuityWeight, 1, .5, 2),
        ComfortableWidthDip = Bound(ComfortableWidthDip, 1120, 480, 2400),
        ComfortableHeightDip = Bound(ComfortableHeightDip, 800, 320, 1600),
    };
    private static double Bound(double v, double fallback, double min, double max) =>
        Math.Clamp(double.IsFinite(v) ? v : fallback, min, max);
}

public sealed record TaskDisplay(nint Monitor, RectI WorkArea, RectI Bounds);

// Optional physical calibration, not inferred from DPI or another device's specifications.
public sealed record ViewingCalibration(RectI WorkArea, uint Dpi, double WidthMillimeters,
    double DistanceMillimeters)
{
    public bool Matches(RectI area, uint dpi) => area == WorkArea && dpi == Dpi &&
        double.IsFinite(WidthMillimeters) && WidthMillimeters is >= 150 and <= 4000 &&
        double.IsFinite(DistanceMillimeters) && DistanceMillimeters is >= 200 and <= 3000;
    public double HorizontalAngle(double x, RectI area) =>
        Math.Atan((x - (area.Left + area.Width / 2.0)) / area.Width * WidthMillimeters /
            DistanceMillimeters) * 180 / Math.PI;

    // Angle between two eye-to-content rays on a flat screen with square pixels.
    // Keeping both axes avoids treating vertically separated content as zero distance.
    public double AngularSeparation(double firstX, double firstY, double secondX, double secondY)
    {
        var mmPerPixel = WidthMillimeters / WorkArea.Width;
        var cx = WorkArea.Left + WorkArea.Width / 2.0;
        var cy = WorkArea.Top + WorkArea.Height / 2.0;
        var ax = (firstX - cx) * mmPerPixel; var ay = (firstY - cy) * mmPerPixel;
        var bx = (secondX - cx) * mmPerPixel; var by = (secondY - cy) * mmPerPixel;
        var z = DistanceMillimeters;
        var crossX = z * (ay - by); var crossY = z * (bx - ax);
        var crossZ = ax * by - ay * bx;
        var cross = Math.Sqrt(crossX * crossX + crossY * crossY + crossZ * crossZ);
        return Math.Atan2(cross, ax * bx + ay * by + z * z) * 180 / Math.PI;
    }
}

public enum TaskRelation { Automatic, JointView, Alternating, Integrated }
public sealed record TaskPairHint(nint First, nint Second, TaskRelation Relation);
public sealed record TaskWindowHint(nint Handle, bool PassiveVisual = false,
    bool ProtectPeriphery = false, double? UsefulWidthDip = null, double? UsefulHeightDip = null, TaskContentRegion[]? ProtectedRegions = null, bool Anchor = false, bool MediaCompanion = false,
    WindowUseRole Role = WindowUseRole.Unknown, double FloatingAffinity = 0, bool TextFocus = false, bool InitialTextPlacement = false);
public sealed record WindowSizeFloor(nint Handle, int MinWidth, int MinHeight);

// 诊断只观察候选。会改变生成和排序的 ShadowAxes 以及求解时间归求解上下文所有。
internal readonly record struct LayoutDiagnostics(bool TraceCandidateAxes = false, ShadowReplayProbe? ShadowProbe = null);

internal enum LayoutOccasion { Unknown, Explicit, Release, Navigation, Opening, Departure, Restore, Switch, Structural }

// 一次请求只有一个意图。允许调整的范围、学习分组和回收权限都从相同的事前证据推导。
internal readonly record struct LayoutDecision(LayoutOccasion Occasion, nint OnlyWindow)
{
    internal double Authority => Occasion switch
    {
        LayoutOccasion.Explicit => 1, LayoutOccasion.Release => .85, LayoutOccasion.Opening => .40, _ => .15
    };
    internal string? PricingEvent => Occasion switch
    {
        LayoutOccasion.Opening => "opening", LayoutOccasion.Switch => "ongoing", _ => null
    };
    // 生成、后处理和真机提交共用同一条边界。即使以后增加新的后处理，也不能恢复已禁止的层序或联动。
    internal IntentLayoutPlan Constrain(IntentLayoutPlan plan)
    {
        var only = OnlyWindow;
        if (only == 0 || plan.Layers.Count == 0 && plan.Moves.All(m => m.Window.Handle == only)) return plan;
        return plan with { Moves = plan.Moves.Where(m => m.Window.Handle == only).ToArray(), Layers = [] };
    }

    internal bool CanReclaim(IntentLayoutPlan plan) => AllowsReclaim && !plan.IsDividerGesture && !plan.PreservesManualEdit;

    internal bool AllowsReclaim => OnlyWindow == 0 &&
        Occasion is LayoutOccasion.Explicit or LayoutOccasion.Release or LayoutOccasion.Switch or LayoutOccasion.Opening;
}

public sealed record TaskLayoutContext(TaskLayoutProfile? Profile = null, TaskDisplay[]? Displays = null,
    ViewingCalibration? Calibration = null, TaskPairHint[]? PairHints = null,
    TaskWindowHint[]? WindowHints = null, ManualWindowGesture? RecentGesture = null,
    bool VerifiedRepeat = false, string[]? RejectedLayouts = null, VideoBlackBarHint? VideoHint = null,
    bool PreferReversibleVerticalFill = false, bool ExplicitArrange = false, LayoutFocus? Focus = null,
    PlacementPreference[]? Placement = null, CompiledLayoutRules? Rules = null, WorkingPairRule[]? RulePairs = null,
    bool UseWorkingPairs = false, WindowSizeFloor[]? SizeFloors = null,
    IReadOnlyDictionary<nint, string>? Activities = null, IReadOnlyDictionary<nint, LayoutAttention>? Attention = null,
    nint GestureAnchor = default, RectI? GestureTarget = null)
{
    // JSON 通过属性恢复原生句柄，避免序列化器把可选 IntPtr 构造参数的元数据零值当作 int。
    [System.Text.Json.Serialization.JsonConstructor]
    internal TaskLayoutContext() : this(Profile: null) { }

    // A workspace event can still carry the last gesture as an anchor without granting
    // another placement adjustment. Live and replay callers set this from the event kind.
    internal IReadOnlyDictionary<nint, string>? InstanceUses { get; init; }
    internal IReadOnlyDictionary<nint, string?>? AppKeys { get; init; }
    internal SolverRating[]? SolverRatings { get; init; }
    internal ActiveLayoutScene? Scene { get; init; }
    internal ShadowAxis[]? ShadowAxes { get; init; }
    internal DateTimeOffset? ShadowTime { get; init; }
    internal GesturePlacement? ReleaseIntent { get; init; }
    internal bool AllowsReleaseFrame(WindowSnapshot w, RectI rect) => AllowGestureAssist && GestureAnchor == w.Handle &&
        (ReleaseIntent?.Allows(w, rect, this) == true || GestureTarget == rect);
    internal LayoutDiagnostics Diagnostics { get; init; }
    internal bool DisableContinuation { get; init; }
    internal bool SearchReplayPositions { get; init; }
    internal RecordedDividerRelease? ReplayDivider { get; init; }
    internal bool AllowGestureAssist { get; init; } = true;
    internal (nint Window, BrowserBarObservation Detail)? BrowserBarSample { get; init; }
    internal IReadOnlyDictionary<nint, VideoViewportFit>? VideoFits { get; init; }
    internal int OriginSide { get; init; }
    internal bool IsWorkspaceObservation { get; init; }
    internal bool VerifiedTaskRepeat { get; init; }
    internal nint[]? VerifiedTaskMembers { get; init; }
    internal nint FirstPlacementWindow { get; init; }
    internal nint LocalPlacementWindow { get; init; }
    internal bool StandardWorkspace { get; init; }
    // 这次松手直接推翻了系统刚做的动作。辅助最多再动用户接手的窗，免得一次试摆牵动整组。
    internal nint GeometryOnlyWindow => Decision.OnlyWindow;
    internal IReadOnlyDictionary<nint, ReadingInteraction>? ReadingInput { get; init; }
    internal int OmittedChanges { get; init; }
    internal IReadOnlyDictionary<nint, double[]>? InteractionCells { get; init; }
    internal IReadOnlyDictionary<nint, WindowBehaviorHint>? BehaviorHints { get; init; }
    internal IReadOnlyDictionary<nint, ReturnAnchor>? ReturnAnchors { get; init; }
    internal nint[]? DetachedHeights { get; init; }
    internal bool HoldsDetachedHeight(nint handle) => !ExplicitArrange && DetachedHeights?.Contains(handle) == true;

    // 在自动分组前冻结。候选和遮挡旁观者不得重新分走阅读预算。
    internal nint[]? LearningMembers { get; init; }
    internal HashSet<nint>? PriorityMembers { get; init; }
    internal nint HandoffScorePeer { get; init; }

    // 早期诊断把弱线索存进了搭档字段。重放时恢复为评分输入，避免它参与工作集和硬约束。
    internal TaskLayoutContext WithScoringHandoff() => Focus is { Evidence: "possible-data-handoff" } old
        ? this with { Focus = new(old.Main, 0, 0), HandoffScorePeer = old.Companion } : this;
    internal long[]? ObservedChangeEvents { get; init; }
    internal WorkspaceChangeCause WorkspaceCause { get; init; }
    internal MouseMotionFeatures? MouseFeatures { get; init; }
    internal MousePhase? MousePhase { get; init; }
    internal PointI? MousePoint { get; init; }
    internal MouseHabitProfile? MouseProfile { get; init; }
    internal double MouseDamping => IsWorkspaceObservation && !ExplicitArrange ? MousePhase?.Damping ?? 1 : 1;

    internal LayoutDecision Decision
    {
        get
        {
            nint only = LocalPlacementWindow;
            if (ExplicitArrange) return new(LayoutOccasion.Explicit, only);
            if (GestureAnchor != 0)
            {
                if (only == 0 && AllowGestureAssist && RecentGesture is { } g && GestureAnchor == g.WindowHandle &&
                    Attention?.GetValueOrDefault(GestureAnchor)?.RecentReturn?.MatchesRelease(g) == true) only = GestureAnchor;
                return new(LayoutOccasion.Release, only);
            }
            if (!IsWorkspaceObservation) return new(LayoutOccasion.Unknown, only);
            if (WorkspaceCause.HasFlag(WorkspaceChangeCause.Restored))
                return new(LayoutOccasion.Restore, Focus?.Main ?? only);
            if (Focus?.Evidence == "handoff" || Focus?.Navigation is { Length: > 0 } || Focus?.NavigationAncestors is { Length: > 0 })
                return new(LayoutOccasion.Navigation, only);
            if (FirstPlacementWindow != 0 || Focus?.OpeningResidentLeft != null) return new(LayoutOccasion.Opening, only);
            // 同一轮既进又出、只有后台新增或旧版只记成员变化时，均不能推定前台开启了新任务。
            if (WorkspaceCause.HasFlag(WorkspaceChangeCause.Removed))
                return new(WorkspaceCause.HasFlag(WorkspaceChangeCause.Added) ? LayoutOccasion.Unknown : LayoutOccasion.Departure, only);
            if (WorkspaceCause.HasFlag(WorkspaceChangeCause.ForegroundAdded)) return new(LayoutOccasion.Opening, only);
            if ((WorkspaceCause & (WorkspaceChangeCause.Membership | WorkspaceChangeCause.Added)) != 0)
                return new(LayoutOccasion.Unknown, only);
            if (WorkspaceCause.HasFlag(WorkspaceChangeCause.Focus)) return new(LayoutOccasion.Switch, only);
            return new(WorkspaceCause == WorkspaceChangeCause.None ? LayoutOccasion.Unknown : LayoutOccasion.Structural, only);
        }
    }

    internal string? WorkspaceEvent => Decision.PricingEvent;

    // 这些系数决定相对原位要多少净收益才值得提交，不代替窗口实际几何变化的感知成本。
    internal double InterventionWeight(bool followsGesture)
    {
        if (ExplicitArrange) return 1;
        if (followsGesture) return .85;
        // 同一桌面切焦点时，零碎的舒适度收益不值得一次打断。新成员更可能真正挤占工作区。
        // 平衡档下的通用起点分别为 .12 和 .045，鼠标相位与场景权重仍在此基础上修正。
        double weight = !IsAutomaticLayout ? 1 : GestureAnchor != 0 ? .15 : Decision.Authority;
        return weight * (IsWorkspaceObservation ? MousePhase?.Intervention ?? 1 : 1);
    }

    internal DateTimeOffset? NavigationObservedAt { get; init; }
    private static readonly TaskLayoutProfile DefaultProfile = new();
    public TaskLayoutProfile Preferences => (Profile ?? DefaultProfile).Normalize();
    public bool PairPlanningEnabled => ExplicitArrange || UseWorkingPairs;
    internal bool IsAutomaticLayout => !ExplicitArrange && (IsWorkspaceObservation || GestureAnchor != 0);
    internal bool IsAutomaticBackground(WindowSnapshot window) => IsAutomaticLayout && !window.IsForeground && window.Handle != GestureAnchor;

    // 实时决策看内容和边缘条件。旧录制没有 AdaptiveEdges，复算时保留当年的全局限制。
    internal bool AllowsOuterEdge(WindowSnapshot window) =>
        (Preferences.AdaptiveEdges || Preferences is { AllowPeripheralBleed: true, MaximumBleedDip: > 0, ProtectWindowEdges: false }) &&
        WindowHints?.Any(h => h.Handle == window.Handle && h.ProtectPeriphery) != true;

    internal bool HoldsWorkAreaFrame(WindowSnapshot window) => IsAutomaticLayout &&
        WindowStateRules.FillsWorkArea(window.VisualRect, window.WorkArea, window.Dpi);

    internal bool HoldsTextView(WindowSnapshot window) => !ExplicitArrange && window.IsForeground &&
        (WindowHints?.Any(h => h.Handle == window.Handle && h.TextFocus) == true ||
         IsWorkspaceObservation && ReadingInput?.GetValueOrDefault(window.Handle)?.KeyboardActivity > 0);

    internal static RectI LimitReturn(RectI frame, RectI target, PlacementCorrection? recent, PlacementCorrection? repeated)
    {
        var limited = recent?.Limit(frame, target, false) ?? target;
        return repeated?.Limit(frame, limited, true) ?? limited;
    }

    internal RectI LimitReturn(WindowSnapshot window, RectI target)
    {
        var a = Attention?.GetValueOrDefault(window.Handle);
        return ExplicitArrange ? target : LimitReturn(window.VisualRect, target, a?.RecentReturn, a?.RepeatedReversal);
    }

    internal bool RepeatsReversal(WindowSnapshot window, RectI target) => !ExplicitArrange &&
        Attention?.GetValueOrDefault(window.Handle)?.RepeatedReversal?.RepeatsRejectedAxis(window.VisualRect, target) == true;

    internal bool PreservesReleasedSide(WindowSnapshot window, RectI target)
    {
        // 只保护刚选的半屏；在同侧改变大小、贴边和回收屏外部分仍由各自的空间收益决定。
        int side = Attention?.GetValueOrDefault(window.Handle)?.ManualSide ?? 0;
        if (ExplicitArrange || window.VisualRect == target || side is not (-1 or 1)) return true;
        return AttentionLayout.HorizontalSide(window.VisualRect, window.WorkArea) != side ||
            AttentionLayout.HorizontalSide(target, window.WorkArea) == side;
    }

    internal TaskLayoutContext WithCurrentCorrections(IReadOnlyList<WindowSnapshot> desktop)
    {
        var context = RespectCurrentIntent();
        if (ExplicitArrange || Placement is not { Length: > 0 } || Attention == null ||
            !Attention.Values.Any(a => a.Correction != null)) return context;
        var revised = new List<PlacementPreference>();
        foreach (var preference in Placement)
        {
            var w = desktop.FirstOrDefault(w => w.Handle == preference.Window);
            if (w == null || Attention.GetValueOrDefault(w.Handle)?.Correction is not { } correction)
            {
                revised.Add(preference);
                continue;
            }
            var rect = w.VisualRect;
            var area = w.WorkArea;
            int width = preference.PreferWidth ? (int)Math.Round(preference.Width * area.Width) : rect.Width;
            int x = area.X + (int)Math.Round(preference.Center * area.Width - width / 2d);
            int height = (int)Math.Round((preference.Height ?? 0) * area.Height);
            // 一次回拖修正当前任务对旧习惯的信任。保存的样本保留原貌，其他轴和以后独立任务仍可使用。
            double position = preference.PositionConfidence * (1 - (correction.X?.Cost(rect.X, x) ?? 0));
            double horizontal = preference.WidthConfidence * (1 - (correction.Width?.Cost(rect.Width, width) ?? 0));
            double vertical = preference.HeightConfidence * (1 - (correction.Height?.Cost(rect.Height, height) ?? 0));
            // 老记录的区域置信度继承位置证据。独立验证过的露出区域保留，回拖约束仍决定是否可以移动。
            double region = preference.RevealedCell < 0 ? 0 : preference.AxisConfidence?.Region ?? position;
            double depth = preference.OverlapConfidence * (1 - (correction.X?.Cost(rect.X, x) ?? 0));
            double confidence = Math.Max(depth, Math.Max(region, Math.Max(position, Math.Max(horizontal, vertical))));
            if (confidence >= .40)
                revised.Add(preference with { Confidence = confidence, AxisConfidence = new(position, horizontal, vertical, region, depth),
                    PreferCenter = position >= .40, PreferWidth = horizontal >= .40, Height = vertical >= .40 ? preference.Height : null,
                    Partner = position >= .40 || region >= .40 || depth >= .40 ? preference.Partner : 0, Order = position >= .40 ? preference.Order : 0,
                    RevealedCell = region >= .40 ? preference.RevealedCell : -1, InnerOverlap = depth >= .40 ? preference.InnerOverlap : null });
        }
        return context with { Placement = revised.ToArray() };
    }

    internal TaskLayoutContext RespectCurrentIntent()
    {
        if (RulePairs?.Any(r => r.OnlyWhenPaired) != true) return this;
        // 跨应用推断只能在真实搭档间比较落点。松手、最近的主动纠正、导航和恢复不授权它换边。
        bool Allow(WorkingPairRule rule) => !rule.OnlyWhenPaired ||
            Decision.Occasion is LayoutOccasion.Switch or LayoutOccasion.Opening &&
            Focus is { IsConfirmedWorkingPair: true } focus && rule.Matches(focus.Main, focus.Companion) &&
            !Corrected(rule.First) && !Corrected(rule.Second);
        bool Corrected(nint window) => Attention?.GetValueOrDefault(window) is
            { Correction: not null } or { RecentReturn: not null } or { RepeatedReversal: not null };
        return RulePairs.All(Allow) ? this : this with { RulePairs = RulePairs.Where(Allow).ToArray() };
    }

    internal bool HasRecentInput(nint handle) => Attention?.GetValueOrDefault(handle)?.Input >= .65;
    internal bool HasSharedView(nint handle) =>
        Attention?.GetValueOrDefault(handle)?.SharedUse >= .35 ||
        WorkingSurfaceObjective.IsGlanceSurface(handle, this) ||
        PairHints?.Any(p => p.Relation == TaskRelation.JointView &&
            (p.First == Focus?.Main && p.Second == handle || p.Second == Focus?.Main && p.First == handle)) == true;
    public (int Width, int Height) MinimumSize(nint handle) =>
        SizeFloors?.FirstOrDefault(f => f.Handle == handle) is { } floor ? (floor.MinWidth, floor.MinHeight) : (0, 0);

    internal (int Width, int Height) MinimumLayoutSize(WindowSnapshot window, TidyOptions options)
    {
        var observed = MinimumSize(window.Handle);
        var prior = Placement?.FirstOrDefault(p => p.Window == window.Handle && p.Confidence >= .40);
        var hint = WindowHints?.FirstOrDefault(h => h.Handle == window.Handle);
        var scale = window.Dpi == 0 ? 1 : window.Dpi / 96d;
        // 逐轴采用窗口实测下限。未知时，明确的用途尺寸或反复手调过的尺寸可以低于通用默认值。
        int Axis(int current, int extent, int measured, int fallback, double? requestedDip, double? learned, PlacementBand? band)
        {
            if (measured > 0) return Math.Min(current, measured);
            int minimum = (int)Math.Ceiling(fallback * scale);
            if (requestedDip is > 0)
                minimum = Math.Min(minimum, (int)Math.Round(requestedDip.Value * scale));
            else if (learned is > 0 and <= 1)
            {
                int target = (int)Math.Round(learned.Value * extent);
                minimum = Math.Min(minimum, band?.SizeTarget(1, extent, target) ?? target);
            }
            return Math.Clamp(minimum, 1, Math.Max(1, Math.Min(current, extent)));
        }
        return (Axis(window.VisualRect.Width, window.WorkArea.Width, observed.Width, options.MinimumWidth,
                    hint?.UsefulWidthDip is > 0 and <= 4000 ? hint.UsefulWidthDip : null,
                    prior?.WidthConfidence >= .40 ? prior.Width : null, prior?.Bands?.Width),
                Axis(window.VisualRect.Height, window.WorkArea.Height, observed.Height, options.MinimumHeight,
                    hint?.UsefulHeightDip is > 0 and <= 3000 ? hint.UsefulHeightDip : null,
                    prior?.HeightConfidence >= .40 ? prior.Height : null, prior?.Bands?.Height));
    }
}

/// <summary>Empirical, session-local lower bounds from observed partial resizes.</summary>
public sealed class WindowSizeMemory
{
    private sealed record Limit(string? App, double Width, double Height);
    private readonly Dictionary<(nint Handle, uint Pid), Limit> _windows = [];

    public void Clear() { lock (_windows) _windows.Clear(); }

    public void Retire(nint handle)
    {
        lock (_windows)
            foreach (var key in _windows.Keys.Where(k => k.Handle == handle).ToArray()) _windows.Remove(key);
    }

    public void Observe(RectI before, RectI target, RectI actual, uint dpi, nint handle, uint pid, string? appKey)
    {
        if (handle == 0 || pid == 0 || actual.IsEmpty) return;
        double scale = dpi == 0 ? 1 : dpi / 96d;
        double ObserveAxis(int start, int request, int result, double previous)
        {
            if (result > request + 6 && result < start - 6 && request < start)
                return result / scale;
            return result + 4 < previous * scale ? 0 : previous;
        }

        lock (_windows)
        {
            var key = (handle, pid);
            var previous = _windows.GetValueOrDefault(key);
            double width = ObserveAxis(before.Width, target.Width, actual.Width, previous?.Width ?? 0);
            double height = ObserveAxis(before.Height, target.Height, actual.Height, previous?.Height ?? 0);
            if (width <= 0 && height <= 0) { _windows.Remove(key); return; }
            if (_windows.Count >= 256 && previous == null) _windows.Remove(_windows.Keys.First());
            _windows[key] = new(appKey, width, height);
        }
    }

    private static double ConfirmedAxis(IEnumerable<double> values)
    {
        // Two distinct live instances must independently stop at the same DIP dimension.
        // If limits disagree, match the lower corroborated pair.
        double previous = 0;
        foreach (double value in values.Where(v => v > 0).Order())
        {
            if (previous > 0 && value - previous <= 4) return previous;
            previous = value;
        }
        return 0;
    }

    public WindowSizeFloor[] Bind(IEnumerable<(WindowSnapshot Window, string? Key)> entries)
    {
        lock (_windows)
        {
            if (_windows.Count == 0) return [];
            var shared = _windows.Values.Where(v => v.App != null).GroupBy(v => v.App!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (Width: ConfirmedAxis(g.Select(v => v.Width)),
                    Height: ConfirmedAxis(g.Select(v => v.Height))), StringComparer.OrdinalIgnoreCase);
            var result = new List<WindowSizeFloor>();
            foreach (var (w, key) in entries.Where(e => e.Window.IsManageable))
            {
                var own = _windows.GetValueOrDefault((w.Handle, w.ProcessId));
                var app = key == null ? default : shared.GetValueOrDefault(key);
                double scale = w.Dpi == 0 ? 1 : w.Dpi / 96d;
                int Floor(double local, double common, int actual, int available)
                {
                    double dip = local > 0 ? local : common;
                    int pixels = (int)Math.Ceiling(dip * scale);
                    return pixels <= actual + 4 ? Math.Min(pixels, available) : 0;
                }
                int width = Floor(own?.Width ?? 0, app.Width, w.VisualRect.Width, w.WorkArea.Width);
                int height = Floor(own?.Height ?? 0, app.Height, w.VisualRect.Height, w.WorkArea.Height);
                if (width > 0 || height > 0) result.Add(new(w.Handle, width, height));
            }
            return result.ToArray();
        }
    }
}

/// <summary>Bounded session feedback, never satisfaction learning. No disk persistence.</summary>
public sealed class TaskLayoutSession
{
    private WindowSnapshot[]? _pending;
    private string? _verified;
    private bool _lastRequestWasExplicit;
    private FeedbackGroup[] _pendingGroups = [];
    private readonly Queue<string> _rejected = new();
    private ManualWindowGesture? _gesture;
    private DateTimeOffset _gestureTime;
    // 和松手锚点共用同一个短时范围。只认起手时仍能核对的落点，不让调度器等满这个时间。
    internal const int GestureLifetimeMilliseconds = 4_000;
    private static readonly TimeSpan GestureLifetime = TimeSpan.FromMilliseconds(GestureLifetimeMilliseconds);
    private RectI? _assistedGestureFrame;
    private bool _lastRequestUsedGesture;
    private DateTimeOffset _appliedTime;
    private PendingTask? _pendingTask;
    private string? _pendingRequest;
    private readonly List<SettledTask> _settledTasks = [];

    public void Gesture(ManualWindowGesture gesture, DateTimeOffset now)
    {
        ConsumeGesture(gesture.WindowHandle);
        _gesture = gesture;
        _gestureTime = now;
    }

    // 系统已在拖动中恢复高度时也要结束上一笔手势，但不再生成一次松手辅助。
    internal void ConsumeGesture(nint handle)
    {
        _gesture = null; _assistedGestureFrame = null; _verified = null;
        CancelVerification();
        _settledTasks.RemoveAll(task => task.Members.Any(p => p.Window.Handle == handle));
        // A follow-up may be a task change, not rejection.
        _pendingGroups = [];
    }

    public TaskLayoutContext Capture(IReadOnlyList<WindowSnapshot> windows, TaskLayoutProfile profile,
        TaskDisplay[] displays, ViewingCalibration? calibration, DateTimeOffset now, bool explicitArrange = false)
    {
        var foreground = windows.FirstOrDefault(w => w.IsForeground);
        if (_gesture is { } previous && (now - _gestureTime > GestureLifetime ||
            foreground != null && foreground.Handle != previous.WindowHandle ||
            previous.ProcessId != 0 && !windows.Any(w => w.Handle == previous.WindowHandle && w.ProcessId == previous.ProcessId)))
        {
            _gesture = null;
            _assistedGestureFrame = null;
        }
        var recent = explicitArrange ? null : _gesture;
        var anchor = recent is { } gesture && gesture.StartRect != gesture.EndRect &&
            windows.Any(w => w.Handle == gesture.WindowHandle && w.IsManageable && w.WorkArea == gesture.WorkArea &&
                (w.VisualRect == gesture.EndRect || w.VisualRect == _assistedGestureFrame)) ? gesture.WindowHandle : 0;
        return new(profile, displays, calibration, RecentGesture: recent,
            VerifiedRepeat: (!explicitArrange || _lastRequestWasExplicit) && (!_lastRequestUsedGesture || anchor != 0) &&
                _verified == Fingerprint(windows) && now - _appliedTime < TimeSpan.FromMinutes(5),
            RejectedLayouts: _rejected.ToArray(), ExplicitArrange: explicitArrange, GestureAnchor: anchor);
    }

    public bool Requested(IReadOnlyList<WindowSnapshot> before, IntentLayoutPlan plan, DateTimeOffset now, bool explicitArrange = false,
        TaskLayoutContext? context = null)
    {
        if (plan.Moves.Count == 0 && plan.Layers.Count == 0)
        {
            // 开启诊断时跳过搜索也会输出一条 keep，不能用它发起新的原位确认。
            if (_pending != null || _pendingTask != null || !CanPreserveTask(context) ||
                context!.VerifiedRepeat || context.VerifiedTaskRepeat ||
                context.Focus is not { Main: not 0 } focus) return false;
            var kept = plan.Groups.FirstOrDefault(g => g.Selected == "keep" && g.Handles.Contains(focus.Main));
            if (kept == null) return false;
            _pendingTask = PrepareTask(before, [], context, kept.Handles, verifyKeep: true);
            return _pendingTask != null;
        }
        _lastRequestWasExplicit = explicitArrange;
        var placed = Project(before, plan);
        _lastRequestUsedGesture = !explicitArrange && _gesture is { } g && now - _gestureTime <= GestureLifetime &&
            before.Any(w => w.Handle == g.WindowHandle && (g.ProcessId == 0 || g.ProcessId == w.ProcessId) && w.IsForeground &&
                (w.VisualRect == g.EndRect || w.VisualRect == _assistedGestureFrame));
        if (_lastRequestUsedGesture) _assistedGestureFrame = placed.First(w => w.Handle == _gesture!.WindowHandle).VisualRect;
        _pending = placed; _pendingRequest = null; _verified = null; _appliedTime = now;
        var changed = plan.Moves.Where(m => m.TargetVisualRect != m.Window.VisualRect)
            .Select(m => m.Window.Handle).Concat(plan.Layers.SelectMany(l => l.FrontToBack.Select(w => w.Handle))).ToHashSet();
        _pendingGroups = plan.Groups.Where(g => g.Handles.Any(changed.Contains))
            .Select(g => new FeedbackGroup(LayoutKey(placed.Where(w => g.Handles.Contains(w.Handle))),
                g.Handles.Where(changed.Contains).ToArray())).ToArray();
        _pendingTask = null;
        if (context?.Focus is { Main: not 0 } active)
        {
            var group = plan.Groups.Where(g => g.Handles.Contains(active.Main) && g.Handles.Any(changed.Contains))
                .OrderByDescending(g => g.Handles.Length).FirstOrDefault();
            _pendingTask = PrepareTask(placed, plan.Layers, context, context.VerifiedTaskMembers ?? group?.Handles ?? []);
            if (_pendingTask?.Members.Any(w => changed.Contains(w.Handle)) != true) _pendingTask = null;
        }
        return true;
    }

    private static PendingTask? PrepareTask(IReadOnlyList<WindowSnapshot> desktop, IReadOnlyList<WindowLayerOrder> layers,
        TaskLayoutContext context, nint[] group, bool verifyKeep = false)
    {
        var focus = context.Focus!;
        // 规划器可以从当时可见的证据中补出对照窗。把真正参与摆放的工作组和同一任务的焦点证据一起核验。
        var known = TaskHandles(focus).ToHashSet();
        var taskHandles = known.Concat(group).ToHashSet();
        var members = desktop.Where(w => taskHandles.Contains(w.Handle)).OrderBy(w => w.Handle).ToArray();
        var main = members.FirstOrDefault(w => w.Handle == focus.Main);
        if (main == null || members.Length != taskHandles.Count || members.Any(w => !w.IsManageable || w.IsTopmost || !SameDisplay(w, main)))
            return null;
        var local = LocalSurfaces(desktop, main);
        if (verifyKeep)
        {
            // 保持原位也要核对真实桌面。可读性不足的旁窗仍列入本屏变化检查，但不足以作为已就绪的任务成员。
            var exposed = MeasureTask(members, desktop);
            if (exposed.Any(p => known.Contains(p.Window.Handle) && !Readable(p.Window, p.Exposure))) return null;
            members = exposed.Where(p => Readable(p.Window, p.Exposure)).Select(p => p.Window).ToArray();
            if (members.Length == 1 && local.Count(w => w.IsManageable) > 1) return null;
        }
        // 只标记因共同使用证据不足而保留的两栏。已经实际摆过的桌面不随输入分数反复打开。
        bool weakKeep = verifyKeep && members.Length == 2 &&
            members.Any(w => w.Handle != main.Handle && IntentLayoutPlanner.OverlappingColumns(main, w) &&
                !context.HasSharedView(w.Handle));
        return new(members, local, Display(context, main),
            layers.Where(l => l.FrontToBack.Any(w => taskHandles.Contains(w.Handle))).ToArray(), weakKeep);
    }

    public void Verify(IReadOnlyList<WindowSnapshot> actual)
    {
        int tolerance = _pending == null ? 0 : 3;
        // Match the native journal's three-pixel settling tolerance once, then anchor the
        // exact observed geometry. Later one-pixel user changes still invalidate reuse.
        if (_pending != null)
        {
            var matches = _pending.Length == actual.Count && _pending.All(expected => actual.Any(w =>
                WindowStateRules.Matches(expected, w, expected.VisualRect) &&
                w.ZOrder == expected.ZOrder && w.IsForeground == expected.IsForeground));
            _verified = matches ? Fingerprint(actual) : null;
            _pending = null;
        }
        if (_pendingTask is not { } task) return;
        _pendingTask = null;
        var observed = task.Members.Select(expected => actual.FirstOrDefault(w =>
            SameSurface(expected, w, tolerance))).OfType<WindowSnapshot>().ToArray();
        // 只采用原生回执。焦点或无关显示器的顺序可在确认期间变化，实际依赖的组内层级仍须兑现。
        if (observed.Length != task.Members.Length ||
            !SameLocalSurfaces(task.Surfaces, LocalSurfaces(actual, observed[0]), tolerance) ||
            !task.Layers.All(l => WindowLayerSafety.MatchesOrder(l, actual))) return;
        var exposures = MeasureTask(observed, actual);
        if (!exposures.All(p => Readable(p.Window, p.Exposure))) return;
        _settledTasks.RemoveAll(t => t.Members.Select(p => p.Window.Handle).SequenceEqual(observed.Select(w => w.Handle)));
        if (_settledTasks.Count >= 16) _settledTasks.RemoveAt(0);
        _settledTasks.Add(new(exposures, LocalSurfaces(actual, observed[0]), task.Display, task.WeakKeep));
    }

    internal TaskLayoutContext PreserveVerifiedTask(IReadOnlyList<WindowSnapshot> desktop, TaskLayoutContext context)
    {
        if (!CanPreserveTask(context) || context.Focus is not { Main: not 0 } focus) return context;
        var front = desktop.FirstOrDefault(w => w.IsForeground && w.Handle == focus.Main);
        if (front == null) return context;
        var local = LocalSurfaces(desktop, front);
        var active = TaskHandles(focus).ToArray();
        for (int i = _settledTasks.Count - 1; i >= 0; i--)
        {
            var settled = _settledTasks[i];
            if (!settled.Members.Any(p => p.Window.Handle == front.Handle)) continue;
            // 只有离开证据才允许缩小记忆。下方仍逐一核对余下窗口的身份、像素、可读性和任务成员。
            if (context.Decision.Occasion == LayoutOccasion.Departure && local.Length < settled.Surfaces.Length)
            {
                var retired = settled.Surfaces.Where(w => !desktop.Any(d => d.Handle == w.Handle)).Select(w => w.Handle).ToHashSet();
                if (retired.Count > 0) _settledTasks[i] = settled = Without(settled, retired);
            }
            var members = settled.Members.Select(p => desktop.FirstOrDefault(w => SameSurface(p.Window, w, 0)))
                .OfType<WindowSnapshot>().ToArray();
            if (members.Length != settled.Members.Length || settled.Display != Display(context, front) ||
                !SameLocalSurfaces(settled.Surfaces, local, 0))
            {
                _settledTasks.RemoveAt(i);
                continue;
            }
            if (active.Any(h => !members.Any(w => w.Handle == h))) continue;
            if (settled.WeakKeep && members.Length == 2 && context.PairPlanningEnabled &&
                context.Decision.Occasion is LayoutOccasion.Switch or LayoutOccasion.Structural &&
                members.Any(w => w.Handle != front.Handle && context.HasSharedView(w.Handle)))
                return context;
            var current = MeasureTask(members, desktop);
            // 焦点、输入强度和主副角色会自然互换。只有实际可读面积或受保护内容的损失才让普通的 Z 序变动重新求解。
            if (current.Zip(settled.Members).All(p => StillReadable(p.Second, p.First, context)))
                return context with { VerifiedTaskRepeat = true, VerifiedTaskMembers = members.Select(w => w.Handle).ToArray() };
        }
        return context;
    }

    private static bool CanPreserveTask(TaskLayoutContext? context) => context is
        { IsWorkspaceObservation: true, ExplicitArrange: false, AllowGestureAssist: false, FirstPlacementWindow: 0, LocalPlacementWindow: 0 } &&
        context.Focus?.OpeningResidentLeft == null;

    private static bool SameDisplay(WindowSnapshot a, WindowSnapshot b) => a.MonitorHandle == b.MonitorHandle && a.WorkArea == b.WorkArea;
    private static TaskDisplay? Display(TaskLayoutContext context, WindowSnapshot w) => context.Displays?.FirstOrDefault(d =>
        d.Monitor == w.MonitorHandle && d.WorkArea == w.WorkArea);
    private static bool SameSurface(WindowSnapshot old, WindowSnapshot current, int tolerance) =>
        old.SurfaceState == current.SurfaceState && WindowStateRules.Matches(old, current, old.VisualRect, tolerance);
    private static IEnumerable<nint> TaskHandles(LayoutFocus focus) =>
        new[] { focus.Main, focus.Companion }.Concat(focus.NavigationAncestors ?? []).Where(h => h != 0);

    private static WindowSnapshot[] LocalSurfaces(IReadOnlyList<WindowSnapshot> desktop, WindowSnapshot w) =>
        desktop.Where(p => SameDisplay(p, w) && (p.IsManageable || p.SurfaceState != null)).OrderBy(p => p.Handle).ToArray();

    private static bool SameLocalSurfaces(WindowSnapshot[] expected, WindowSnapshot[] actual, int tolerance) =>
        expected.Length == actual.Length && expected.Zip(actual).All(p => SameSurface(p.First, p.Second, tolerance));

    private static TaskExposure[] MeasureTask(WindowSnapshot[] members, IReadOnlyList<WindowSnapshot> desktop) =>
        members.Select(w =>
        {
            var front = desktop.Where(p => p.ZOrder < w.ZOrder && !p.VisualRect.Intersect(w.VisualRect).IsEmpty).ToArray();
            var covers = front.Select(p => p.VisualRect).ToArray();
            OcclusionMetrics.Exposure Measure(IEnumerable<RectI> blockers) => IntentLayoutPlanner.ScreenExposure(
                w.VisualRect, blockers, w.WorkArea, w.Dpi);
            return new TaskExposure(w, Measure(covers),
                Measure(front.Where(p => !members.Any(m => m.Handle == p.Handle)).Select(p => p.VisualRect)), covers);
        }).ToArray();

    private static bool StillReadable(TaskExposure prior, TaskExposure current, TaskLayoutContext context)
    {
        var w = current.Window;
        // 相同任务成员可以自然遮住对方的一点边缘。大块正文或独立遮挡的损失另算，避免掩盖一个看似普通的层级变化。
        return Readable(w, current.Exposure) &&
            current.Exposure.CenterVisible >= prior.Exposure.CenterVisible - .25 &&
            current.External.CenterVisible >= prior.External.CenterVisible - .15 &&
            current.External.Visible >= prior.External.Visible - .15 &&
            IntentLayoutPlanner.RegionsPreserved(prior.Window.VisualRect, w.VisualRect, prior.Covers, current.Covers,
                w.WorkArea, IntentLayoutPlanner.ProtectedRegions(w, context));
    }

    private static bool Readable(WindowSnapshot w, OcclusionMetrics.Exposure exposed)
    {
        var box = w.VisualRect;
        double scale = (w.Dpi == 0 ? 96 : w.Dpi) / 96d;
        // 这里检查已用空间是否还连续可读，沿用标题带/正文带测量。留给边缘遮挡一定余量，窄工具窗按其实际宽度判断。
        return box.Width >= Math.Min(320 * scale, w.WorkArea.Width * .30) && box.Height >= Math.Min(220 * scale, w.WorkArea.Height * .30) &&
            exposed.Visible >= .65 && exposed.CenterVisible >= .70 && exposed.AccessWidth >= Math.Min(140 * scale, .70 * box.Width) &&
            exposed.UsefulWidth >= Math.Min(480 * scale, .70 * box.Width) && exposed.UsefulHeight(box) >= .55 * box.Height;
    }

    public void RejectExplicitly(IEnumerable<nint>? restoredHandles = null)
    {
        var restored = restoredHandles?.ToHashSet();
        foreach (var group in _pendingGroups)
        {
            // A skipped/partial undo must not label a complete, untouched group as rejected.
            if (restored is not null && !group.ChangedHandles.All(restored.Contains)) continue;
            if (!_rejected.Contains(group.Layout)) _rejected.Enqueue(group.Layout);
            while (_rejected.Count > 32) _rejected.Dequeue();
        }
        _pendingGroups = []; Invalidate();
    }

    private sealed record FeedbackGroup(string Layout, nint[] ChangedHandles);

    private sealed record TaskExposure(WindowSnapshot Window, OcclusionMetrics.Exposure Exposure,
        OcclusionMetrics.Exposure External, RectI[] Covers);
    private sealed record PendingTask(WindowSnapshot[] Members, WindowSnapshot[] Surfaces, TaskDisplay? Display, WindowLayerOrder[] Layers, bool WeakKeep);
    private sealed record SettledTask(TaskExposure[] Members, WindowSnapshot[] Surfaces, TaskDisplay? Display, bool WeakKeep);

    internal void InvalidateExactRepeat() => _verified = null;
    internal void CancelVerification(string? request = null)
    {
        if (request != null && _pendingRequest != request) return;
        _pending = null; _pendingTask = null; _pendingRequest = null;
    }

    internal void BindRequest(string? request)
    {
        if (request == null) CancelVerification();
        else _pendingRequest = request;
    }

    internal void VerifyRequest(string request, IReadOnlyList<WindowSnapshot> actual)
    {
        if (_pendingRequest != request) return;
        Verify(actual);
        _pendingRequest = null;
    }

    // 日志的 kept-original 只描述“没有提交”。先确认这是规划器主动保留的请求，
    // 再让 Verify 用零像素容差检查同一批窗口和实际可读性。失败或中断不能变成可复用的任务。
    internal void CompleteRequest(LayoutRunObservation receipt, IReadOnlyList<WindowSnapshot> actual)
    {
        if (_pendingRequest != receipt.RequestId) return;
        bool submitted = receipt.Targets.Length != 0 || receipt.Layers.Length != 0;
        bool eligible = receipt.Actual is { Truncated: false } && !receipt.Before.Truncated &&
            receipt.SubmitGuard == null && receipt.SubmissionFailures is not { Length: > 0 } &&
            (submitted
                ? _pending != null && receipt.Outcome == "observed-match" &&
                    (receipt.MinimizeTarget == null || receipt.MinimizeVerified == true)
                : _pending == null && _pendingTask != null && receipt.Outcome == "kept-original" &&
                    receipt.MinimizeTarget == null && receipt.Proposal is not ({ Targets.Length: > 0 } or { Layers.Length: > 0 }));
        if (eligible) VerifyRequest(receipt.RequestId, actual);
        else CancelVerification(receipt.RequestId);
    }

    public void Invalidate() { CancelVerification(); _verified = null; _settledTasks.Clear(); }

    internal void Retire(nint handle)
    {
        _verified = null;
        if (_pendingTask?.Surfaces.Any(w => w.Handle == handle) == true ||
            _pending?.Any(w => w.Handle == handle) == true) CancelVerification();
        // 销毁后立即删除该实例，即使同进程下一刻复用 HWND 也只能算新成员。
        for (int i = _settledTasks.Count - 1; i >= 0; i--)
        {
            if (!_settledTasks[i].Surfaces.Any(w => w.Handle == handle)) continue;
            var remaining = Without(_settledTasks[i], [handle]);
            if (remaining.Members.Length == 0) _settledTasks.RemoveAt(i);
            else _settledTasks[i] = remaining;
        }
    }

    private static SettledTask Without(SettledTask task, HashSet<nint> retired) => task with
    {
        Members = task.Members.Where(p => !retired.Contains(p.Window.Handle)).ToArray(),
        Surfaces = task.Surfaces.Where(w => !retired.Contains(w.Handle)).ToArray()
    };

    public static string LayoutKey(IEnumerable<WindowSnapshot> windows) => string.Join(";",
        windows.OrderBy(w => w.Handle).Select(w => $"{w.Handle}:{w.ProcessId}:{w.WorkArea}:{w.Dpi}:{w.VisualRect}:{w.ZOrder}"));

    private static string Fingerprint(IEnumerable<WindowSnapshot> windows) => string.Join(";",
        windows.OrderBy(w => w.Handle).Select(w =>
            $"{w.Handle}:{w.ProcessId}:{w.MonitorHandle}:{w.WorkArea}:{w.Dpi}:{w.VisualRect}:{w.ZOrder}:{w.IsForeground}:{w.IsTopmost}:{w.IsManageable}:{w.IsResizable}:{w.FrameInsets}"));

    internal static WindowSnapshot[] Project(IReadOnlyList<WindowSnapshot> before, IntentLayoutPlan plan)
    {
        var rects = plan.Moves.ToDictionary(m => m.Window.Handle, m => m.TargetVisualRect);
        var ranks = before.ToDictionary(w => w.Handle, w => w.ZOrder);
        foreach (var layer in plan.Layers)
        {
            var slots = layer.FrontToBack.Select(w => ranks[w.Handle]).Order().ToArray();
            for (var i = 0; i < slots.Length; i++) ranks[layer.FrontToBack[i].Handle] = slots[i];
        }
        return before.Select(w => w with { VisualRect = rects.GetValueOrDefault(w.Handle, w.VisualRect),
            ZOrder = ranks[w.Handle] }).ToArray();
    }
}
