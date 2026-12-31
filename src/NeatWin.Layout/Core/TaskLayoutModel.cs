namespace NeatWin.Core;

internal static partial class IntentLayoutPlanner
{
    // A known companion may only expose a sliver. Keep the regular automatic working set
    // for unrelated fully covered windows and anchored observation regions.
    private static IReadOnlyList<VisibleWindow> IncludeWorkingCompanion(IReadOnlyList<VisibleWindow> visible,
        IReadOnlyList<WindowSnapshot> desktop, TaskLayoutContext context)
    {
        // 标准档只摆本轮已经充分露出的窗口。其它窗口仍在桌面快照里参与遮挡计算。
        if (context.StandardWorkspace) return visible;
        if (!context.ExplicitArrange && context.Focus is { NavigationAncestors.Length: > 0 } chain &&
            visible.Any(v => v.Window.Handle == chain.Main))
        {
            var visibleHandles = visible.Select(v => v.Window.Handle).ToHashSet();
            if (chain.NavigationAncestors.Any(h => !visibleHandles.Contains(h)))
            {
                var monitorHandle = visible.First(v => v.Window.Handle == chain.Main).Window.MonitorHandle;
                var related = new VisibilityAnalyzer().SelectForManualArrange(desktop, false)
                    .Where(v => v.Window.MonitorHandle == monitorHandle && chain.IsNavigationAncestor(v.Window.Handle) &&
                        !visibleHandles.Contains(v.Window.Handle));
                visible = visible.Concat(related).OrderBy(v => v.Window.ZOrder).ToArray();
            }
        }
        if (!context.UseWorkingPairs || context.ExplicitArrange || context.Focus is not { Main: not 0 } focus ||
            !visible.Any(v => v.Window.Handle == focus.Main) ||
            (focus.Companion != 0 && visible.Any(v => v.Window.Handle == focus.Companion))) return visible;
        if (focus.Companion == 0 && context.RulePairs is not { Length: > 0 } &&
            context.Placement?.Any(p => p.Partner != 0 && p.PositionConfidence >= .4) != true &&
            context.WindowHints?.Any(h => h.MediaCompanion && !h.Anchor) != true) return visible;

        var monitor = visible.First(v => v.Window.Handle == focus.Main).Window.MonitorHandle;
        // 已知搭档可能被前台完整盖住。只为它补入零可见记录，普通后台窗和被固定前景遮住的窗继续留在原位。
        var eligible = new VisibilityAnalyzer().SelectForManualArrange(desktop, false)
            .Where(v => v.Window.MonitorHandle == monitor && (v.VisibleArea > 0 ||
                v.Window.Handle == focus.Companion && context.HasRecentInput(focus.Companion))).ToArray();
        var companion = ResolveWorkingPair(eligible, context).Focus?.Companion ?? 0;
        var peer = eligible.FirstOrDefault(v => v.Window.Handle == companion);
        if (peer == null || visible.Any(v => v.Window.Handle == companion) ||
            context.WindowHints?.Any(h => h.Handle == companion && h.Anchor) == true) return visible;
        return visible.Append(peer).OrderBy(v => v.Window.ZOrder).ToArray();
    }

    internal static TaskLayoutContext ResolveWorkingPair(VisibleWindow[] windows, TaskLayoutContext context)
    {
        if (!context.PairPlanningEnabled || context.Focus is { Companion: not 0 } ||
            context.PairHints?.Any(h => h.Relation != TaskRelation.Automatic) == true) return context;
        var mainHandle = context.Focus?.Main ?? 0;
        var main = windows.FirstOrDefault(v => v.Window.Handle == mainHandle);
        if (main != null)
            windows = windows.Where(v => v.Window.MonitorHandle == main.Window.MonitorHandle &&
                v.Window.WorkArea == main.Window.WorkArea).ToArray();
        // A persistent placement prior needs fresh evidence to participate in this task.
        bool CanJoin(nint handle) => context.Attention == null ||
            handle == mainHandle || context.HasRecentInput(handle);
        var learned = context.Placement?.Where(p => Math.Max(p.PositionConfidence, p.OverlapConfidence) >= .4 && p.Partner != 0 &&
            (mainHandle == 0 || p.Window == mainHandle || p.Partner == mainHandle) &&
            CanJoin(p.Window) && CanJoin(p.Partner) &&
            windows.Any(w => w.Window.Handle == p.Window) && windows.Any(w => w.Window.Handle == p.Partner))
            .OrderByDescending(p => p.Confidence).FirstOrDefault();
        if (learned != null)
        {
            var primary = mainHandle != 0 ? mainHandle : learned.Window;
            var companion = primary == learned.Window ? learned.Partner : learned.Window;
            // 命中同一对窗口时，保留用户主动配置的配对含义。条件方位规则只在已有搭档时生效。
            bool configured = context.RulePairs?.Any(r => !r.OnlyWhenPaired && r.Matches(primary, companion)) == true;
            return context with { Focus = new(primary, companion, 0, configured ? "configured-pair" : "learned-working-pair") };
        }
        var members = windows.Select(w => w.Window.Handle).ToHashSet();
        var rules = context.RulePairs?.Where(r => !r.OnlyWhenPaired && members.Contains(r.First) && members.Contains(r.Second) &&
            CanJoin(r.First) && CanJoin(r.Second) &&
            (mainHandle == 0 || r.First == mainHandle || r.Second == mainHandle)).Take(2).ToArray();
        if (rules is { Length: 1 })
        {
            var rule = rules[0];
            var primary = mainHandle == 0 ? rule.First : mainHandle;
            return context with { Focus = new(primary, primary == rule.First ? rule.Second : rule.First, 0, "configured-pair") };
        }
        // 先看与当前主窗的实际往返。多个搭档都成立时保留歧义，避免较近的普通窗挤掉远处的搭档。
        if (main != null && context.Attention != null && context.Focus != null)
        {
            var candidates = windows.Where(v => v.Window.Handle != mainHandle && v.Window.IsManageable &&
                v.VisibleArea > 0 && context.WindowHints?.Any(h => h.Handle == v.Window.Handle && h.Anchor) != true &&
                context.Attention.GetValueOrDefault(v.Window.Handle) is { Weight: >= .35 }).ToArray();
            var references = candidates.Where(v => context.Attention[v.Window.Handle].SharedUse >= .35).Take(2).ToArray();
            if (references.Length == 0)
                references = candidates.Where(v => IsVisibleReference(main, v, context.Attention[v.Window.Handle])).Take(2).ToArray();
            if (references.Length == 1)
                return context with { Focus = new(mainHandle, references[0].Window.Handle, context.Focus.Switches, "visible-reference") };
        }
        bool IsVisibleReference(VisibleWindow primary, VisibleWindow other, LayoutAttention recent)
        {
            if (context.GestureAnchor != 0 && !context.HasRecentInput(other.Window.Handle)) return false;
            var a = primary.Window.VisualRect; var b = other.Window.VisualRect;
            double overlapRatio = a.Intersect(b).Area / (double)Math.Max(1, Math.Min(a.Area, b.Area));
            double coVisible = Math.Min(primary.VisibleRatio, other.VisibleRatio) * (1 - overlapRatio);
            double activity = Math.Max(recent.Input, recent.Dwell * recent.Recency);
            // 两窗没有足够往返时，才用共同露出、距离与实际使用推测参照。刚被盖住的活跃窗也可能需要重新露出。
            bool freshlyOccludedActivePeer = context.IsWorkspaceObservation && context.GestureAnchor == 0 &&
                (recent.RecentSystemPlacement <= 0 || recent.Association >= .35) &&
                recent.Weight >= .75 && recent.Input >= .50 &&
                other.VisibleRatio is >= .15 and <= .52 && overlapRatio >= .40;
            return freshlyOccludedActivePeer || coVisible * TaskAffinity(primary.Window, other.Window, context) * activity >= .35;
        }
        // 兼看窗不一定有鼠标输入。只有当前已经露出、与主窗分处两侧且互相遮挡时，
        // 才允许直接的观看证据补足输入。多个可能的搭档仍保留歧义。
        bool VisibleBesideMain(nint handle) => main != null && windows.Any(v => v.Window.Handle == handle &&
            v.Window.IsManageable && !v.Window.IsTopmost && v.VisibleRatio >= .35 &&
            OverlappingColumns(main.Window, v.Window));
        var passive = context.WindowHints?.Where(h => !h.Anchor && h.Handle != mainHandle && members.Contains(h.Handle) &&
            (h.MediaCompanion && CanJoin(h.Handle) ||
             (h.MediaCompanion || h.PassiveVisual) && VisibleBesideMain(h.Handle))).Take(2).ToArray();
        if (mainHandle != 0 && members.Contains(mainHandle) && passive is { Length: 1 })
            return context with { Focus = new(mainHandle, passive[0].Handle, 0, "visible-media-pair") };
        return context;
    }

    private static bool CoversHalfOfRear(RectI front, RectI rear) =>
        front.Intersect(rear).Area >= rear.Area * .50;

    private static RectI InnerEdgeOverlap(RectI first, RectI second)
    {
        if (first.Left > second.Left) (first, second) = (second, first);
        return first.Left < second.Left && first.Right < second.Right && first.VerticalOverlapRatio(second) >= .50
            ? first.Intersect(second) : default;
    }

    internal static bool OverlappingColumns(WindowSnapshot first, WindowSnapshot second)
    {
        var area = first.WorkArea;
        var a = first.VisualRect;
        var b = second.VisualRect;
        return second.WorkArea == area &&
            AttentionLayout.HorizontalSide(a, area) * AttentionLayout.HorizontalSide(b, area) < 0 &&
            !InnerEdgeOverlap(a, b).IsEmpty;
    }

    // Off-screen pixels must never earn visible-information utility.
    internal static OcclusionMetrics.Exposure ScreenExposure(RectI rect, IEnumerable<RectI> occluders,
        RectI area, uint dpi, double[]? cellWeights = null, MouseHabitProfile? mouse = null, PointI? pointer = null)
    {
        if (rect.Left >= area.Left && rect.Top >= area.Top && rect.Right <= area.Right && rect.Bottom <= area.Bottom)
            return OcclusionMetrics.Measure(rect, occluders, dpi, cellWeights, mouse, pointer);
        var blockers = occluders.ToList();
        if (rect.Left < area.Left) blockers.Add(RectI.FromEdges(rect.Left, rect.Top, area.Left, rect.Bottom));
        if (rect.Right > area.Right) blockers.Add(RectI.FromEdges(area.Right, rect.Top, rect.Right, rect.Bottom));
        if (rect.Top < area.Top) blockers.Add(RectI.FromEdges(rect.Left, rect.Top, rect.Right, area.Top));
        if (rect.Bottom > area.Bottom) blockers.Add(RectI.FromEdges(rect.Left, area.Bottom, rect.Right, rect.Bottom));
        return OcclusionMetrics.Measure(rect, blockers, dpi, cellWeights, mouse, pointer);
    }

    private static (int Left, int Right) BleedBudget(WindowSnapshot window, TaskLayoutContext context, bool balance = false, bool returning = false)
    {
        var profile = context.Preferences;
        // Keep a fully on-screen current input surface inside its display. The facing
        // edges can still overlap, and an explicit arrangement can use peripheral bleed.
        if (!returning && !context.ExplicitArrange && context.Focus?.Main == window.Handle && context.Attention != null &&
            window.WorkArea.Intersect(window.VisualRect) == window.VisualRect) return (0, 0);
        if (!context.AllowsOuterEdge(window))
            return (0, 0);
        var display = context.Displays?.FirstOrDefault(d => d.Monitor == window.MonitorHandle && d.WorkArea == window.WorkArea);
        if (display is null) return (0, 0);
        // 旧回放保留原上限。实时普通提案只试窗宽的一小部分，经两种层序验证的后台平移可按
        // 实际工作宽度另算出屏空间。两种路径都不越过任务栏、相邻显示区域或受保护的边。
        var amount = balance || returning
            ? Math.Max(0, window.VisualRect.Width - AttentionLayout.RequiredDragWidth(window.Dpi))
            : (int)Math.Round(profile.AdaptiveEdges ? window.VisualRect.Width * .035 : Math.Min(profile.MaximumBleedDip * window.Dpi / 96.0, window.VisualRect.Width * .035));
        var left = display.WorkArea.Left == display.Bounds.Left ? amount : 0;
        var right = display.WorkArea.Right == display.Bounds.Right ? amount : 0;
        foreach (var other in context.Displays!.Where(d => d.Monitor != display.Monitor))
        {
            if (other.Bounds.Intersect(new(display.Bounds.Left - amount, display.Bounds.Top, amount, display.Bounds.Height)).Area > 0) left = 0;
            if (other.Bounds.Intersect(new(display.Bounds.Right, display.Bounds.Top, amount, display.Bounds.Height)).Area > 0) right = 0;
        }
        return (left, right);
    }

    private static OcclusionMetrics.Exposure[] MeasureBeforeExposure(VisibleWindow[] windows,
        RectI[] original, RectI area, WindowSnapshot[]? obstacles,
        IReadOnlyDictionary<nint, double[]>? interactionCells = null)
    {
        var front = new List<RectI>();
        return original.Select((r, i) =>
        {
            var result = ScreenExposure(r, front.Concat((obstacles ?? []).Where(w => w.ZOrder < windows[i].Window.ZOrder && !w.IsLocalTo(windows[i].Window))
                .Select(w => w.VisualRect)), area, windows[i].Window.Dpi,
                interactionCells?.GetValueOrDefault(windows[i].Window.Handle));
            front.Add(r); return result;
        }).ToArray();
    }

    private static bool TaskSafe(VisibleWindow[] windows, RectI[] original, Candidate candidate,
        RectI area, TidyOptions options, TaskLayoutContext context, WindowSnapshot[]? obstacles = null,
        OcclusionMetrics.Exposure[]? beforeExposure = null, AttentionTarget[]? goals = null, WindowLayoutObjective[]? objectives = null,
        (int Width, int Height)[]? sizeFloors = null, LateralRelief? relief = null)
    {
        if (context.IsWorkspaceObservation && !context.ExplicitArrange && context.GestureAnchor == 0 &&
            context.Focus is { OpeningResidentLeft: null } orderedFocus && goals != null)
        {
            int main = Array.FindIndex(windows, v => v.Window.Handle == orderedFocus.Main);
            for (int j = 0; main >= 0 && j < windows.Length; j++)
            {
                if (goals[j].Role != AttentionRole.Reference) continue;
                var a = original[main]; var b = original[j];
                double dx = CenterX(a) - CenterX(b), dy = CenterY(a) - CenterY(b);
                // 焦点切换可以重新分配阅读宽度。保留两窗中心的相对次序，用户仍能在原来的方向找到参考窗。
                if (Math.Abs(dx) > area.Width * .28 && a.VerticalOverlapRatio(b) >= .45 &&
                    dx * (CenterX(candidate.Rects[main]) - CenterX(candidate.Rects[j])) < 0) return false;
                if (Math.Abs(dy) > area.Height * .28 && a.HorizontalOverlapRatio(b) >= .45 &&
                    dy * (CenterY(candidate.Rects[main]) - CenterY(candidate.Rects[j])) < 0) return false;
            }
        }
        var previous = beforeExposure ?? MeasureBeforeExposure(windows, original, area, obstacles, context.InteractionCells);
        var front = new List<RectI>();
        foreach (var i in candidate.Order)
        {
            var window = windows[i].Window; var a = original[i]; var b = candidate.Rects[i];
            // 松手后的快照已经包含用户亲自改出的大小。普通自动候选不能再把铺满工作区的外框改成分栏。
            if (a != b && context.HoldsWorkAreaFrame(window)) return false;
            // 其他候选也可能恰好给出全高。只保护刚脱离的高度，不封锁横移、改宽或显式整理。
            if (a.Height != b.Height && context.HoldsDetachedHeight(window.Handle) &&
                WindowIntervention.FullHeight(b, area)) return false;
            // 桌面还有第三扇窗时，搭档可能重新配对。没有入选搭档也不能让刚摆好的窗替另一组让路。
            if (GesturePlacement.FollowsPeerEdit(context, window.Handle) &&
                (a != b || Array.IndexOf(candidate.Order, i) != i)) return false;
            bool gestureEndpoint = context.AllowsReleaseFrame(window, b);
            var content = objectives == null ? MeasuredContent(window, context) : objectives[i].Content;
            // 只保护用户刚选的半屏。另一扇窗获得焦点或也被拖回同一侧，不能授权把前一扇当成分栏的牺牲品。
            if (!gestureEndpoint && (!context.PreservesReleasedSide(window, b) || context.RepeatsReversal(window, b))) return false;
            if (context.Scene?.Lane?.Allows(window, b) == false) return false;
            if ((a.Width != b.Width || a.Height != b.Height) &&
                context.VideoFits?.GetValueOrDefault(window.Handle) is { } fit && !fit.Preserves(a, b)) return false;
            bool textView = context.HoldsTextView(window);
            if (a != b && !context.ExplicitArrange && context.GestureAnchor == 0 && context.Focus is { } focus)
            {
                // Across an opening, the resident owns its side. Also protect a prior
                // side when new typing vetoed the opening and the foreground is now fixed.
                bool? left = window.Handle == focus.Companion ? focus.OpeningResidentLeft : null;
                if (!left.HasValue && goals?[i].Role == AttentionRole.Reference &&
                    windows.Any(v => v.Window.Handle == focus.Main && context.HoldsTextView(v.Window) &&
                        v.Window.VisualRect.Intersect(a).Area >= .4 * a.Area) &&
                    Math.Abs(CenterX(a) - CenterX(area)) >= area.Width * .10)
                    left = CenterX(a) < CenterX(area);
                if (left.HasValue && (left.Value ? CenterX(b) > CenterX(area) : CenterX(b) < CenterX(area)))
                    return false;
            }
            if (textView)
            {
                int rank = Array.IndexOf(candidate.Order, i);
                var prior = windows.Where(v => v.Window.ZOrder < window.ZOrder).Select(v => v.Window.VisualRect)
                    .Concat((obstacles ?? []).Where(w => w.ZOrder < window.ZOrder && !w.IsLocalTo(window)).Select(w => w.VisualRect));
                var next = front.Concat((obstacles ?? []).Where(w => w.ZOrder < windows[rank].Window.ZOrder && !w.IsLocalTo(window)).Select(w => w.VisualRect));
                if (!TextViewAcceptsFrame(window, b, context, prior, next)) return false;
            }
            if (goals != null && (!goals[i].Movable && (a != b && !gestureEndpoint || Array.IndexOf(candidate.Order, i) != i) ||
                !goals[i].Resizable && !gestureEndpoint && (a.Width != b.Width || a.Height != b.Height) &&
                !(candidate.Kind == "refined" && content != null))) return false;
            if (window.Handle == context.GestureAnchor && a != b && !gestureEndpoint) return false;
            bool returning = candidate.Kind == "companion-return" && context.ReturnAnchors?.GetValueOrDefault(window.Handle)?.Restore == b;
            var bleed = BleedBudget(window, context, i == relief?.BalancedPeer, returning);
            // A fixed/resize-disabled window larger than the work area cannot fit entirely.
            // Only the explicit rescue candidate may retain that unavoidable overflow; it must
            // equal the bounded rescue target and cannot resize the window or invent more area.
            var oversizedRescue = candidate.Kind == "rescue" && options.RescueOffscreenWindows &&
                (!window.IsResizable || !context.Preferences.AllowUsefulResize) &&
                (a.Width > area.Width || a.Height > area.Height) &&
                b == Fit(a, window, options, allowResize: false);
            // 允许原样保留已核验的搭档外缘。新增的横向出屏许可只随核过的原始提案生效。
            bool keptOuterEdge = b == a && context.Preferences.AdaptiveEdges && (a.Left < area.Left || a.Right > area.Right) &&
                AttentionLayout.UsableOuterEdge(a, area, previous[i], window.Dpi);
            if (!IntentEvidence.IsValidRect(b) || ((b != a || !keptOuterEdge && i != relief?.Stationary &&
                options.RescueOffscreenWindows && goals?[i].Movable != false && !textView) && !oversizedRescue &&
                (b.Left < area.Left - bleed.Left || b.Right > area.Right + bleed.Right ||
                 b.Top < area.Top || b.Bottom > area.Bottom))) return false;
            if (window.IsTopmost && b != a) return false;
            if ((!window.IsResizable || !context.Preferences.AllowUsefulResize) && (b.Width != a.Width || b.Height != a.Height)) return false;
            var sizeFloor = sizeFloors?[i] ?? context.MinimumLayoutSize(window, options);
            if (window.IsResizable && (b.Width < sizeFloor.Width || b.Height < sizeFloor.Height)) return false;
            // A near-maximized draft is not a measured readability requirement. Use the
            // finite content-scale prior for shrinking large drafts; fixed/native floors remain.
            var scale = window.Dpi / 96.0;
            var widthFloor = Math.Min(a.Width, context.Preferences.ComfortableWidthDip * scale) * .60;
            var heightFloor = Math.Min(a.Height, context.Preferences.ComfortableHeightDip * scale) * .60;
            if (goals?[i] is { LearnedWidth: true } learnedWidth) widthFloor = Math.Min(widthFloor, learnedWidth.WidthFor(b.Width, area.Width));
            if (goals?[i] is { LearnedHeight: true } learnedHeight) heightFloor = Math.Min(heightFloor, learnedHeight.HeightFor(b.Height, area.Height));
            if (goals?[i] is { MinimumFrameWidth: > 0 } budget && !gestureEndpoint)
                widthFloor = Math.Max(widthFloor, Math.Min(a.Width, budget.MinimumFrameWidth));
            if (a.Width <= area.Width && (b.Width < widthFloor || !gestureEndpoint && b.Width > Math.Max(a.Width * 1.50, Math.Max(goals?[i].FrameWidth ?? 0, goals?[i].Width ?? 0)))) return false;
            if (a.Height <= area.Height && (b.Height < heightFloor || !gestureEndpoint && b.Height > Math.Max(a.Height * 1.50, goals?[i].Height ?? 0))) return false;
            var cellWeights = context.InteractionCells?.GetValueOrDefault(window.Handle);
            var after = ScreenExposure(b, front.Concat((obstacles ?? []).Where(w => w.ZOrder < windows[Array.IndexOf(candidate.Order, i)].Window.ZOrder && !w.IsLocalTo(window)).Select(w => w.VisualRect)), area, window.Dpi, cellWeights);
            if (keptOuterEdge && !AttentionLayout.UsableOuterEdge(b, area, after, window.Dpi)) return false;
            if (goals?[i].Role is not (AttentionRole.Return or AttentionRole.Waiting) && context.Attention != null && (context.Focus?.Main == window.Handle ||
                context.Focus?.Companion == window.Handle || context.HasRecentInput(window.Handle)))
            {
                var before = previous[i];
                var hint = context.WindowHints?.FirstOrDefault(h => h.Handle == window.Handle);
                double usefulWidth = Math.Min(a.Width, (hint?.UsefulWidthDip is > 0 and <= 4000
                    ? hint.UsefulWidthDip.Value : context.Preferences.ComfortableWidthDip) * scale);
                double usefulHeight = Math.Min(a.Height, (hint?.UsefulHeightDip is > 0 and <= 3000
                    ? hint.UsefulHeightDip.Value : context.Preferences.ComfortableHeightDip) * scale);
                if (goals?[i] is { LearnedWidth: true } preferredWidth) usefulWidth = Math.Min(usefulWidth, preferredWidth.WidthFor(b.Width, area.Width));
                if (goals?[i] is { LearnedHeight: true } preferredHeight) usefulHeight = Math.Min(usefulHeight, preferredHeight.HeightFor(b.Height, area.Height));
                if (goals?[i] is { Role: AttentionRole.Main, FrameWidth: > 0 } primary)
                    usefulWidth = Math.Min(usefulWidth, primary.Width);
                if (goals?[i] is { Role: AttentionRole.Reference } reference)
                {
                    usefulWidth = Math.Min(usefulWidth, reference.Width * .65);
                    usefulHeight = Math.Min(usefulHeight, reference.Height * .70);
                }
                if (content is { } measured)
                {
                    // Keep the picture size, allowing the measured letterbox area to go away.
                    var viewport = measured.Viewport(a);
                    var picture = measured.Content(a);
                    usefulWidth = Math.Min(usefulWidth, a.Width - viewport.Width + picture.Width);
                    usefulHeight = Math.Min(usefulHeight, a.Height - viewport.Height + picture.Height);
                }
                // 松手目标已经核对用户刚调整的轴。保住实际露出的内容，让已学到的宽高能在落点生效。
                bool shrinksReadableArea = !gestureEndpoint && (b.Width + 3 < usefulWidth || b.Height + 3 < usefulHeight);
                double beforeFocusVisible = cellWeights != null ? before.WeightedVisible : before.CenterVisible;
                double afterFocusVisible = cellWeights != null ? after.WeightedVisible : after.CenterVisible;
                bool revealsSubstantialContent = beforeFocusVisible < .85 && afterFocusVisible >= beforeFocusVisible + .15 &&
                    after.Visible * b.Area > before.Visible * a.Area;
                double centerFloor = goals?[i].Role == AttentionRole.Reference ? .6 : .95;
                // 未标注内容的交替参考窗可以露任意一侧。正文锁定、显式并读与已标注的监看区域仍有各自的检查。
                if (goals?[i].Role == AttentionRole.Reference && objectives?[i].WorkingSurface is { } surface &&
                    !textView && !context.Preferences.ProtectWindowEdges && hint?.ProtectPeriphery != true)
                    centerFloor *= surface.Simultaneous;
                if ((shrinksReadableArea && !revealsSubstantialContent) ||
                    afterFocusVisible + .05 < Math.Min(centerFloor, beforeFocusVisible)) return false;
            }
            // 手动整理会枚举整张桌面。无使用证据、露出不足普通工作集门槛且连一个
            // 可点击入口都不够的后台残边，不能单独否决两栏让位。保护区仍由整桌复核。
            bool idleEdge = relief != null && context.ExplicitArrange && b == a && i != relief.Stationary &&
                goals?[i].Role == AttentionRole.Background && windows[i].VisibleRatio < new VisibilityOptions().MinimumVisibleRatio &&
                previous[i].AccessWidth < 96 * scale && previous[i].UsefulWidth < 96 * scale &&
                context.Attention?.GetValueOrDefault(window.Handle)?.Weight is not >= .35 &&
                !context.HasRecentInput(window.Handle) && !context.HasSharedView(window.Handle);
            if (!idleEdge)
            {
                if (after.Visible < Math.Min(.035, previous[i].Visible) - .001) return false;
                var access = Math.Min(96 * window.Dpi / 96.0, previous[i].AccessWidth);
                if (after.AccessWidth + 1 < access && after.UsefulWidth < Math.Min(200 * window.Dpi / 96.0, previous[i].UsefulWidth)) return false;
            }
            front.Add(b);
        }
        if (HasRegionProtection(context))
        {
            var before = windows.Select((w, i) => w.Window with { VisualRect = original[i] }).Concat(obstacles ?? []).ToArray();
            var after = candidate.Order.Select((i, rank) => windows[i].Window with
                { VisualRect = candidate.Rects[i], ZOrder = windows[rank].Window.ZOrder }).Concat(obstacles ?? []).ToArray();
            if (!DesktopRegionsPreserved(before, after, context)) return false;
        }
        return true;
    }

    private static TaskCostBreakdown TaskCost(VisibleWindow[] windows, RectI[] original, Candidate candidate,
        TaskEvidence[] relations, WindowLayoutObjective[] objectives, RectI area, TaskLayoutContext context, IntentHint hint,
        WindowSnapshot[] obstacles, AttentionTarget[]? goals, OcclusionMetrics.Exposure[] beforeExposure, TaskEvidence? horizontalPair)
    {
        var profile = context.Preferences;
        double mainDeficit = 0, accessDeficit = 0, comfortDeficit = 0, interruption = 0;
        var information = 0.0; var switching = 0.0; var continuity = 0.0; var reflow = 0.0;
        var peripheral = 0.0; var alignment = 0.0; var uncertainty = 0.0;
        double overlay = goals?.FirstOrDefault(t => t.Role == AttentionRole.Main)?.PlacementStability ?? 0;
        var handoffSource = context.Focus is { Evidence: "handoff" } handoff
            ? Array.FindIndex(windows, v => v.Window.Handle == handoff.Companion) : -1;
        double pairCostForWidth = 0;
        var mouse = context.MouseProfile;
        int mouseSource = mouse == null ? -1 : Array.FindIndex(windows, v => v.Window.IsForeground);
        PointI? mouseOrigin = mouseSource < 0 ? null : MouseLandingAccess.ProjectOrigin(context.MousePoint,
            original[mouseSource], candidate.Rects[mouseSource]);
        var mouseReach = mouse?.ComfortSwitchRadiusDip == null || mouseOrigin == null ? null : new double?[windows.Length];
        var front = new List<RectI>();
        int affected = 0;
        for (var rank = 0; rank < candidate.Order.Length; rank++)
        {
            var i = candidate.Order[rank];
            var w = windows[i].Window; var a = original[i]; var b = candidate.Rects[i];
            // 求解和后处理共用一次计价。位置、尺寸和层序同时改变也只影响一扇窗。
            if (i != rank || a != b) affected++;
            var scale = w.Dpi / 96.0;
            var intent = objectives[i];
            double simultaneous = intent.WorkingSurface?.Simultaneous ?? 1;
            var cellWeights = context.InteractionCells?.GetValueOrDefault(w.Handle);
            var blockers = obstacles.Where(o => o.ZOrder < windows[rank].Window.ZOrder && !o.IsLocalTo(w)).Select(o => o.VisualRect);
            var landingProfile = !w.IsForeground && (mouse?.LandingWeights != null || mouseReach != null) ? mouse : null;
            var exposure = ScreenExposure(b, front.Concat(blockers), area, w.Dpi, cellWeights, landingProfile, mouseOrigin);
            if (mouseReach != null) mouseReach[i] = exposure.MouseLanding?.Reach;
            double? mouseExposure = mouse?.LandingWeights != null ? exposure.MouseLanding?.Exposure : null;
            bool automaticBackground = context.IsAutomaticBackground(w);
            // 已经露出的正文可以作返回入口。原先完全被埋住的窗口仍优先露出标题，方便安全地激活。
            bool bodyReachable = automaticBackground && goals?[i].Role == AttentionRole.Return &&
                OcclusionMetrics.UsefulHeightFraction * Math.Min(a.Height, b.Height) >= 32 * scale;
            int retainedWidth = bodyReachable ? Math.Min(beforeExposure[i].UsefulWidth, exposure.UsefulWidth) : 0;
            double AccessFraction(double wanted)
            {
                double existing = Math.Min(1, Math.Max(exposure.AccessWidth / Math.Max(1, wanted),
                    retainedWidth / Math.Max(1, Math.Min(wanted, 96 * scale))));
                return mouseExposure is double learned ? .45 * existing + .55 * learned : existing;
            }
            var windowHint = context.WindowHints?.FirstOrDefault(h => h.Handle == w.Handle);
            interruption += intent.Motion.Cost(a, b);
            var geometricSmall = a.Area < area.Area * .15;
            // Otherwise use the initial readable size. An established working pair can earn
            // readability from additional space, up to the same targets used to propose growth.
            var needWidth = geometricSmall ? a.Width : Math.Min(a.Width, profile.ComfortableWidthDip * scale);
            var needHeight = geometricSmall ? a.Height : Math.Min(a.Height, profile.ComfortableHeightDip * scale);
            if (windowHint?.PassiveVisual == true)
            {
                needWidth = Math.Min(profile.ComfortableWidthDip * scale, Math.Max(a.Width, profile.ComfortableWidthDip * scale * .75));
                needHeight = Math.Min(profile.ComfortableHeightDip * scale, Math.Max(a.Height, profile.ComfortableHeightDip * scale * .75));
            }
            if (windowHint?.UsefulWidthDip is double width && double.IsFinite(width) && width > 0) needWidth = Math.Clamp(width, 160, 4000) * scale;
            if (windowHint?.UsefulHeightDip is double height && double.IsFinite(height) && height > 0) needHeight = Math.Clamp(height, 120, 3000) * scale;
            if (goals?[i] is { } target)
            {
                // The working minimum and the comfortable upper bound serve different roles.
                // Visible content and reachable title area are measured after all projected moves.
                static double Missing(double fraction) => 20 * (1 - Math.Clamp(fraction, 0, 1));
                // 个人槽位是候选来源，不再另算“对齐到槽位”的收益；同一批摆放证据只在个人项里计一次。
                // Commit to a floating composition in proportion to the evidence. Reaching a
                // covered foreground, a return title, or a direct gesture has higher priority.
                double stability = Math.Max(overlay, target.PlacementStability);
                double exposedWidth = Math.Min(exposure.UsefulWidth, b.Width);
                double exposedHeight = exposure.UsefulHeight(b);
                if (target.Role is AttentionRole.Main or AttentionRole.Reference && intent.Content == null)
                {
                    needWidth = target.WidthFor(b.Width, area.Width);
                    needHeight = target.HeightFor(b.Height, area.Height);
                    double readable = exposure.ReadableFraction(b, needWidth, needHeight);
                    bool main = target.Role == AttentionRole.Main;
                    // A task can alternate with its source and still need a full view of the active content.
                    if (main) mainDeficit += Missing(readable / .72);
                    else accessDeficit += simultaneous * Missing(readable / .60);
                    double comfort = (main ? 2 : simultaneous) *
                        (Missing(exposedWidth / needWidth) + Missing(exposedHeight / needHeight));
                    comfortDeficit += (1 - stability) * comfort;
                }
                if (target.FrameWidth > 0)
                {
                    // Quantized visibility guards readability. Within a band, attend to the
                    // actual binding width budget, including both over- and under-allocation.
                    pairCostForWidth += simultaneous * (Math.Abs(Math.Min(exposedWidth, target.FrameWidth) - target.Width) /
                        target.Width + Math.Abs(b.Width - target.FrameWidth) / (double)target.FrameWidth);
                }
                if (target.FrameWidth > target.Width)
                {
                    var outside = Math.Max(0, area.Left - b.Left) + Math.Max(0, b.Right - area.Right);
                    int allowed = target.FrameWidth - target.Width +
                        candidate.Order.Take(rank).Sum(j => Math.Max(0, (goals?[j].FrameWidth ?? 0) - (goals?[j].Width ?? 0)));
                    var shared = front.Select(r => InnerEdgeOverlap(b, r).Width).DefaultIfEmpty().Max();
                    // 同样多的内容藏在内外两侧时，按合计缺口计价。切回仍在屏外的损失另计。
                    double waste = Math.Max(0, outside + shared - allowed);
                    accessDeficit += simultaneous * Math.Ceiling(Math.Max(0, waste - 3 * scale) / Math.Max(1, target.AccessWidth));

                    // A few hidden edge pixels can preserve an application's useful content
                    // width. Credit frame width only while the central area is fully readable.
                    double edge = Math.Min(1, b.Width / (double)target.FrameWidth);
                    double center = exposure.CenterVisible * (automaticBackground ? Math.Min(1, b.Area / (double)a.Area) : 1);
                    comfortDeficit += simultaneous * Missing(Math.Min(edge, center));
                }
                if (target.LearnedHeight) comfortDeficit += Missing(target.HeightFor(b.Height, area.Height) / (double)b.Height);
                if (target.LearnedWidth)
                {
                    // 并读预算可以只分给后台窗一部分可见宽度；用户学到的是整窗宽度，不能把保留宽度的边缘叠放算作超宽。
                    int frame = Math.Max(target.Width, target.FrameWidth);
                    int wanted = target.Bands?.Width?.SizeTarget(b.Width, area.Width, frame) ?? frame;
                    comfortDeficit += Missing(Math.Min(wanted, b.Width) / (double)Math.Max(wanted, b.Width));
                }
                if (target.AccessWidth > 0 && target.Role is AttentionRole.Return or AttentionRole.Reference or AttentionRole.Waiting)
                    accessDeficit += Missing(AccessFraction(target.AccessWidth));
            }
            var content = intent.Content;
            var proposedContent = content?.Content(b) ?? b;
            var contentExposure = content == null ? exposure : ScreenExposure(proposedContent, front.Concat(blockers), area, w.Dpi);
            if (content is { } measured)
            {
                var measuredContent = measured.Content(a);
                needWidth = measuredContent.Width;
                needHeight = measuredContent.Height;
            }
            var capacity = Math.Pow(Math.Min(1, proposedContent.Width / Math.Max(1, needWidth)), .65) *
                Math.Pow(Math.Min(1, proposedContent.Height / Math.Max(1, needHeight)), .35);
            // 有真实用户窗内交互热区时按 16 宫格交互密度加权；无交互先验时退回几何中心先验。
            var contentVisibility = (context.Preferences.ProtectWindowEdges || windowHint?.ProtectPeriphery == true)
                ? contentExposure.Visible : contentExposure.WeightedVisible;
            // 后台缩窗会改变可见比例的分母。以原工作面的面积为下限，实际多露出的内容才有收益。
            double extent = automaticBackground ? Math.Min(1, proposedContent.Area /
                (double)Math.Max(1, (content?.Content(a) ?? a).Area)) : 1;
            double occlusionLoss = 1 - extent * contentVisibility;
            double thirdPartyLoss = occlusionLoss;
            if (context.PairPlanningEnabled && !context.Preferences.ProtectWindowEdges && windowHint?.ProtectPeriphery != true)
            {
                // Allow only the configured strip at a facing inner edge. Keep the remainder of
                // that window and all other covers in the geometry used for readability scoring.
                List<RectI>? remainingFront = null;
                double allowedFraction = 0;
                for (int rIdx = 0; rIdx < rank; rIdx++)
                {
                    var partnerRect = front[rIdx];
                    var overlap = InnerEdgeOverlap(b, partnerRect);
                    if (overlap.IsEmpty) continue;
                    var pref = PairPreferenceFor(windows[candidate.Order[rIdx]].Window.Handle, w.Handle, context);
                    if (pref?.Overlap is not double authOverlap || authOverlap <= 0) continue;
                    var narrow = Math.Min(b.Width, partnerRect.Width);
                    var allowance = (int)Math.Round(Math.Min(overlap.Width, narrow * authOverlap));
                    if (allowance <= 0) continue;
                    remainingFront ??= front.ToList();
                    remainingFront[rIdx] = overlap with
                    {
                        X = b.Left < partnerRect.Left ? overlap.X : overlap.X + allowance,
                        Width = overlap.Width - allowance,
                    };
                    allowedFraction += (double)allowance / narrow;
                }
                if (remainingFront is not null)
                {
                    var remaining = ScreenExposure(proposedContent, remainingFront.Concat(blockers), area, w.Dpi, content == null ? cellWeights : null);
                    thirdPartyLoss = 1 - extent * remaining.WeightedVisible;
                    occlusionLoss = Math.Min(occlusionLoss, thirdPartyLoss + .12 * allowedFraction);
                }
            }
            continuity += intent.BackgroundDrift * (Math.Abs(CenterX(a) - CenterX(b)) / area.Width +
                Math.Abs(CenterY(a) - CenterY(b)) / area.Height);
            var readingLoss = 3.4 * occlusionLoss + 1.8 * (1 - capacity);
            var accessLoss = 1 - AccessFraction(Math.Min(140 * scale, b.Width * .30));
            // 即使两窗轮流看，当前焦点的正文也仍在使用。后台才按同时阅读的程度折算遮挡。
            double readingWeight = w.IsForeground || w.Handle == context.Focus?.Main ? 1 : simultaneous;
            information += readingWeight * intent.ReadableContent * readingLoss;
            if (intent.WorkingSurface is { } surface)
            {
                // 前面衡量同时阅读，另一种用途衡量此刻实际露出和切回来可用的宽高。各候选使用同一个事前分母。
                information += (1 - .6 * simultaneous) * surface.ExposureLoss(proposedContent, contentExposure);
                reflow += (1 - simultaneous) * surface.FrameLoss(proposedContent);
            }
            // Read-together and quick-switch interpretations share the title/access outcome.
            // Ambiguous evidence also charges the worse residual of the two interpretations.
            uncertainty += intent.Ambiguity * Math.Max(simultaneous * .35 * readingLoss, accessLoss);
            information += simultaneous * intent.PeerExposure * thirdPartyLoss;
            // The aspect adjustment is local to this window. An ordinary candidate can earn
            // picture exposure, but a better fit alone does not pay for moving other windows.
            if (content is { } shape) information += 1.5 * Math.Max(0, shape.AspectError(b) - shape.AspectError(a));
            switching += .8 * accessLoss;
            peripheral += 1.4 * (1 - b.Intersect(area).Area / (double)b.Area);
            if (context.Scene?.Lane is { Restore: { } restored } returning && returning.Front.Handle == windows[i].Window.Handle)
                continuity += 3 * profile.SpatialContinuityWeight * (Math.Abs(CenterX(b) - CenterX(restored)) / area.Width +
                    Math.Abs(CenterY(b) - CenterY(restored)) / area.Height);
            var distance = Math.Sqrt(Math.Pow(CenterX(a) - CenterX(b), 2) + Math.Pow(CenterY(a) - CenterY(b), 2));
            continuity += .35 * profile.SpatialContinuityWeight * distance / Math.Max(300 * scale, Math.Min(area.Width, area.Height));
            reflow += .18 * (Math.Abs(Math.Log(b.Width / (double)a.Width)) + Math.Abs(Math.Log(b.Height / (double)a.Height)));
            if (!context.ExplicitArrange && context.Attention?.GetValueOrDefault(w.Handle)?.Correction is { } correction)
                continuity += correction.Cost(a, b);
            if (context.RecentGesture is { } gesture && gesture.WindowHandle == w.Handle &&
                gesture.WorkArea == area && gesture.EndRect == a && gesture.Kind != ManualGestureKind.Move)
                reflow += .45 * (Math.Abs(Math.Log(b.Width / (double)a.Width)) + Math.Abs(Math.Log(b.Height / (double)a.Height)));
            if (context.Focus?.Main == w.Handle)
            {
                if (handoffSource >= 0)
                {
                    var source = original[handoffSource];
                    double x = CenterX(source), y = CenterY(source);
                    // Reading can begin near the point where the preceding task was used.
                    switching += Math.Abs(x - Math.Clamp(x, b.Left, b.Right)) / area.Width +
                        Math.Abs(y - Math.Clamp(y, b.Top, b.Bottom)) / area.Height;
                }
                information += 1.6 * (1 - capacity) + .8 * (1 - contentVisibility);
                reflow += .9 * Math.Max(0, Math.Log(a.Height / (double)b.Height));
            }
            alignment += VerticalFillPreferenceCost(w, a, b, context) / Math.Max(1, windows.Length);
            front.Add(b);
        }
        var n = Math.Max(1, windows.Length);
        information /= n; switching /= n; continuity /= n; reflow /= n; peripheral /= n; uncertainty /= n;
        double pairCost = pairCostForWidth;
        foreach (var r in relations)
        {
            var a = candidate.Rects[r.First]; var b = candidate.Rects[r.Second];
            var oa = original[r.First]; var ob = original[r.Second];
            var choice = PairPreferenceFor(windows[r.First].Window.Handle, windows[r.Second].Window.Handle, context);
            if (choice != null) pairCost += PairPlacementCost(a, b, oa.Width + ob.Width > area.Width, choice);
            // 弱交接只给已入组的两窗一个小的可见性代价，保留已有的关系和候选范围。
            if (r.Purpose == null && r.Source is "unknown-task" or "recent-associated-input" &&
                context.Focus is { Main: not 0 } focus && context.HandoffScorePeer != 0 &&
                (windows[r.First].Window.Handle == focus.Main && windows[r.Second].Window.Handle == context.HandoffScorePeer ||
                 windows[r.Second].Window.Handle == focus.Main && windows[r.First].Window.Handle == context.HandoffScorePeer))
                information += .10 * r.Affinity * a.Intersect(b).Area / Math.Max(1, Math.Min(a.Area, b.Area)) / n;
            // 启用并读时，深叠会盖住后窗实际正在看的部分。交替使用和监看已经由各自的内容、切回尺寸与入口计价。
            if (r.Purpose is not ("alternate" or "keep-in-view") && r.Joint > r.Parked &&
                oa.Intersect(ob).Area >= .50 * Math.Max(oa.Area, ob.Area))
            {
                bool firstOnTop = Array.IndexOf(candidate.Order, r.First) < Array.IndexOf(candidate.Order, r.Second);
                int rear = firstOnTop ? r.Second : r.First;
                var cover = firstOnTop ? a : b;
                var frame = candidate.Rects[rear];
                var content = objectives[rear].Content?.Content(frame) ?? frame;
                double hidden = content.Intersect(cover).Area / (double)Math.Max(1, Math.Min(content.Area, cover.Area));
                if (choice?.Overlap is > 0 && !InnerEdgeOverlap(frame, cover).IsEmpty)
                    hidden = Math.Min(hidden, Math.Max(0, frame.HorizontalOverlapRatio(cover) - choice.Overlap.Value));
                information += (objectives[rear].WorkingSurface?.Simultaneous ?? 1) *
                    (2.6 * (r.Joint - .5 * r.Parked) * hidden) / n;
            }
            var dx = CenterX(oa) - CenterX(ob); var dy = CenterY(oa) - CenterY(ob);
            // Inside a larger background window, a smaller window's center can be to either
            // side without establishing a reading order. Penalize reversals only for distinct positions.
            var preserveHorizontalOrder = oa.Intersect(ob).Area < .50 * Math.Min(oa.Area, ob.Area);
            if ((choice?.Order ?? 0) == 0 && preserveHorizontalOrder && Math.Abs(dx) > .20 * Math.Min(oa.Width, ob.Width) &&
                dx * (CenterX(a) - CenterX(b)) < 0) continuity += 1.8 * r.Affinity;
            var oldDistance = Math.Sqrt(dx * dx + dy * dy);
            var newDistance = Math.Sqrt(Math.Pow(CenterX(a) - CenterX(b), 2) + Math.Pow(CenterY(a) - CenterY(b), 2));
            // 缺少任务观察时，后窗标题露出而正文叠放，提供了一个原地切回的入口。
            // 只为拆散已有入口计价；完全盖住的后窗没有这份收益。已有注意力目标时由实际任务计价。
            if (goals == null && r.Source == "unknown-task" && choice?.Overlap == null)
            {
                int rear = windows[r.First].Window.ZOrder > windows[r.Second].Window.ZOrder ? r.First : r.Second;
                var seen = beforeExposure[rear];
                double accessibleStack = Math.Max(0, seen.AccessWidth / (double)Math.Max(1, original[rear].Width) - seen.Visible);
                double span = Math.Max(1, Math.Min(Math.Min(oa.Width, ob.Width), Math.Min(oa.Height, ob.Height)));
                continuity += profile.SpatialContinuityWeight * accessibleStack * Math.Max(0, newDistance - oldDistance) / span;
            }
            // Proximity compatibility is task-dependent, not 'closer is always better'.
            var separation = newDistance / Math.Max(1, Math.Min(area.Width, area.Height));
            if (context.Calibration is { } calibration && calibration.Matches(area, windows[r.First].Window.Dpi))
                separation = calibration.AngularSeparation(CenterX(a), CenterY(a), CenterX(b), CenterY(b)) / 45.0;
            double pointerWeight = .04 * r.Joint + .28 * r.Integrated;
            double? reach = mouseReach == null ? null :
                r.First == mouseSource ? mouseReach[r.Second] :
                r.Second == mouseSource ? mouseReach[r.First] : null;
            // 轮换和待返回的窗口也需要点回来。有已观测的落点路径时才给这段距离计价。
            switching += reach is double personalReach
                ? pointerWeight * (.4 * separation + .6 * personalReach) + .12 * r.Parked * personalReach
                : pointerWeight * separation;
            continuity += r.Parked * .85 * Math.Max(0, (newDistance - oldDistance) / Math.Max(1, Math.Min(oa.Width, ob.Width)));
            uncertainty += r.Uncertainty * .04 * Math.Abs(newDistance - oldDistance) / Math.Max(1, Math.Min(area.Width, area.Height));
        }
        if (!candidate.Order.SequenceEqual(Enumerable.Range(0, n))) continuity += .08;
        var ranks = windows.Select(w => w.Window.ZOrder).Order().ToArray();
        var projected = candidate.Order.Select((i, rank) => windows[i].Window with
            { VisualRect = candidate.Rects[i], ZOrder = ranks[rank] }).ToArray();
        var feedback = context.RejectedLayouts?.Contains(TaskLayoutSession.LayoutKey(projected)) == true ? 5 : 0;
        double personal = 0;
        foreach (var preference in context.Placement ?? [])
        {
            int index = Array.FindIndex(windows, w => w.Window.Handle == preference.Window);
            if (index < 0) continue;
            var r = candidate.Rects[index];
            double targetCenter = (CenterX(r) - area.Left) / area.Width;
            // 强且一致的个人位置偏好能承担一次可见的换侧。宽度证据、低置信度试摆不会给横移加分。
            double error = preference.PositionConfidence * preference.PositionConfidence * (1 + 5 * preference.PositionConfidence) *
                Math.Abs(targetCenter - (preference.Bands?.Center?.Nearest(targetCenter, preference.Center) ?? preference.Center));
            double candidateWidth = r.Width / (double)area.Width;
            error += .5 * preference.WidthConfidence * Math.Abs(candidateWidth -
                (preference.Bands?.Width?.Nearest(candidateWidth, preference.Width) ?? preference.Width));
            int peer = Array.FindIndex(windows, w => w.Window.Handle == preference.Partner);
            if (peer >= 0 && Math.Abs(preference.Order) >= .5 &&
                Math.Sign(CenterX(r) - CenterX(candidate.Rects[peer])) != Math.Sign(preference.Order))
                error += 2 * preference.PositionConfidence * Math.Abs(preference.Order);
            if (peer >= 0 && preference.RevealedCell is >= 0 and < 16)
            {
                var cell = WindowExposure.Cell(candidate.Rects[peer], preference.RevealedCell);
                var slot = Array.IndexOf(candidate.Order, peer);
                var covers = candidate.Order.Take(slot).Select(i => candidate.Rects[i])
                    .Concat((obstacles ?? []).Where(w => w.ZOrder < ranks[slot] && !w.IsLocalTo(windows[peer].Window)).Select(w => w.VisualRect));
                error += 2 * preference.RegionConfidence * (1 - ScreenExposure(cell, covers, area, windows[peer].Window.Dpi).Visible);
            }
            personal += error;
        }
        // 首窗已付介入代价。开窗和切换要防止拆分位移，明确并读则需要同时给两窗分宽。
        // 经验附加费从 .035 起，开窗约 .09、切换约 .23。鼠标状态和个人成本不在这里重复缩放。
        double disruption = 0;
        if (context.IsAutomaticLayout && affected > 1)
        {
            var decision = context.Decision;
            double authority = decision.Occasion is LayoutOccasion.Switch or LayoutOccasion.Opening &&
                context.Scene?.Settings?.Intent == null ? decision.Authority : 1;
            disruption = TaskCostBreakdown.ExtraWindowCost * (affected - 1) / authority;
        }
        return new(information, switching, continuity, reflow, peripheral, alignment, uncertainty, feedback, personal, pairCost,
            new(mainDeficit, accessDeficit, comfortDeficit), interruption)
            { HorizontalSpace = HorizontalSpaceLoss(candidate.Rects, area, horizontalPair),
                AffectedWindows = affected, AdditionalDisruption = disruption };
    }

    internal static bool TaskRefinementAcceptable(IReadOnlyList<VisibleWindow> visible,
        IntentLayoutPlan planned, IReadOnlyList<TidyMove> refined, TidyOptions options,
        TaskLayoutContext context, IReadOnlyList<WindowSnapshot> desktop)
    {
        if (context.VerifiedRepeat && !context.ExplicitArrange) return refined.Count == 0 && planned.Layers.Count == 0;
        context = ResolveExplicitFocus(visible, context.WithCurrentCorrections(desktop));
        visible = IncludeWorkingCompanion(visible, desktop, context);
        var known = planned.Groups.SelectMany(g => g.Handles).ToHashSet();
        if (refined.Any(m => !known.Contains(m.Window.Handle))) return false;
        if (!TextViewAcceptsPlan(desktop, planned with { Moves = refined }, context)) return false;
        var ranks = desktop.ToDictionary(w => w.Handle, w => w.ZOrder);
        foreach (var layer in planned.Layers)
        {
            var slots = layer.FrontToBack.Select(w => ranks[w.Handle]).Order().ToArray();
            for (var i = 0; i < slots.Length; i++) ranks[layer.FrontToBack[i].Handle] = slots[i];
        }
        WindowSnapshot[] Project(IReadOnlyList<TidyMove> moves)
        {
            var targets = moves.ToDictionary(m => m.Window.Handle, m => m.TargetVisualRect);
            return desktop.Select(w => w with { VisualRect = targets.GetValueOrDefault(w.Handle, w.VisualRect),
                ZOrder = ranks[w.Handle] }).ToArray();
        }
        var plannedDesktop = Project(planned.Moves);
        var refinedDesktop = Project(refined);
        if (!DesktopRegionsPreserved(plannedDesktop, refinedDesktop, context, desktop)) return false;
        foreach (var trace in planned.Groups)
        {
            var group = visible.Where(v => trace.Handles.Contains(v.Window.Handle)).OrderBy(v => v.Window.ZOrder).ToArray();
            var original = group.Select(v => v.Window.VisualRect).ToArray();
            var before = group.Select(v => planned.Moves.FirstOrDefault(m => m.Window.Handle == v.Window.Handle)?.TargetVisualRect ?? v.Window.VisualRect).ToArray();
            var after = group.Select(v => refined.FirstOrDefault(m => m.Window.Handle == v.Window.Handle)?.TargetVisualRect ?? v.Window.VisualRect).ToArray();
            if (before.SequenceEqual(after)) continue;
            var layer = planned.Layers.FirstOrDefault(l => l.FrontToBack.Any(w => trace.Handles.Contains(w.Handle)));
            var order = layer is null ? Enumerable.Range(0, group.Length).ToArray() :
                layer.FrontToBack.Select(w => Array.FindIndex(group, v => v.Window.Handle == w.Handle)).ToArray();
            if (order.Length != group.Length || order.Any(i => i < 0)) return false;
            var area = group[0].Window.WorkArea;
            var beforeObstacles = plannedDesktop.Where(w => !trace.Handles.Contains(w.Handle) && !w.VisualRect.Intersect(area).IsEmpty).ToArray();
            var afterObstacles = refinedDesktop.Where(w => !trace.Handles.Contains(w.Handle) && !w.VisualRect.Intersect(area).IsEmpty).ToArray();
            var previousObstacleRects = beforeObstacles.ToDictionary(w => w.Handle, w => w.VisualRect);
            var c = new Candidate("refined", after, order);
            var groupContext = ResolveWorkingPair(group, context);
            var goals = AttentionLayout.Targets(group, groupContext, options.SmartStrength);
            AttentionLayout.SetRestingCenter(group, goals, beforeObstacles, groupContext);
            var task = trace.Task?.Relations ?? InferTask(group, original, groupContext);
            var horizontalPair = options.SmartStrength == SmartTidyStrength.Gentle ? null : HorizontalReadingPair(group, task, goals, groupContext);
            var demands = trace.Task?.Objectives ?? CompileObjectives(group, task, groupContext, goals, horizontalPair);
            if (!TaskSafe(group, original, c, area, options, groupContext, afterObstacles, goals: goals, objectives: demands)) return false;
            for (var i = 0; i < group.Length; i++)
                foreach (var obstacle in afterObstacles)
                    if (!obstacle.IsLocalTo(group[i].Window) && after[i].Intersect(obstacle.VisualRect).Area >
                        before[i].Intersect(previousObstacleRects.GetValueOrDefault(obstacle.Handle)).Area) return false;
            var hint = new IntentHint((int)Math.Round(8 * group[0].Window.Dpi / 96.0), 0, 0);
            var observedExposure = MeasureBeforeExposure(group, original, area, desktop.Where(w => !trace.Handles.Contains(w.Handle)).ToArray(), context.InteractionCells);
            var changed = EffectiveBreakdown(TaskCost(group, original, c, task, demands, area, groupContext, hint, afterObstacles,
                goals, observedExposure, horizontalPair), options.SmartStrength, task);
            var plannedCost = EffectiveBreakdown(TaskCost(group, original, new("planned", before, order), task, demands, area, groupContext,
                hint, beforeObstacles, goals, observedExposure, horizontalPair), options.SmartStrength, task);
            if (demands.Any(o => o.WorkingSurface != null) && groupContext.Scene is { } scene)
            {
                // 后处理也按完整桌面比较，否则可能在参考窗硬上限内抹去刚取得的露出收益。
                foreach (var reference in scene.References.Where(r => !trace.Handles.Contains(r.Window.Handle)))
                {
                    double Price(WindowSnapshot[] desk) => reference.ExposurePrice(reference.Measure(desk, w => w.VisualRect, w => w.ZOrder).After);
                    plannedCost = plannedCost with { InformationLoss = plannedCost.InformationLoss + Price(plannedDesktop) };
                    changed = changed with { InformationLoss = changed.InformationLoss + Price(refinedDesktop) };
                }
            }
            if (groupContext.Scene?.Settings?.Weights is { } weights)
            {
                changed = weights.Apply(changed);
                plannedCost = weights.Apply(plannedCost);
            }
            if (changed.Total > plannedCost.Total + .01) return false;
        }
        return true;
    }
}
