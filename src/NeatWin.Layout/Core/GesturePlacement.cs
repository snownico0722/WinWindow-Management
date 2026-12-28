namespace NeatWin.Core;

internal enum ReleaseScope { Assist, Resize, Continuing, Reveal }

// 松手确定本次操作的工作位置和用户刚修改的轴。每个候选仍按实际内容、切回入口和打断成本计价。
internal sealed record GesturePlacement(RectI Release, bool EditedWidth, bool EditedHeight, bool CanTranslate)
{
    internal static bool FollowsPeerEdit(TaskLayoutContext context, nint peer)
    {
        if (!context.AllowGestureAssist || context.ExplicitArrange || context.RecentGesture is not { } gesture ||
            context.GestureAnchor != gesture.WindowHandle || gesture.WindowHandle == peer ||
            context.Attention?.GetValueOrDefault(peer)?.LastEdit is not { } edit) return false;
        // 两个时间都相对于同一份快照。减去采集开销和本次拖动时长，得到前一次松手到本次起手的间隔。
        long elapsed = context.Attention.GetValueOrDefault(gesture.WindowHandle)?.LastEdit?.AgeMs ?? 0;
        long gap = edit.AgeMs - elapsed - gesture.DurationMilliseconds;
        return gap is >= 0 and <= TaskLayoutSession.GestureLifetimeMilliseconds;
    }

    // 只有本次真实松手可以改变辅助范围。开窗、切换、显式整理即使带着旧手势也不受限制。
    internal static ReleaseScope Scope(TaskLayoutContext context, IReadOnlyList<WindowSnapshot> desktop)
    {
        if (!context.AllowGestureAssist || context.ExplicitArrange || context.GestureAnchor == 0 ||
            context.RecentGesture is not { } g || context.GestureAnchor != g.WindowHandle ||
            desktop.FirstOrDefault(w => w.Handle == g.WindowHandle) is not { IsForeground: true } main ||
            g.ProcessId != 0 && main.ProcessId != g.ProcessId || main.VisualRect != g.EndRect ||
            main.WorkArea != g.WorkArea || g.StartRect.IsEmpty || g.EndRect.IsEmpty) return ReleaseScope.Assist;

        var here = context.Attention?.GetValueOrDefault(main.Handle);
        if (here?.LastEdit?.Regrabbed == true || here?.RecentReturn?.MatchesRelease(g) == true)
            return ReleaseScope.Continuing;
        // 真实共享中缝已在派发时单独处理。单独拉边是一次完成的编辑，不能顺手再动旁边的窗口。
        if (g.Kind != ManualGestureKind.Move) return ReleaseScope.Resize;

        if (context.Focus is not { } focus || main.Handle != focus.Main || focus.Companion == 0 ||
            desktop.FirstOrDefault(w => w.Handle == focus.Companion) is not { } peer ||
            peer.WorkArea != g.WorkArea || peer.MonitorHandle != main.MonitorHandle) return ReleaseScope.Assist;
        // 一扇刚摆好就抓另一扇。按起手而非松手认定连续性，不因第二次慢慢拖而失效。
        if (FollowsPeerEdit(context, peer.Handle)) return ReleaseScope.Continuing;

        // 人已在给搭档腾空间。旧的中心、叠放比例和缺省舒适宽度均不能作为把空间占回去的依据。
        // 单次移动有独立尺寸依据时仍可比较跟手调整；上面的连续手摆优先于历史。
        var surface = peer.VisualRect.Intersect(g.WorkArea);
        return g.StartRect.Intersect(surface).Area > g.EndRect.Intersect(surface).Area &&
            !HasSizeEvidence(Preference(context, main.Handle, peer.Handle),
                context.WindowHints?.FirstOrDefault(h => h.Handle == main.Handle))
            ? ReleaseScope.Reveal : ReleaseScope.Assist;
    }

    private static PlacementPreference? Preference(TaskLayoutContext context, nint handle, nint peer) =>
        context.Placement?.FirstOrDefault(p => p.Window == handle && (p.Partner == 0 || p.Partner == peer));

    private static bool HasSizeEvidence(PlacementPreference? preference, TaskWindowHint? hints) =>
        preference is { PreferWidth: true, WidthConfidence: >= .4 } or { Height: > 0, HeightConfidence: >= .4 } ||
        hints?.UsefulWidthDip > 0 || hints?.UsefulHeightDip > 0;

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
        var preference = Preference(context, window.Handle, peer);
        bool sizeEvidence = HasSizeEvidence(preference, hints);
        bool alternate = focus?.Evidence is "handoff" or "navigation-return" || focus?.Navigation is { Length: > 0 } ||
            context.PairHints?.Any(p => p.Relation == TaskRelation.Alternating &&
                (p.First == window.Handle && p.Second == peer || p.Second == window.Handle && p.First == peer)) == true ||
            context.Scene?.Lane != null;
        // 到达某个坐标只说明用户选择了落点。连续阅读来自本窗的实际滚动，尺寸也可由历史或用途独立给出。
        bool reading = gesture.Kind == ManualGestureKind.Move && context.InstanceUses?.GetValueOrDefault(window.Handle) == "reading";
        bool workingPeer = peer != 0 && !alternate && visible.Any(v => v.Window.Handle == peer &&
            v.Window.MonitorHandle == window.MonitorHandle && v.Window.WorkArea == window.WorkArea && v.Window.IsManageable) &&
            context.WindowHints?.Any(h => h.Handle == peer && (h.PassiveVisual || h.MediaCompanion)) != true &&
            context.Scene?.PrefersGlance(peer, context) != true;
        if (!sizeEvidence && !workingPeer && !(reading && !alternate)) return context with { ReleaseIntent = null };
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
