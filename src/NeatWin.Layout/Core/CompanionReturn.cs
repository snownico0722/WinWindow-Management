namespace NeatWin.Core;

// 历史只说明这种搭配是否常回摆。执行坐标永远取自本轮、同一主窗实例的亲手让位。
internal sealed class CompanionReturn
{
    private sealed record Episode(WindowSnapshot Window, int Instance, WindowSnapshot Peer, int PeerInstance, RectI Home,
        string MainType, string PeerType, long Start);
    private sealed record Example(Episode Move, long Confirmed);
    private readonly List<Example> _examples = [];
    private Episode? _adjusted, _departed;
    private long _departure;
    private (string Request, Episode Move)? _undo;
    internal int Opportunities { get; private set; }
    internal int Confirmations { get; private set; }
    internal int Proposals { get; private set; }
    internal int Applied { get; private set; }
    internal int Ambiguous { get; private set; }

    internal void Verified(LayoutRunObservation run)
    {
        if (run.Outcome == "observed-match" && run.SubmitGuard == null && run.SubmissionFailures is not { Length: > 0 } &&
            run.Targets is [var target] && run.Layers.Length == 0 &&
            run.Actual?.Windows.Any(w => w.Id == target.Id && WindowStateRules.Near(w.Rect, target.Target)) == true &&
            run.Groups.Any(g => g.Selected == "companion-return" && g.Ids.Contains(target.Id))) Applied++;
    }

    internal void Clear()
    {
        _adjusted = _departed = null;
        _undo = null;
        _examples.Clear();
        Opportunities = Confirmations = Proposals = Applied = Ambiguous = 0;
    }

    // 离场当轮没有权限回摆就到此为止。不能把早已离开的搭档归因给下一次无关的关窗。
    internal void FinishRequest(IReadOnlyList<WindowSnapshot> desktop, Func<WindowSnapshot, int> identity)
    {
        if (_adjusted is not { } e) return;
        var peer = desktop.FirstOrDefault(w => w.Handle == e.Peer.Handle);
        if (peer == null || peer.ProcessId != e.Peer.ProcessId || identity(peer) != e.PeerInstance) _adjusted = null;
    }

    // 工具栏能撤销的始终是最后一次提交。期间手摆别的窗口不应把撤销归到新一轮。
    internal void Submitted(string? request) =>
        _undo = request != null && _departed != null ? (request, _departed) : null;

    internal void Undo(string? request)
    {
        if (_undo is not { } undo || request != undo.Request) return;
        _examples.RemoveAll(x => Similar(x.Move, undo.Move));
        if (_departed == undo.Move) _departed = null;
        _undo = null;
    }

    private static bool Neighbor(WindowSnapshot w, WindowSnapshot current) => w.Handle != current.Handle &&
        w.IsManageable && w.MonitorHandle == current.MonitorHandle && w.Owner == 0 && !w.IsTopmost;

    // 只处理让出和新占的两块区域。按前后次序扣掉已分配的像素，不对每个后台窗重算整桌可读性。
    private WindowSnapshot? Beneficiary(WindowSnapshot w, RectI before, RectI after, IReadOnlyList<WindowSnapshot> desktop)
    {
        var exposed = RectRegion.Subtract(before, after);
        if (exposed.Sum(r => r.Area) < .06 * before.Area) return null;
        var hidden = RectRegion.Subtract(after, before);
        WindowSnapshot? best = null;
        long first = 0, second = 0;
        foreach (var o in desktop.OrderBy(o => o.ZOrder))
        {
            if (o.Handle == w.Handle || o.IsLocalTo(w)) continue;
            var rect = o.VisualRect;
            long gain = exposed.Sum(piece => piece.Intersect(rect).Area);
            long loss = hidden.Sum(piece => piece.Intersect(rect).Area);
            if (gain > loss && o.ZOrder > w.ZOrder && Neighbor(o, w))
            {
                long net = gain - loss;
                if (net > first) { second = first; first = net; best = o; }
                else second = Math.Max(second, net);
            }
            if (gain > 0) exposed = RectRegion.Subtract(exposed, rect);
            if (loss > 0) hidden = RectRegion.Subtract(hidden, rect);
            if (exposed.Count == 0) break;
            // 极端碎片可能被截断。此时无法证明搭档唯一。
            if (exposed.Count >= 256 || hidden.Count >= 256) return null;
        }
        if (first < .06 * before.Area) return null;
        if (second >= .6 * first) { Ambiguous++; return null; }
        return best;
    }

    private static bool NearHome(RectI a, RectI b, uint dpi) =>
        WindowStateRules.Near(a, b, Math.Max(8, (int)Math.Round(18 * dpi / 96d)));

    internal void Manual(WindowSnapshot w, int instance, RectI from, IReadOnlyList<WindowSnapshot> desktop, long tick,
        Func<WindowSnapshot, int> identity, Func<WindowSnapshot, string?>? type = null)
    {
        if (!w.IsForeground || !w.IsManageable || w.IsTopmost || w.Owner != 0 || from == w.VisualRect) return;
        var previous = _departed;
        _adjusted = _departed = null;
        if (previous != null && previous.Instance == instance && tick - _departure is >= 0 and <= 30_000 &&
            WindowStateRules.Matches(previous.Window, w, w.VisualRect) && !desktop.Any(o => o.Handle == previous.Peer.Handle))
        {
            if (NearHome(w.VisualRect, previous.Home, w.Dpi) && WindowStateRules.Near(from, previous.Window.VisualRect))
            {
                if (_examples.Count >= 32) _examples.RemoveAt(0);
                _examples.Add(new(previous, tick));
                Confirmations++;
                return;
            }
            // 刚刚摆回后又被用户拉走，或用户另选落点，只撤下这类搭配的证据。
            if (NearHome(from, previous.Home, w.Dpi) || WindowStateRules.Near(from, previous.Window.VisualRect))
                _examples.RemoveAll(x => Similar(x.Move, previous));
        }

        var visible = from.Intersect(w.WorkArea);
        if (visible.IsEmpty || w.VisualRect.Intersect(w.WorkArea).IsEmpty || w.ProcessId == 0) return;
        Opportunities++;
        // 只要求有一个主要受益者。小幅露出的无关后台窗不占名额，两个收益相近时放弃归因。
        var peer = Beneficiary(w, visible, w.VisualRect.Intersect(w.WorkArea), desktop);
        if (peer == null || peer.ProcessId == 0) return;
        // 只有应用路径和窗口类都可核实时才跨实例复用，否则退回当前实例。
        string Key(WindowSnapshot item, int id) => type?.Invoke(item) is { Length: > 0 } key ? key : $"instance-{id}";
        int peerInstance = identity(peer);
        string main = Key(w, instance), other = Key(peer, peerInstance);
        if (main == other) return;
        _adjusted = new(w, instance, peer, peerInstance, from, main, other, tick);
    }

    private static bool Similar(Episode a, Episode b)
    {
        if (a.MainType != b.MainType || a.PeerType != b.PeerType ||
            a.Window.WorkArea != b.Window.WorkArea || a.Window.Dpi != b.Window.Dpi) return false;
        // 比较让位方向和幅度，容许手摆误差与小范围漂移，避免把反方向或完全不同的用法合并。
        var area = a.Window.WorkArea;
        int dx = Math.Max(12, area.Width / 17), dy = Math.Max(12, area.Height / 17);
        static bool Close(RectI x, RectI y, int h, int v) => Math.Abs(x.X - y.X) <= h && Math.Abs(x.Y - y.Y) <= v &&
            Math.Abs(x.Width - y.Width) <= h && Math.Abs(x.Height - y.Height) <= v;
        static RectI Change(Episode e) => new(e.Window.VisualRect.Left - e.Home.Left, e.Window.VisualRect.Top - e.Home.Top,
            e.Window.VisualRect.Right - e.Home.Right, e.Window.VisualRect.Bottom - e.Home.Bottom);
        return Close(Change(a), Change(b), dx, dy) && Close(a.Home, b.Home, 2 * dx, 2 * dy) &&
            Close(a.Peer.VisualRect, b.Peer.VisualRect, 2 * dx, 2 * dy);
    }

    internal RectI? Depart(WindowSnapshot front, int instance, IReadOnlyList<WindowSnapshot> desktop, long tick)
    {
        var e = _adjusted;
        if (e == null) return null;
        // 无关窗口先离开，不消费本轮。原搭档尚在（包括句柄复用）时绝不执行。
        if (desktop.Any(o => o.Handle == e.Peer.Handle)) return null;
        _adjusted = null;
        if (e.Instance != instance || !front.IsForeground || tick - e.Start is < 500 or > 600_000 ||
            !WindowStateRules.Matches(e.Window, front, e.Window.VisualRect)) return null;
        _departed = e;
        _departure = tick;
        // 会话内最近的两次一致恢复即可提出候选。一小时后旧样本权重减半。
        _examples.RemoveAll(x => tick - x.Confirmed is < 0 or > 14_400_000);
        double support = _examples.Where(x => Similar(x.Move, e)).Sum(x => Math.Pow(.5, (tick-x.Confirmed) / 3_600_000d));
        if (support < 1.5 || !Safe(front, e.Home, desktop)) return null;
        Proposals++;
        return e.Home;
    }

    internal static bool Safe(WindowSnapshot front, RectI home, IReadOnlyList<WindowSnapshot> desktop)
    {
        if (!front.IsForeground || !front.IsManageable || front.Owner != 0 || front.IsTopmost || home.IsEmpty) return false;
        var area = front.WorkArea;
        if (home.Intersect(area) != home && !AttentionLayout.UsableOuterEdge(home, area,
            IntentLayoutPlanner.ScreenExposure(home, [], area, front.Dpi), front.Dpi)) return false;
        // 回摆不挪动旁人。已被原外框覆盖的部分可继续重叠，不能借旧习惯新盖住第三窗。
        foreach (var w in desktop)
        {
            if (w.Handle == front.Handle || w.IsLocalTo(front)) continue;
            var covered = w.VisualRect.Intersect(home).Intersect(area);
            if (!covered.IsEmpty && covered.Intersect(front.VisualRect) != covered) return false;
        }
        return true;
    }
}
