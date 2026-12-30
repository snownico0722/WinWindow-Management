namespace NeatWin.Core;

// 相同程序在独立编辑、双窗协作和游戏旁监看时可以采用不同的底层取舍。规则顺序即优先级，每次只覆盖一个场景。
// Version 8 新增 ReferenceApps 数组，支持在 16:9 桌面上同时约束两扇及以上后台参照窗（如编辑器+文档+终端三窗协同）。
public sealed record LayoutScene(string Id, string Trigger, string[]? ForegroundApps = null,
    string? ReferenceApp = null, int? MinWindows = null, int? MaxWindows = null, double MinVisible = .10,
    double? MaxVisibleLoss = null, SceneWeights? Weights = null, bool? AllowResize = null, bool ReconsiderSettled = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Intent = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ForegroundUse = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ReferenceUse = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string[]? ReferenceApps = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? WorkspaceEvent = null)
{
    internal int SessionSize { get; init; }
    internal bool HasSemanticFields => Intent != null || ForegroundUse != null || ReferenceUse != null;
    internal bool HasV8Fields => ReferenceApps != null;
    internal bool HasAnyReference => ReferenceApp != null || ReferenceApps is { Length: > 0 };

    internal bool IsValid()
    {
        static bool Key(string? key) => key is { Length: 24 } && key.All(char.IsAsciiHexDigit);
        bool validRefs = ReferenceApps == null || (ReferenceApp == null && ReferenceApps is { Length: >= 1 and <= 8 } &&
            ReferenceApps.All(Key) && ReferenceApps.Distinct(StringComparer.OrdinalIgnoreCase).Count() == ReferenceApps.Length);
        return Id is { Length: > 0 and <= 64 } && Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
            Trigger is "workspace" or "gesture" or "explicit" &&
            (WorkspaceEvent == null || Trigger == "workspace" && WorkspaceEvent is "opening" or "ongoing") &&
            (ForegroundApps == null || ForegroundApps is { Length: > 0 and <= 64 } && ForegroundApps.All(Key)) &&
            (ReferenceApp == null || Key(ReferenceApp)) && validRefs &&
            (MinWindows is null or >= 1 and <= 128) &&
            (MaxWindows is null or >= 1 and <= 128) && !(MinWindows > MaxWindows) &&
            MinVisible is >= 0 and <= 1 && (MaxVisibleLoss == null || HasAnyReference && MaxVisibleLoss is >= 0 and <= 1) &&
            (Intent is null or "read-together" or "keep-in-view" or "alternate") &&
            (Intent == null && ReferenceUse == null || HasAnyReference) &&
            (Intent is not ("read-together" or "alternate") || ReferenceApps is not { Length: > 1 }) &&
            (ForegroundUse == null || CompiledLayoutRules.IsInstanceUse(ForegroundUse)) &&
            (ReferenceUse == null || CompiledLayoutRules.IsInstanceUse(ReferenceUse)) &&
            (Weights?.Valid ?? true) && (Intent != null || Weights != null || AllowResize != null || ReconsiderSettled || MaxVisibleLoss != null);
    }
}

public sealed record SceneWeights(double Information = 1, double Switching = 1, double Continuity = 1,
    double Reflow = 1, double Personal = 1, double Intervention = 1, double Interruption = 1)
{
    internal bool Valid => new[] { Information, Switching, Continuity, Reflow, Personal, Interruption }.All(v => v is >= 0 and <= 8)
        && Intervention is >= .125 and <= 8;
    internal TaskCostBreakdown Apply(TaskCostBreakdown cost) => cost with
    {
        InformationLoss = cost.InformationLoss * Information, Switching = cost.Switching * Switching,
        Continuity = cost.Continuity * Continuity, Reflow = cost.Reflow * Reflow,
        Interruption = cost.Interruption * Interruption,
        PersonalPlacement = cost.PersonalPlacement * Personal, PairPlacement = cost.PairPlacement * Personal,
    };
}

public sealed record SceneEffect(string Rule, int? SubjectId, double? BeforeVisible, double? AfterVisible,
    double? LostVisible, double? MaxLoss);

// 几何记录看不到视线。用整理前确实露出的屏幕区域作基准，下一次用户松手则以新的现场重新计算。
// 按完整 Z 序求遮挡并集；重复遮住同一像素的三个窗口只能计一次。面积始终以原窗口归一，缩小窗口不会制造“可见率提升”。
internal sealed class ReferenceExposure
{
    internal WindowSnapshot Window { get; }
    internal string Rule { get; }
    internal double Limit { get; }
    private readonly List<RectI> _exposed;
    internal double Before { get; }
    internal RectI ExposedBounds { get; }

    internal ReferenceExposure(WindowSnapshot w, IReadOnlyList<WindowSnapshot> desktop, string rule, double limit)
    {
        Window = w; Rule = rule; Limit = limit;
        _exposed = Visible(w.VisualRect, w.ZOrder, desktop, v => v.VisualRect, v => v.ZOrder);
        Before = _exposed.Sum(p => p.Area) / (double)w.VisualRect.Area;
        ExposedBounds = _exposed.Count == 0 ? default : RectI.FromEdges(
            _exposed.Min(r => r.Left), _exposed.Min(r => r.Top), _exposed.Max(r => r.Right), _exposed.Max(r => r.Bottom));
    }

    private List<RectI> Visible(RectI rect, int rank, IReadOnlyList<WindowSnapshot> desktop,
        Func<WindowSnapshot, RectI> box, Func<WindowSnapshot, int> order)
    {
        var clip = rect.Intersect(Window.WorkArea);
        List<RectI> pieces = clip.IsEmpty ? [] : [clip];
        foreach (var front in desktop)
        {
            if (pieces.Count == 0) break;
            var blocker = box(front);
            if (!front.IsLocalTo(Window) && front.Handle != Window.Handle && order(front) < rank && !clip.Intersect(blocker).IsEmpty)
                pieces = RectRegion.Subtract(pieces, blocker, int.MaxValue);
        }
        return pieces;
    }

    // 在允许损失的范围内，少遮住仍有收益。用工作区内的实际面积计价，大窗边缘几个像素不等同于遮住整扇小窗。
    internal double ExposurePrice(double after) =>
        3 * (Math.Sqrt(Before) - Math.Sqrt(Math.Max(0, after))) *
        Math.Min(1, Window.VisualRect.Area / (double)Math.Max(1, Window.WorkArea.Area));

    internal (double After, double Lost) Measure(IReadOnlyList<WindowSnapshot> desktop,
        Func<WindowSnapshot, RectI> box, Func<WindowSnapshot, int> order)
    {
        var subject = desktop.FirstOrDefault(w => w.Handle == Window.Handle);
        if (subject == null) return (0, Before);
        var rect = box(subject);
        var visible = Visible(rect, order(subject), desktop, box, order);
        long retained = 0;
        foreach (var p in visible)
        foreach (var q in _exposed) retained += p.Intersect(q).Area;
        return (visible.Sum(p => p.Area) / (double)Window.VisualRect.Area,
            Math.Max(0, Before - retained / (double)Window.VisualRect.Area));
    }
}

// 焦点换到新 HWND 不等于视线想换栏。这里描述本次进入工作面的证据，只约束横向，纵向和同侧尺寸仍参与求解。
internal sealed record AttentionLane(WindowSnapshot Front, nint Source, int Side, RectI? Restore = null)
{
    internal static AttentionLane? Resolve(WindowSnapshot front, WindowSnapshot[] peers, TaskLayoutContext ctx)
    {
        if (!ctx.IsWorkspaceObservation || ctx.ExplicitArrange || !front.IsManageable || front.IsTopmost ||
            ctx.Focus is not { } focus || focus.Main != front.Handle || front.VisualRect.IsEmpty) return null;
        var source = peers.FirstOrDefault(w => w.Handle == focus.Companion && w.WorkArea == front.WorkArea);
        if (ctx.Attention?.GetValueOrDefault(front.Handle)?.RestoreFrame is { IsEmpty: false } restore)
            return new(front, 0, AttentionLayout.HorizontalSide(restore, front.WorkArea), restore);
        int side = ctx.OriginSide;
        if (side == 0 && source != null)
            side = AttentionLayout.HorizontalSide(source.VisualRect, front.WorkArea);
        int current = AttentionLayout.HorizontalSide(front.VisualRect, front.WorkArea);
        // 新窗本来就在另一侧时，可能是用户点到了那里。保留它的原生落点，不反向拉回来源一侧。
        if (side is not (-1 or 1) || current == -side || current == 0 && source != null &&
            AttentionLayout.IsCentralStack(front.VisualRect, source.VisualRect, front.WorkArea)) return null;
        if (source == null && ctx.OriginSide == 0) return null;
        if (source != null && focus.Navigation is not { Length: > 0 })
        {
            // 宽窗已横跨中线，且两窗中心本来错开，展开可恢复被它盖掉的大块原工作面。
            // 这种开窗和在原栏叠出一个新窗口有不同的空间证据；知识来自两窗几何，对左右镜像同样成立。
            var area = front.WorkArea;
            var a = front.VisualRect.Intersect(area);
            var b = source.VisualRect.Intersect(area);
            double separation = side * ((b.X + b.Width / 2d) - (a.X + a.Width / 2d));
            if (current == 0 && focus.OpeningResidentLeft.HasValue && a.Width >= area.Width * .60 &&
                separation >= area.Width * .16 && a.Intersect(b).Area >= b.Area * .60) return null;
            bool matches(nint a, nint b) => a == front.Handle && b == source.Handle || b == front.Handle && a == source.Handle;
            // 单次切换和某个程序惯常靠左都不授权分栏。两窗明确联合观看、在这对窗口已建立的方向规则，
            // 或反复切换且双方均有直接操作，才让全局求解重新比较横向转移的收益。
            int freeOuter = Math.Max(Math.Min(a.Left, b.Left) - area.Left, area.Right - Math.Max(a.Right, b.Right));
            bool staggeredSevereOverlap = focus.Switches >= 2 && Math.Abs((a.X + a.Width / 2d) - (b.X + b.Width / 2d)) >= area.Width * .13 &&
                a.Intersect(b).Area >= Math.Min(a.Area, b.Area) * .45 && freeOuter >= area.Width * .18;
            // 两个独立任务已经反复切换，来源窗正文几乎全被盖住，而外侧足够完整放下一窗。
            // 此时同侧约束会挡住单窗解困。七成是保守经验起点，不用程序名或历史方向决定是否放行。
            bool blockedPair = focus.IsConfirmedWorkingPair && a.Intersect(b).Area >= b.Area * .70 &&
                freeOuter >= Math.Min(a.Width, b.Width) && a.Area > 0 && b.Area > 0;
            if (staggeredSevereOverlap || blockedPair ||
                ctx.PairHints?.Any(h => h.Relation == TaskRelation.JointView && matches(h.First, h.Second)) == true ||
                focus.Evidence == "recent-switch-pair" && focus.Switches >= 2 &&
                (ctx.RulePairs?.Any(p => !p.OnlyWhenPaired && p.FirstSide != "either" && matches(p.First, p.Second)) == true ||
                 focus.Switches >= 3 && ctx.Attention?.GetValueOrDefault(front.Handle)?.Input >= .35 &&
                 ctx.Attention?.GetValueOrDefault(source.Handle)?.Input >= .35)) return null;
        }
        return new(front, source?.Handle ?? 0, side);
    }

    internal bool Allows(WindowSnapshot window, RectI target)
    {
        if (window.Handle != Front.Handle && window.Handle != Source || target == window.VisualRect) return true;
        var area = window.WorkArea;
        var frame = window.VisualRect;
        // 屏外救回必须可达。原来已在中线附近的窗可以留在中线；靠侧的窗则应继续留在同侧阅读。
        if (frame.Intersect(area).Area < frame.Area * .65 || frame.Top < area.Top || frame.Top >= area.Bottom) return true;
        int old = AttentionLayout.HorizontalSide(frame, area), next = AttentionLayout.HorizontalSide(target, area);
        if (Restore != null)
        {
            // 应用可能在另一栏恢复。允许原位，也允许向记忆里的位置靠近；禁止再次横跨到更远的方向。
            if (old == Side) return next == Side;
            if (next == Side) return true;
            static double Center(RectI r) => r.X + r.Width / 2d;
            return Math.Abs(Center(target) - Center(Restore.Value)) <= Math.Abs(Center(frame) - Center(Restore.Value));
        }
        if (window.Handle == Source && old != Side) return true;
        return old == Side ? next == Side : next != -Side;
    }
}

internal sealed record ActiveLayoutScene(LayoutScene? Settings, nint Monitor, ReferenceExposure[] References, int WorkingSide = 0,
    AttentionLane? Lane = null, nint IntentReference = 0)
{
    internal static ActiveLayoutScene? Resolve(IReadOnlyList<WindowSnapshot> desktop, TaskLayoutContext ctx, bool includeDefaults = true)
    {
        var front = desktop.FirstOrDefault(w => w.IsForeground);
        if (front == null || front.WorkArea.IsEmpty) return null;
        var trigger = ctx.ExplicitArrange ? "explicit" : ctx.IsWorkspaceObservation ? "workspace" :
            ctx.AllowGestureAssist && ctx.GestureAnchor != 0 ? "gesture" : null;
        if (trigger == null) return null;
        var display = desktop.Where(w => w.MonitorHandle == front.MonitorHandle &&
            (w.IsManageable || w.SurfaceState != null) && !w.VisualRect.IsEmpty).ToArray();
        var peers = display.Where(w => w.Handle != front.Handle && !w.IsTopmost && w.ZOrder > front.ZOrder).ToArray();
        var guards = new List<ReferenceExposure>();
        LayoutScene? match = null;
        nint intentReference = 0;
        foreach (var rule in ctx.Rules?.Scenes ?? [])
        {
            if (rule.WorkspaceEvent != null && rule.WorkspaceEvent != ctx.WorkspaceEvent) continue;
            if (rule.ForegroundUse != null && rule.ForegroundUse != ctx.InstanceUses?.GetValueOrDefault(front.Handle)) continue;
            if (rule.Trigger != trigger || display.Length < rule.MinWindows || display.Length > rule.MaxWindows ||
                rule.ForegroundApps != null && !rule.ForegroundApps.Contains(ctx.AppKeys?.GetValueOrDefault(front.Handle), StringComparer.OrdinalIgnoreCase))
                continue;
            string[]? requiredRefs = rule.ReferenceApps ?? (rule.ReferenceApp != null ? [rule.ReferenceApp] : null);
            if (requiredRefs != null)
            {
                var matchedExposures = new List<ReferenceExposure>(requiredRefs.Length);
                bool allMatched = true;
                foreach (var refKey in requiredRefs)
                {
                    var matches = peers.Where(w => refKey.Equals(ctx.AppKeys?.GetValueOrDefault(w.Handle), StringComparison.OrdinalIgnoreCase) &&
                        (rule.ReferenceUse == null || rule.ReferenceUse == ctx.InstanceUses?.GetValueOrDefault(w.Handle))).Take(2).ToArray();
                    if (matches.Length != 1 || rule.Intent is "read-together" or "alternate" &&
                        (!front.IsManageable || !matches[0].IsManageable))
                    { allMatched = false; break; }
                    var reference = new ReferenceExposure(matches[0], desktop, rule.Id, rule.MaxVisibleLoss ?? (rule.Intent == "keep-in-view" ? .10 : 1));
                    if (reference.Before <= 0 || reference.Before < rule.MinVisible)
                    { allMatched = false; break; }
                    matchedExposures.Add(reference);
                }
                if (!allMatched) continue;
                if (rule.MaxVisibleLoss.HasValue || rule.Intent == "keep-in-view") guards.AddRange(matchedExposures);
                if (rule.Intent != null && matchedExposures.Count == 1) intentReference = matchedExposures[0].Window.Handle;
            }
            match = rule;
            break;
        }

        // 焦点只说明这一轮在用谁。第三扇窗占着另一栏时，即使很久没点，它露出的正文也是实际使用中的桌面空间。
        // 松手后也按此刻的可见区域起算，否则只保住刚拖过的窗，分栏会把它的搭档推到另一边。
        var interpreted = ApplyPairInstruction(ctx, match, front.Handle, intentReference);
        int workingSide = 0;
        if (includeDefaults && trigger is "workspace" or "gesture" && ctx.Attention != null && front.IsManageable)
        {
            int frontSide = AttentionLayout.HorizontalSide(front.VisualRect, front.WorkArea);
            foreach (var w in peers)
            {
                if (w.Handle == ctx.VideoHint?.WindowHandle || w.VisualRect.Intersect(front.WorkArea).Area < front.WorkArea.Area * .18) continue;
                bool opposite = frontSide != 0 && w.WorkArea == front.WorkArea && w.Owner == 0 && w.IsManageable &&
                    w.Handle != interpreted.Focus?.Companion && AttentionLayout.HorizontalSide(w.VisualRect, front.WorkArea) == -frontSide;
                var hint = ctx.WindowHints?.FirstOrDefault(h => h.Handle == w.Handle);
                var history = ctx.Attention.GetValueOrDefault(w.Handle);
                bool fixedSurface = !w.IsManageable && w.SurfaceState is "maximized" or "fullscreen";
                bool recentlyUsed = interpreted.Focus?.Companion != w.Handle && history is { Dwell: >= .8, Recency: >= .50, Input: >= .25 };
                bool reference = trigger == "workspace" &&
                    (hint?.PassiveVisual == true || hint?.MediaCompanion == true || fixedSurface || recentlyUsed);
                if (!opposite && !reference) continue;
                var occupied = guards.FirstOrDefault(g => g.Window.Handle == w.Handle) ??
                    new ReferenceExposure(w, desktop, opposite && !reference ? "default-occupied-side" : "default-visible-reference", .10);
                // 过滤只露一条边的旧窗。独立可见的面积也得足以构成一块工作面，侧别在线性工作区内镜像计算。
                bool readableSide = opposite && occupied.Before >= .40 &&
                    occupied.Before * w.VisualRect.Area >= front.WorkArea.Area * .10;
                if (readableSide) workingSide = frontSide;
                if ((readableSide || reference && occupied.Before >= .15) && !guards.Contains(occupied))
                    guards.Add(occupied);
            }
        }
        var lane = includeDefaults ? AttentionLane.Resolve(front, peers, interpreted) : null;
        return match == null && guards.Count == 0 && lane == null ? null :
            new(match, front.MonitorHandle, guards.ToArray(), workingSide, lane, intentReference);
    }

    internal bool PrefersGlance(nint window, TaskLayoutContext ctx) =>
        Settings?.Intent == "keep-in-view" &&
        (IntentReference == window || References.Any(r => r.Rule == Settings.Id && r.Window.Handle == window)) &&
        ctx.GeometryOnlyWindow == 0 &&
        ctx.Focus is not { Evidence: "handoff" } && ctx.Focus?.NavigationAncestors is not { Length: > 0 } &&
        ctx.Focus?.Navigation is not { Length: > 0 } &&
        ctx.PairHints?.Any(h => h.Relation != TaskRelation.Automatic && (h.First == window || h.Second == window)) != true;

    internal TaskLayoutContext Interpret(TaskLayoutContext context, nint front) =>
        ApplyPairInstruction(context, Settings, front, IntentReference);

    private static TaskLayoutContext ApplyPairInstruction(TaskLayoutContext ctx, LayoutScene? rule, nint front, nint peer)
    {
        // 明确的任务关系只在唯一参照物上生效。兼看只保护已露出的内容；
        // 导航链、刚摆的窗和当前已有的另一位搭档不能被一条历史场景指令招进新一轮平铺。
        if (rule?.Intent is not ("read-together" or "alternate") || front == 0 || peer == 0 ||
            !ctx.PairPlanningEnabled || ctx.GeometryOnlyWindow != 0 || ctx.Focus is { Navigation.Length: > 0 } ||
            ctx.Focus is { NavigationAncestors.Length: > 0 } || ctx.Focus is { Evidence: "handoff" } ||
            ctx.Focus is { Main: not 0 } focus && (focus.Main != front || focus.Companion != 0 && focus.Companion != peer) ||
            ctx.PairHints?.Any(h => h.Relation != TaskRelation.Automatic && (h.First == front || h.Second == front)) == true)
            return ctx;
        var relation = rule.Intent == "read-together" ? TaskRelation.JointView : TaskRelation.Alternating;
        return ctx with { Focus = new(front, peer, ctx.Focus?.Switches ?? 0, "scene-" + rule.Intent),
            PairHints = [.. ctx.PairHints ?? [], new(front, peer, relation)] };
    }

    internal bool Allows(IReadOnlyList<WindowSnapshot> current, IntentLayoutPlan plan)
    {
        if (plan.Moves.Count == 0 && plan.Layers.Count == 0) return true;
        if (Lane is { } lane && (current.FirstOrDefault(w => w.IsForeground) is not { } front ||
            !WindowStateRules.Matches(lane.Front, front, lane.Front.VisualRect) ||
            plan.Moves.Any(m => !lane.Allows(m.Window, m.TargetVisualRect)))) return false;
        if (References.Length == 0) return true;
        var projected = TaskLayoutSession.Project(current, plan);
        foreach (var g in References)
        {
            // 求解到提交之间其他窗口也会动。参照窗口变更身份/现场时放弃这次旧计划，下一次从用户的新状态起算。
            var live = current.FirstOrDefault(w => w.Handle == g.Window.Handle);
            if (live == null || !WindowStateRules.Matches(g.Window, live, g.Window.VisualRect) ||
                g.Measure(projected, w => w.VisualRect, w => w.ZOrder).Lost > g.Limit + 1e-9) return false;
        }
        return true;
    }

    internal SceneEffect[] Effects(IReadOnlyList<WindowSnapshot> after, Func<nint, int> id)
    {
        var result = new List<SceneEffect>();
        if (Lane != null) result.Add(new(Lane.Restore != null ? "restore-working-frame" : Lane.Side < 0 ? "attention-origin-left" : "attention-origin-right", id(Lane.Front.Handle), null, null, null, null));
        if (Settings != null && References.All(g => g.Rule != Settings.Id))
            result.Add(new(Settings.Id, null, null, null, null, null));
        foreach (var g in References)
        {
            var (visible, lost) = g.Measure(after, w => w.VisualRect, w => w.ZOrder);
            result.Add(new(g.Rule, id(g.Window.Handle), g.Before, visible, lost, g.Limit));
        }
        return result.ToArray();
    }
}
