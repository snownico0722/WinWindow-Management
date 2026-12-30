namespace NeatWin.Core;

// 任务解释只读整理前的现场。下层为不同候选计算同一组需求的满足程度，避免从自己的排布反推用户想并看。
public sealed record WindowLayoutObjective(double ReadableContent, double PeerExposure, double Ambiguity,
    double BackgroundDrift, WindowMotionObjective Motion,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    WorkingSurfaceObjective? WorkingSurface = null)
{
    internal ContentViewport? Content { get; init; }
}

public readonly record struct WindowMotionObjective(double Resistance, double ReflowSensitivity, double RecentMove,
    double Timing, RectI? AssistedTarget, RectI? RestoredFrame)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PriceLargeChanges { get; init; }

    internal double Cost(RectI frame, RectI target)
    {
        if (Resistance == 0 || frame == target || frame.IsEmpty || target.IsEmpty) return 0;
        double dx = Math.Abs(target.Left - (double)frame.Left) / frame.Width;
        double dy = Math.Abs(target.Top - (double)frame.Top) / frame.Height;
        double change = dx + dy + ReflowSensitivity * Math.Abs(Math.Log(target.Width / (double)frame.Width)) +
            .35 * Math.Abs(Math.Log(target.Height / (double)frame.Height));
        if (PriceLargeChanges)
        {
            // 用前后外框的交并比同时衡量平移、放缩。只对超过三分之一的差异逐渐加价，避免微调被反复计费。
            long overlap = frame.Intersect(target).Area;
            double changed = 1 - overlap / ((double)frame.Area + target.Area - overlap);
            double excess = Math.Max(0, changed - 1d / 3);
            // 位移与宽高已经分别计价。保留大幅变化的凸惩罚，额外权重从 2 减为 1，
            // 让能一次解除明显遮挡的完整方案有机会胜过只移动一小段的方案。
            change += excess * excess;
        }
        // 一次挪动兼改大小只打扰一次。判断错了仍要找边、恢复宽高，所以这笔代价
        // 不随松手时机打折。每轴沿用最近动作的相对尺度，最多计一份附带干扰基础价。
        double recovery = TaskCostBreakdown.ExtraWindowCost *
            (Math.Min(1, 12 * Math.Abs(target.Width - (double)frame.Width) / frame.Width) +
             Math.Min(1, 12 * Math.Abs(target.Height - (double)frame.Height) / frame.Height));
        static double Mid(RectI r) => r.X + .5 * r.Width;
        bool returning = RestoredFrame is { } old && (target == old || Math.Abs(Mid(target) - Mid(old)) < Math.Abs(Mid(frame) - Mid(old)));
        double timing = AssistedTarget == target ? .18 : returning ? .30 : Timing;
        return recovery + timing * (Resistance * change + .08 * RecentMove * Math.Min(1, 12 * change));
    }
}

internal static partial class IntentLayoutPlanner
{
    private static ContentViewport? MeasuredContent(WindowSnapshot window, TaskLayoutContext context) =>
        context.VideoHint is { } hint && window.Handle == hint.WindowHandle
            ? VideoViewportFit.From(window.VisualRect, hint)?.Geometry : null;

    private static TaskEvidence[] InferTask(VisibleWindow[] windows, RectI[] rects, TaskLayoutContext context)
    {
        var evidence = new List<TaskEvidence>();
        for (var i = 0; i < windows.Length; i++)
        for (var j = i + 1; j < windows.Length; j++)
        {
            var a = rects[i]; var b = rects[j];
            var affinity = TaskAffinity(windows[i].Window with { VisualRect = a }, windows[j].Window with { VisualRect = b }, context);
            var hint = context.PairHints?.FirstOrDefault(h =>
                (h.First == windows[i].Window.Handle && h.Second == windows[j].Window.Handle) ||
                (h.Second == windows[i].Window.Handle && h.First == windows[j].Window.Handle));
            var dx = Math.Abs(CenterX(a) - CenterX(b)) / Math.Max(1, Math.Min(a.Width, b.Width));
            var topDifference = Math.Abs(a.Top - b.Top) / (windows[i].Window.Dpi / 96.0);
            // 现有列只提供一个可选摆法，不排除并读候选，也不给对齐额外奖励。
            var column = dx < .3 && topDifference >= 20 && a.HorizontalOverlapRatio(b) >= .65;
            // 窗口的错位和遮挡描述当前摆法。没有任务证据时，并读和轮用都只保留相同的弱权重。
            double joint = .35, parked = .35;
            var source = "unknown-task";
            var uncertainty = .60;
            var focus = context.Focus;
            bool activePair = focus is { Companion: not 0 } &&
                (windows[i].Window.Handle == focus.Main && windows[j].Window.Handle == focus.Companion ||
                 windows[j].Window.Handle == focus.Main && windows[i].Window.Handle == focus.Companion);
            string? purpose = null;
            if (activePair)
            {
                bool coVisible = windows[i].VisibleRatio >= .25 && windows[j].VisibleRatio >= .25;
                bool configured = focus!.Evidence == "configured-pair";
                joint = Math.Max(joint, coVisible || configured ? .88 : .78);
                parked = Math.Min(parked, coVisible || configured ? .18 : .45);
                if (focus.Evidence == "handoff") { joint = .22; parked = .86; }
                // 摆放习惯可以认出搭档，但同一对宽窗也可能轮流使用。保留两种解释供本轮比较。
                purpose = focus.Evidence == "handoff" || focus.NavigationAncestors is { Length: > 0 } ? "alternate" :
                    configured ? "read-together" : null;
                // 往返说明两窗都重要。已有边缘叠放也支持“轮流使用”；不能用切换次数独自证明同时阅读。
                if (purpose == null && focus.Switches >= 2)
                    parked = Math.Max(parked, Math.Min(.85, .25 + a.Intersect(b).Area / (double)Math.Max(1, Math.Min(a.Area, b.Area))));
                if (focus.Evidence == "learned-working-pair" && purpose == null)
                {
                    // 历史位置只确定搭档。要增加同时阅读的权重，还要看到对方在本轮被共同使用。
                    nint peerHandle = focus.Companion;
                    joint = Math.Max(.35, context.Attention?.GetValueOrDefault(peerHandle)?.SharedUse ?? 0);
                    parked = .35;
                }
                source = focus.Evidence;
                uncertainty = configured ? .10 : focus.Switches > 0 ? coVisible ? .24 : .38 : .40;
            }
            else if (focus is { Main: not 0 } && context.Attention != null &&
                (windows[i].Window.Handle == focus.Main || windows[j].Window.Handle == focus.Main))
            {
                // 已有一位主要搭档时，另一扇近期与主窗共同操作的窗口仍可承担参考作用。
                var other = windows[i].Window.Handle == focus.Main ? windows[j] : windows[i];
                if (context.Attention.GetValueOrDefault(other.Window.Handle) is { } recent)
                {
                    double shared = recent.Association * recent.Input;
                    if (shared > joint)
                    {
                        joint = shared;
                        source = "recent-associated-input";
                    }
                }
            }
            var passive = context.WindowHints?.Any(h => h.PassiveVisual &&
                (h.Handle == windows[i].Window.Handle || h.Handle == windows[j].Window.Handle)) == true;
            if (passive) { joint = Math.Max(joint, .88); source += "+passive-visual"; uncertainty = .25; }
            bool sceneReference = context.Scene is { IntentReference: not 0 } scene &&
                (windows[i].Window.IsForeground && windows[j].Window.Handle == scene.IntentReference ||
                 windows[j].Window.IsForeground && windows[i].Window.Handle == scene.IntentReference);
            if (purpose == null && passive) purpose = "keep-in-view";
            // 兼看要求保留此刻露出的内容。它没有要求给后台窗重新分一栏宽度。
            if (sceneReference && context.Scene!.PrefersGlance(context.Scene.IntentReference, context))
            {
                purpose = "keep-in-view";
                joint = Math.Min(joint, parked);
                source = "scene:" + context.Scene.Settings!.Id;
            }
            var integrated = 0.0;
            if (hint is { Relation: not TaskRelation.Automatic })
            {
                joint = hint.Relation is TaskRelation.JointView or TaskRelation.Integrated ? 1 : 0;
                parked = hint.Relation == TaskRelation.Alternating ? 1 : 0;
                integrated = hint.Relation == TaskRelation.Integrated ? 1 : 0;
                if ((hint.Relation is TaskRelation.JointView or TaskRelation.Integrated) && windows.Length == 2) column = false;
                purpose = hint.Relation == TaskRelation.Alternating ? "alternate" : "read-together";
                uncertainty = 0;
                source = sceneReference && focus?.Evidence is "scene-read-together" or "scene-alternate"
                    ? "scene:" + context.Scene!.Settings!.Id : "explicit-task-hint";
            }
            evidence.Add(new(i, j, joint * affinity, parked * affinity, integrated, uncertainty, column, source, affinity, purpose));
        }
        return evidence.ToArray();
    }

    private static WindowLayoutObjective[] CompileObjectives(VisibleWindow[] windows, TaskEvidence[] relations,
        TaskLayoutContext context, AttentionTarget[]? goals, TaskEvidence? horizontalPair)
    {
        var joint = new double[windows.Length];
        var parked = new double[windows.Length];
        var ambiguity = new double[windows.Length];
        foreach (var r in relations)
        {
            Accumulate(r.First, r);
            Accumulate(r.Second, r);
        }
        void Accumulate(int index, TaskEvidence r)
        {
            joint[index] = Math.Max(joint[index], r.Joint);
            parked[index] = Math.Max(parked[index], r.Parked);
            ambiguity[index] = Math.Max(ambiguity[index], r.Uncertainty * Math.Min(r.Joint, r.Parked));
        }
        double overlay = goals?.FirstOrDefault(t => t.Role == AttentionRole.Main)?.PlacementStability ?? 0;
        var profile = context.Preferences;
        var content = windows.Select(v => MeasuredContent(v.Window, context)).ToArray();
        var surfaces = WorkingSurfaceObjective.Compile(windows, relations, goals, context, content);
        return windows.Select((visible, i) =>
        {
            var w = visible.Window;
            bool main = w.Handle == context.Focus?.Main, peer = w.Handle == context.Focus?.Companion;
            double read = windows.Length == 1 ? 0 : Math.Max(joint[i] * profile.JointVisibilityWeight,
                w.IsForeground ? .85 : .18 * parked[i]);
            if (context.Attention != null && !main && !peer)
                read *= .25 + .75 * (context.Attention.GetValueOrDefault(w.Handle)?.Weight ?? 0);
            bool alternate = context.PairHints?.Any(h => h.Relation == TaskRelation.Alternating &&
                (h.First == w.Handle || h.Second == w.Handle)) == true;
            // 露得少只能描述几何。显式整理没有任务线索时，深层窗也可能是用户希望打开的工作面。
            bool knownTask = context.PairPlanningEnabled && context.Focus is { Main: not 0 } &&
                (context.IsAutomaticLayout || context.Focus.Companion != 0);
            bool incidental = knownTask && !main && !peer && !w.IsForeground && !context.HasRecentInput(w.Handle) &&
                visible.VisibleRatio < .08 && context.PairHints?.Any(h => h.First == w.Handle || h.Second == w.Handle) != true;
            var hint = context.WindowHints?.FirstOrDefault(h => h.Handle == w.Handle);
            if (hint?.UsefulWidthDip is > 0 and <= 4000 || hint?.UsefulHeightDip is > 0 and <= 3000)
                read = Math.Max(read, profile.JointVisibilityWeight);
            double peerExposure = peer && context.PairPlanningEnabled && context.Focus?.Evidence != "handoff" &&
                !alternate && context.Scene?.PrefersGlance(w.Handle, context) != true &&
                context.Placement?.Any(p => p.Partner == w.Handle && p.RevealedCell >= 0) != true
                ? windows.Length * 1.5 : 0;
            if (hint?.PassiveVisual == true || hint?.MediaCompanion == true)
            {
                read = Math.Max(read, .55 * profile.JointVisibilityWeight);
                incidental = false;
            }
            bool sharesWidth = horizontalPair != null && (i == horizontalPair.First || i == horizontalPair.Second);
            return new WindowLayoutObjective(incidental ? .25 * read : read, peerExposure,
                incidental ? .5 * ambiguity[i] : ambiguity[i], incidental ? .6 : 0,
                MotionFor(visible, context, hint, Math.Max(overlay, goals?[i].PlacementStability ?? 0), sharesWidth), surfaces?[i])
                { Content = content[i] };
        }).ToArray();
    }

    // 手势、后处理和全局候选共用内容位移的价格；只有整理权限的入口可以发起一次新操作。
    internal static double AttentionInterruption(VisibleWindow visible, RectI target, TaskLayoutContext context,
        TaskWindowHint? hint, double stability = 0) =>
        MotionFor(visible, context, hint, stability).Cost(visible.Window.VisualRect, target);

    private static WindowMotionObjective MotionFor(VisibleWindow visible, TaskLayoutContext context, TaskWindowHint? hint,
        double stability, bool sharesWidth = false)
    {
        var w = visible.Window;
        if (context.Attention == null && !context.IsWorkspaceObservation &&
            context.GestureAnchor == 0 && context.FirstPlacementWindow == 0) return default;
        var signal = context.Attention?.GetValueOrDefault(w.Handle);
        bool reading = hint?.Role is WindowUseRole.Chat or WindowUseRole.Editor or WindowUseRole.FloatingEditor or
            WindowUseRole.Document or WindowUseRole.Note || hint?.TextFocus == true;
        double use = signal == null ? 0 : Math.Max(signal.Input, signal.Dwell * signal.Recency);
        double attention = .25 + Math.Clamp(visible.VisibleRatio, 0, 1) *
            ((w.IsForeground ? .55 : .16) + .70 * use + (hint?.PassiveVisual == true ? .3 : 0));
        // 每扇窗单独计价。刚滚动过的后台文档也可能在阅读；输入只影响候选方案的打断成本。
        if (context.IsWorkspaceObservation && context.ReadingInput?.GetValueOrDefault(w.Handle) is { } input)
            attention += visible.VisibleRatio * (.95 * input.Scrolling + .65 * input.CaretMotion);
        double repeat = Math.Clamp(signal?.RecentSystemPlacement ?? 0, 0, 1);
        bool initial = context.FirstPlacementWindow == w.Handle || hint?.InitialTextPlacement == true;
        // 自动整理时，后台正文的换行、列宽与控件会随着宽度一起变。切回用户已经摆好的窗口，这项代价仍然存在。
        bool background = !initial && context.IsAutomaticBackground(w);
        // 仅当两扇工作窗确实需要分宽时，少收一份后台换行成本。普通轮用时缩掉被挡的
        // 部分并没有多露出内容，仍按原来的两份计价。两种情况都按原面积核算可见收益。
        double widthCost = !background ? 0 : sharesWidth ? 1 : 2;
        double reflowSensitivity = (reading ? 1.25 : .55) + widthCost;
        // 松手和首次落位时用户正在重新定位视线；邻窗仍按自身正在承载的任务计价。
        bool placing = initial || context.ReleaseIntent != null && context.AllowGestureAssist && context.GestureAnchor == w.Handle;
        return new(attention + 12 * stability + 1.8 * repeat, reflowSensitivity, repeat,
            placing ? .30 : context.ExplicitArrange ? .45 : context.MouseDamping,
            context.AllowGestureAssist && context.GestureAnchor == w.Handle ? context.GestureTarget : null,
            context.Decision.Occasion == LayoutOccasion.Departure && context.GeometryOnlyWindow == w.Handle &&
                context.ReturnAnchors?.GetValueOrDefault(w.Handle)?.Restore is { } home ? home :
                context.Scene?.Lane is { } lane && lane.Front.Handle == w.Handle ? lane.Restore : null)
            { PriceLargeChanges = !initial && context.IsAutomaticLayout };
    }
}
