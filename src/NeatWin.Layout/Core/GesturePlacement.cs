namespace NeatWin.Core;

// 松手确定本次操作的工作位置和用户刚修改的轴。每个候选仍按实际内容、切回入口和打断成本计价。
internal sealed record GesturePlacement(RectI Release, bool EditedWidth, bool EditedHeight, bool CanTranslate)
{
    internal static TaskLayoutContext Resolve(TaskLayoutContext context, IReadOnlyList<VisibleWindow> visible)
    {
        if (!context.AllowGestureAssist || context.ExplicitArrange)
            return context with { ReleaseIntent = null, GestureTarget = null };
        if (context.RecentGesture is not { } gesture || context.GestureAnchor != gesture.WindowHandle ||
            visible.FirstOrDefault(v => v.Window.Handle == gesture.WindowHandle)?.Window is not { } window ||
            !window.IsForeground || !window.IsManageable || window.IsTopmost || window.Owner != 0 ||
            gesture.ProcessId != 0 && gesture.ProcessId != window.ProcessId ||
            window.VisualRect != gesture.EndRect || window.WorkArea != gesture.WorkArea ||
            gesture.StartRect.IsEmpty || gesture.EndRect.IsEmpty || gesture.WorkArea.IsEmpty || context.HoldsWorkAreaFrame(window))
            return context with { ReleaseIntent = null };

        var from = gesture.StartRect;
        var end = gesture.EndRect;
        double scale = (window.Dpi == 0 ? 96 : window.Dpi) / 96d;
        double travel = Math.Max(Math.Max(Math.Abs(end.Left - from.Left), Math.Abs(end.Top - from.Top)),
            Math.Max(Math.Abs(end.Right - from.Right), Math.Abs(end.Bottom - from.Bottom)));
        // 微调和高速掠过只更新手动记录。门槛描述动作，不量取到屏幕或邻窗边线的距离。
        if (travel < (gesture.Kind == ManualGestureKind.Move ? 24 : 8) * scale ||
            gesture.EndSpeedPixelsPerSecond > 2400 * scale) return context with { ReleaseIntent = null };
        var hints = context.WindowHints?.FirstOrDefault(h => h.Handle == window.Handle);
        if (hints is { Anchor: true } or { PassiveVisual: true } or { MediaCompanion: true } ||
            WindowUseRoles.IsFloating(hints?.Role ?? WindowUseRole.Unknown) || hints?.FloatingAffinity >= .5 ||
            context.VideoHint?.WindowHandle == window.Handle) return context with { ReleaseIntent = null };

        var focus = context.Focus;
        var peer = focus?.Main == window.Handle ? focus.Companion : 0;
        var preference = context.Placement?.FirstOrDefault(p => p.Window == window.Handle && (p.Partner == 0 || p.Partner == peer));
        bool sizeEvidence = preference is { PreferWidth: true, WidthConfidence: >= .4 } or { Height: > 0, HeightConfidence: >= .4 } ||
            hints?.UsefulWidthDip > 0 || hints?.UsefulHeightDip > 0;
        bool alternate = focus?.Evidence is "handoff" or "navigation-return" || focus?.Navigation is { Length: > 0 } ||
            context.PairHints?.Any(p => p.Relation == TaskRelation.Alternating &&
                (p.First == window.Handle && p.Second == peer || p.Second == window.Handle && p.First == peer)) == true ||
            context.Scene?.Lane != null;
        // 单窗明显向中央工作区靠近可以补足阅读尺寸。已经适合轮流使用的叠放需要独立的尺寸证据。
        double center = window.WorkArea.Left + window.WorkArea.Width / 2d;
        double distance = Math.Abs(end.Left + end.Width / 2d - center);
        bool readingMove = gesture.Kind == ManualGestureKind.Move && distance <= window.WorkArea.Width * .18 &&
            Math.Abs(from.Left + from.Width / 2d - center) - distance >= window.WorkArea.Width * .10;
        bool workingPeer = peer != 0 && !alternate && visible.Any(v => v.Window.Handle == peer &&
            v.Window.MonitorHandle == window.MonitorHandle && v.Window.WorkArea == window.WorkArea && v.Window.IsManageable) &&
            context.WindowHints?.Any(h => h.Handle == peer && (h.PassiveVisual || h.MediaCompanion)) != true &&
            context.Scene?.PrefersGlance(peer, context) != true;
        if (!sizeEvidence && !workingPeer && !(readingMove && !alternate)) return context with { ReleaseIntent = null };
        return context with { ReleaseIntent = new(end, from.Width != end.Width, from.Height != end.Height,
            gesture.Kind != ManualGestureKind.Move && (workingPeer || preference is { PositionConfidence: >= .4 })) };
    }

    internal bool Allows(WindowSnapshot window, RectI target, TaskLayoutContext context)
    {
        if (window.VisualRect != Release || target.Intersect(window.WorkArea) != target ||
            EditedWidth && target.Width != Release.Width || EditedHeight && target.Height != Release.Height ||
            context.HoldsTextView(window) && target.Width != Release.Width ||
            context.LimitReturn(window, target) != target || !context.PreservesReleasedSide(window, target)) return false;
        // 鼠标选定的工作面仍覆盖原中心；向外放大或为了露出搭档而就近让位，都无需跳到另一侧。
        var center = new PointI(Release.Left + Release.Width / 2, Release.Top + Release.Height / 2);
        if (target.Left > center.X || target.Right <= center.X || target.Top > center.Y || target.Bottom <= center.Y) return false;
        if (CanTranslate) return true;
        // 拖动表达落点。收缩或扩张可以从任一侧进行，只允许随尺寸变化的位移。
        return PreservesAxis(Release.Left, Release.Right, target.Left, target.Right) &&
            PreservesAxis(Release.Top, Release.Bottom, target.Top, target.Bottom);
    }

    private static bool PreservesAxis(int start, int end, int nextStart, int nextEnd) =>
        nextStart <= start && nextEnd >= end || nextStart >= start && nextEnd <= end;
}
