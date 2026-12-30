namespace NeatWin.Core;

internal static class WorkspacePriority
{
    // 应用画像和事后拟合共用这份事前名单。后台开着的窗口、临时避让的障碍都不增加协作人数。
    internal static nint[] Participants(IReadOnlyList<VisibleWindow> visible, TaskLayoutContext ctx)
    {
        if (ctx.Focus is not { Main: not 0 } focus ||
            visible.FirstOrDefault(v => v.Window.Handle == focus.Main) is not { } front) return [];
        var active = visible.Where(v => v.Window.IsManageable && !v.Window.IsTopmost && v.Window.Owner == 0 &&
            v.Window.MonitorHandle == front.Window.MonitorHandle && (v.Window.Handle == focus.Main ||
            v.Window.Handle == focus.Companion || v.VisibleRatio > 0 && (ctx.HasRecentInput(v.Window.Handle) ||
                ctx.BehaviorHints?.GetValueOrDefault(v.Window.Handle)?.SharedUse >= .5 ||
                WorkingSurfaceObjective.IsGlanceSurface(v.Window.Handle, ctx) &&
                ctx.Attention?.GetValueOrDefault(v.Window.Handle)?.Weight >= ForegroundHistory.WorkingAttention))).ToArray();
        var priority = Select(active, ctx);
        return active.Where(v => priority == null || priority.Contains(v.Window.Handle)).Select(v => v.Window.Handle).Take(4).ToArray();
    }

    // 限定同时占用阅读空间的成员。保留驻留、共同使用及无输入监看证据；不按层序或打开时间截断。
    internal static HashSet<nint>? Select(VisibleWindow[] group, TaskLayoutContext context)
    {
        if (group.Length <= 4 || context.Focus is not { Main: not 0 } focus || context.Attention == null) return null;
        double Priority(VisibleWindow item)
        {
            var h = item.Window.Handle;
            if (h == focus.Main) return 100;
            if (h == context.GestureAnchor) return 90;
            if (h == focus.Companion) return 80;
            var signal = context.Attention.GetValueOrDefault(h);
            var habit = context.BehaviorHints?.GetValueOrDefault(h);
            double use = signal == null ? 0 : signal.SharedUse + signal.Recency * signal.Dwell + .15 * signal.Input;
            double stability = context.VerifiedTaskMembers?.Contains(h) == true ? .4 : 0;
            if (WorkingSurfaceObjective.IsGlanceSurface(h, context)) return 5 + use;
            if (context.HasSharedView(h)) return 4 + use;
            return stability + use + (habit?.SharedUse ?? 0) - (habit?.ExitSoon ?? 0);
        }
        return group.OrderByDescending(Priority).ThenBy(v => v.Window.Handle).Take(4)
            .Select(v => v.Window.Handle).ToHashSet();
    }
}

internal sealed record ReturnAnchor(RectI? Placed, PointI? Click, int Hits, RectI? Restore = null);

// 只认真实手摆和从后台点回。自动落位不改写记忆，避免每轮小移累积成一次换边。
internal sealed class ReturnMemory
{
    private sealed record Entry(WindowSnapshot Source, int Instance, ReturnAnchor Anchor, long Tick);
    private readonly Dictionary<nint, Entry> _entries = [];
    internal void Clear() => _entries.Clear();
    internal void Place(WindowSnapshot w, int instance, long tick) =>
        _entries[w.Handle] = new(w, instance, new(w.VisualRect, null, 0), tick);

    internal void Click(WindowSnapshot w, int instance, PointI point, long tick)
    {
        if (w.IsForeground || !w.IsManageable || w.IsTopmost || !PointerAim.Contains(w.VisualRect, point)) return;
        var old = Get(w, instance, tick);
        int hits = old?.Click is { } p && MouseStroke.Distance(p, point) <= 48 * w.Dpi / 96d
            ? Math.Min(3, old.Hits + 1) : 1;
        _entries[w.Handle] = new(w, instance, new(old?.Placed, point, hits), tick);
    }

    private ReturnAnchor? Get(WindowSnapshot w, int instance, long tick) =>
        _entries.TryGetValue(w.Handle, out var e) && e.Instance == instance &&
        tick - e.Tick is >= 0 and <= 600_000 && WindowStateRules.Matches(e.Source, w, w.VisualRect)
            ? e.Anchor : null;

    internal Dictionary<nint, ReturnAnchor>? Bind(IReadOnlyList<WindowSnapshot> desktop, Func<WindowSnapshot,int> identity, long now)
    {
        if (_entries.Count == 0) return null;
        var result = new Dictionary<nint, ReturnAnchor>();
        foreach (var w in desktop)
            if (_entries.ContainsKey(w.Handle) && Get(w, identity(w), now) is { } anchor)
                result.Add(w.Handle, anchor);
        foreach (var h in _entries.Keys.Except(result.Keys).ToArray()) _entries.Remove(h);
        return result.Count == 0 ? null : result;
    }
}

internal sealed record ReturnAccess(WindowSnapshot Window, int Index, RectI Site, RectI? Placed, double Weight)
{
    internal static ReturnAccess[] Compile(VisibleWindow[] group, WindowSnapshot[] obstacles, TaskLayoutContext ctx)
    {
        if (ctx.ReturnAnchors == null && ctx.BehaviorHints == null) return [];
        var desktop = group.Select(v => v.Window).Concat(obstacles).ToArray();
        var result = new List<ReturnAccess>();
        foreach (var w in desktop)
        {
            if (w.IsForeground || w.IsTopmost || !w.IsManageable || w.Handle == ctx.Focus?.Main) continue;
            var anchor = ctx.ReturnAnchors?.GetValueOrDefault(w.Handle);
            var habit = ctx.BehaviorHints?.GetValueOrDefault(w.Handle);
            if (anchor == null && !(habit?.ReturnSoon > 0)) continue;
            int scale = Math.Max(1, (int)Math.Round(24 * w.Dpi / 96d));
            var r = w.VisualRect;
            bool hit = anchor?.Click is { } point && PointerAim.Hit(desktop, point)?.Handle == w.Handle;
            // 老点击区按屏幕坐标求交，未点过只用已露出的连续标题带，绝不把整窗面积当分母。
            var band = hit && anchor?.Click is { } p
                ? new RectI(p.X - scale, p.Y - scale / 2, scale * 2, scale)
                : new RectI(r.X, r.Y, r.Width, scale);
            List<RectI> pieces = [band.Intersect(r).Intersect(w.WorkArea)];
            foreach (var other in desktop)
                if (other.ZOrder < w.ZOrder && !other.IsLocalTo(w))
                    pieces = RectRegion.Subtract(pieces, other.VisualRect, 128);
            var site = pieces.Where(q => !q.IsEmpty && (hit ? PointerAim.Contains(q, anchor!.Click!.Value) :
                q.Width >= scale * 2 && q.Height >= scale * .65)).DefaultIfEmpty().MaxBy(q => q.Area);
            if (site.IsEmpty && anchor?.Placed == null) continue;
            double weight = hit ? .65 + .35 * anchor!.Hits : .25 + .55 * (habit?.ReturnSoon ?? 0);
            result.Add(new(w, Array.FindIndex(group, v => v.Window.Handle == w.Handle), site, anchor?.Placed, weight));
        }
        return result.ToArray();
    }

    internal static double Loss(ReturnAccess[] sites, VisibleWindow[] group, RectI[] boxes, int[] order)
    {
        double loss = 0;
        foreach (var a in sites)
        {
            var old = a.Window.VisualRect;
            var next = a.Index < 0 ? old : boxes[a.Index];
            if (a.Placed is { } home && next != old)
            {
                double Distance(RectI r) => (Math.Abs(r.Left - home.Left) + Math.Abs(r.Top - home.Top)) /
                    (double)Math.Max(1, home.Width + home.Height);
                loss += Math.Max(0, Distance(next) - Distance(old)) * 2;
            }
            if (a.Site.IsEmpty) continue;
            int z = a.Index < 0 ? a.Window.ZOrder : group[Array.IndexOf(order, a.Index)].Window.ZOrder;
            var remaining = a.Site.Intersect(next);
            List<RectI>? fragments = null;
            for (int rank = 0; rank < order.Length && group[rank].Window.ZOrder < z; rank++)
            {
                var cover = boxes[order[rank]];
                if (!cover.Intersect(remaining).IsEmpty)
                    fragments = RectRegion.Subtract(fragments ?? [remaining], cover, 128);
            }
            loss += a.Weight * (1 - (fragments?.Sum(p => p.Area) ?? remaining.Area) / (double)a.Site.Area);
        }
        return loss;
    }
}
