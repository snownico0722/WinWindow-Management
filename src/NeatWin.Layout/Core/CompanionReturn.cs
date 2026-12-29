namespace NeatWin.Core;

// 同一实例给搭档让出空间，搭档离场后又亲手回到旧外框。只比较这两个端点，不推断离场原因。
internal sealed class CompanionReturn
{
    private sealed record Episode(WindowSnapshot Window, int Instance, WindowSnapshot Peer, int PeerInstance, RectI Home, long Start);
    private Episode? _adjusted, _departed, _confirmed;
    private long _departure;
    private int _hits;

    internal void Clear()
    {
        _adjusted = _departed = _confirmed = null;
        _hits = 0;
    }

    private static bool Neighbor(WindowSnapshot w, WindowSnapshot current) => w.Handle != current.Handle &&
        w.IsManageable && w.MonitorHandle == current.MonitorHandle && w.Owner == 0 && !w.IsTopmost;

    internal void Manual(WindowSnapshot w, int instance, RectI from, IReadOnlyList<WindowSnapshot> desktop, long tick,
        Func<WindowSnapshot,int> identity)
    {
        if (!w.IsForeground || !w.IsManageable || w.IsTopmost || w.Owner != 0 || from == w.VisualRect) return;
        var peers = desktop.Where(o => Neighbor(o,w)).Take(2).ToArray();
        var previous = _departed;
        _adjusted = _departed = null;
        if (previous != null && previous.Instance == instance && peers.Length == 0 &&
            tick - _departure is >= 0 and <= 30_000 && WindowStateRules.Matches(previous.Window, w, previous.Home) &&
            WindowStateRules.Near(from, previous.Window.VisualRect))
        {
            _hits = Same(previous, tick) ? Math.Min(3, _hits + 1) : 1;
            _confirmed = previous;
            return;
        }
        if (previous != null && !(peers.Length == 1 && WindowStateRules.Near(previous.Home, from))) Clear();
        // 混合任务、在屏外拿回的窗口、未给搭档腾出空间的调整均不给样本。
        if (peers is not [var peer] || peer.ProcessId == 0 || w.ProcessId == 0 || peer.ProcessId == w.ProcessId ||
            from.Intersect(w.WorkArea) != from || w.VisualRect.Intersect(w.WorkArea) != w.VisualRect ||
            from.Intersect(peer.VisualRect).Area - w.VisualRect.Intersect(peer.VisualRect).Area < .08 * from.Area) return;
        _adjusted = new(w, instance, peer, identity(peer), from, tick);
    }

    private bool Same(Episode e, long tick) => _confirmed is { } old && tick - old.Start is >= 0 and <= 600_000 &&
        e.Instance == old.Instance && e.PeerInstance == old.PeerInstance && e.Peer.ProcessId == old.Peer.ProcessId && e.Peer.Handle == old.Peer.Handle &&
        WindowStateRules.Matches(old.Window, e.Window, old.Window.VisualRect, 8) &&
        WindowStateRules.Matches(old.Peer, e.Peer, old.Peer.VisualRect, 8) && WindowStateRules.Near(e.Home, old.Home, 8);

    internal RectI? Depart(WindowSnapshot front, int instance, IReadOnlyList<WindowSnapshot> desktop, long tick)
    {
        var e = _adjusted;
        _adjusted = null;
        if (e == null || e.Instance != instance || !front.IsForeground ||
            tick - e.Start is < 500 or > 180_000 || !WindowStateRules.Matches(e.Window, front, e.Window.VisualRect) ||
            desktop.Any(o => o.Handle == e.Peer.Handle || Neighbor(o,front))) return null;
        _departed = e;
        _departure = tick;
        return _hits >= 2 && Same(e, tick) ? e.Home : null;
    }
}
