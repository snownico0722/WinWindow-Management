using NeatWin.Core;
using System.Diagnostics;

namespace NeatWin.Windows;

public sealed record WindowMoveFailure(TidyMove Move, int Win32Error);
internal sealed record LayerSubmission(WindowLayerOrder Order, string Outcome, int? Error = null);

public sealed record LayoutApplication(IntentLayoutPlan Plan, string[] Notes)
{
    internal string? Guard { get; init; }
    internal double? PreflightMs { get; init; }
    internal double? LayersMs { get; init; }
    internal double? GeometryMs { get; init; }
    internal LayerSubmission[] LayerSubmissions { get; init; } = [];
    internal IReadOnlyDictionary<nint, string> GeometryGuards { get; init; } = new Dictionary<nint, string>();
    public bool Interrupted { get; init; }
    internal long? FirstGeometrySubmittedTick { get; init; }
    internal long? GestureWindowSubmittedTick { get; init; }
    public WindowSnapshot? MinimizeRequested { get; init; }
    public IReadOnlyList<WindowMoveFailure> Failures { get; init; } = [];
}

public sealed partial class WindowManager
{
    private static bool InteractionChanged(nint? automaticForeground) => automaticForeground.HasValue
        ? !NativeWindowActivity.AllowsAutomaticPlacement(automaticForeground.Value) : NativeWindowActivity.IsMoving;

    public LayoutApplication ApplyLayout(IntentLayoutPlan plan) => ApplyLayout(plan, null);

    internal LayoutApplication ApplyLayout(IntentLayoutPlan plan, nint? automaticForeground, TaskLayoutContext? context = null,
        nint gestureWindow = default, ForegroundReading? initialReading = null, ForegroundReading? workspaceReading = null,
        Func<TidyMove, bool>? allowsMove = null, Func<IReadOnlyList<WindowSnapshot>, IReadOnlyList<WindowSnapshot>>? layoutView = null,
        Func<IReadOnlyList<WindowSnapshot>, IntentLayoutPlan, bool>? deferForPointer = null)
    {
        long start = Stopwatch.GetTimestamp();
        LayoutApplication Stop(string guard, string note, bool interrupted = false) =>
            new(plan with { Moves = [], Layers = [] }, [note])
            { Guard = guard, Interrupted = interrupted, PreflightMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds };
        // 原位胜出的请求没有原生位置或层级需要核验。输入门槛仍要保护稍后的独立回收路径。
        if (plan.Moves.Count == 0 && plan.Layers.Count == 0)
            return InteractionChanged(automaticForeground)
                ? Stop("input-changed", "检测到新的手动调整，未覆盖窗口位置。", true)
                : new(plan, []) { PreflightMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds };
        var current = Capture();
        var needed = plan.Moves.Select(m => m.Window).Concat(plan.Layers.SelectMany(l => l.FrontToBack))
            .GroupBy(w => w.Handle).Select(g => g.First()).ToArray();
        bool NewInputAfterRelease(IReadOnlyList<WindowSnapshot> desktop, ForegroundReading? reading = null)
        {
            if (gestureWindow == 0 || workspaceReading is not { } start) return false;
            var live = reading ?? ForegroundReading.Read(desktop.FirstOrDefault(w => w.IsForeground));
            return live.Root != start.Root || live.Focus != start.Focus || live.LastInput != start.LastInput || live.Caret && !start.Caret;
        }
        // 求解和松手预览可以早于最近一次回拖。提交整组前再核对，避免只执行旧方案的一半。
        if (InteractionChanged(automaticForeground))
            return Stop("input-changed", "检测到新的手动调整，未覆盖窗口位置。", true);
        ForegroundReading? releaseReading = gestureWindow != 0 && workspaceReading.HasValue
            ? ForegroundReading.Read(current.FirstOrDefault(w => w.IsForeground)) : null;
        if (NewInputAfterRelease(current, releaseReading) || allowsMove != null && plan.Moves.Any(m => !allowsMove(m)))
            return Stop("input-changed", "检测到新的手动调整，未覆盖窗口位置。", true);
        // 即使方案只动搭档，主窗的松手位置仍是这轮任务预测的依据。
        if ((gestureWindow != 0 || plan.IsDividerGesture) && context?.RecentGesture is { } release &&
            !current.Any(w => w.Handle == release.WindowHandle && w.ProcessId == release.ProcessId && w.VisualRect == release.EndRect &&
                w.IsForeground && w.WorkArea == release.WorkArea))
            return Stop("release-changed", "松手窗口已变化。", true);
        if (needed.Any(w => !current.Any(c => c.Handle == w.Handle &&
            c.IsManageable && WindowStateRules.Matches(w, c, w.VisualRect))))
            return Stop("desktop-changed", "桌面在规划后发生变化，本次未执行。");

        // A click can enter an edit field in the same foreground HWND during a solve.
        // Read the input queue again immediately before sending the automatic layout.
        nint ProtectedInputRoot(IReadOnlyList<WindowSnapshot> desktop, ForegroundReading? reading = null)
        {
            if (context is not { ExplicitArrange: false } || needed.Length == 0 || !automaticForeground.HasValue) return 0;
            var live = reading ?? ForegroundReading.Read(desktop.FirstOrDefault(w => w.IsForeground));
            if (initialReading is { } initial)
                return initial.AllowsInitialPlacement(live) ? 0 : automaticForeground.Value;
            // 后台求解时用户又开始操作，普通浏览器未必暴露系统插入点。只保护当前视图，仍允许邻窗自己改善。
            if (workspaceReading is { } start && (live.Root != start.Root || live.LastInput != start.LastInput))
                return automaticForeground.Value;
            return live.Caret ? live.Root : 0;
        }
        var caret = ProtectedInputRoot(current, releaseReading);
        var working = layoutView?.Invoke(current) ?? current;
        if (context != null && (!IntentLayoutPlanner.TextViewAcceptsPlan(working, plan, context, caret) ||
            plan.Layers.Count > 0 && !IntentLayoutPlanner.TextViewAcceptsPlan(working, plan with { Moves = [] }, context, caret)))
            return Stop("reading-protected", "已保留当前文字窗口的阅读位置。",
                caret != 0 && context.WindowHints?.Any(h => h.Handle == caret && h.TextFocus) != true);

        if (plan.Scene is { } scene && (!scene.Allows(working, plan) ||
            plan.Layers.Count > 0 && !scene.Allows(working, plan with { Moves = [] })))
            return Stop("reference-protected", "当前参照窗的可见区域已变化，本轮保留现场。");
        // 鼠标正靠近的落点同时受几何与层序影响。在第一项变更前用实际桌面核对，避免只执行半组。
        if (needed.Length != 0 && deferForPointer?.Invoke(current, plan) == true)
            return Stop("pointer-conflict", "指针正在靠近窗口，本轮未调整位置或层级。", true);
        double preflightMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long layerStart = Stopwatch.GetTimestamp();
        var layerSubmissions = new List<LayerSubmission>();
        var geometryGuards = new Dictionary<nint, string>();
        var accepted = plan;
        var afterLayers = current;
        var notes = new List<string>();
        bool layersFailed = false;
        // 纯几何调整无需建立层级提交表。涉及堆叠时仍核验实际层序，再处理依赖它的几何。
        if (plan.Layers.Count != 0)
        {
            var targetRects = plan.Moves.ToDictionary(m => m.Window.Handle, m => m.TargetVisualRect);
            notes.AddRange(ApplyLayers(plan.Layers, targetRects, automaticForeground, layerSubmissions));
            afterLayers = Capture();
            var failed = plan.Layers.Where(l =>
                !WindowLayerSafety.CanReorder(l.FrontToBack, afterLayers, targetRects) || !WindowLayerSafety.MatchesOrder(l, afterLayers)).ToArray();
            layersFailed = failed.Length != 0;
            var failedHandles = failed.SelectMany(l => l.FrontToBack.Select(w => w.Handle)).ToHashSet();
            accepted = plan with
            {
                Moves = plan.Moves.Where(m => !failedHandles.Contains(m.Window.Handle)).ToArray(),
                Layers = plan.Layers.Except(failed).ToArray(),
            };
            foreach (var handle in failedHandles) geometryGuards[handle] = "dependent-layer-failed";
            if (layersFailed) notes.Add("指定层级未实现，未套用依赖该层级的窗口位置。");
        }
        double layersMs = Stopwatch.GetElapsedTime(layerStart).TotalMilliseconds;
        var afterCaret = plan.Layers.Count > 0 || initialReading.HasValue || workspaceReading.HasValue ? ProtectedInputRoot(afterLayers) : caret;
        var afterWorking = ReferenceEquals(afterLayers, current) ? working : layoutView?.Invoke(afterLayers) ?? afterLayers;
        bool readingChanged = false;
        if (context != null && (layersFailed || afterCaret != caret) &&
            !IntentLayoutPlanner.TextViewAcceptsPlan(afterWorking, accepted with { Layers = [] }, context, afterCaret))
        {
            foreach (var move in accepted.Moves) geometryGuards[move.Window.Handle] = "reading-protected";
            accepted = accepted with { Moves = [] };
            readingChanged = afterCaret != 0 && afterCaret != caret;
            notes.Add("层级变化后已保留当前文字窗口的阅读位置。");
        }
        if (layersFailed && accepted.Scene?.Allows(afterWorking, accepted with { Layers = [] }) == false)
        {
            foreach (var move in accepted.Moves) geometryGuards[move.Window.Handle] = "reference-protected";
            accepted = accepted with { Moves = [] };
            notes.Add("层级未完全实现，已保留后台参照窗的可见区域。");
        }
        long geometryStart = Stopwatch.GetTimestamp();
        bool deferMoves = CanDeferMoves(accepted.Moves);
        bool interrupted = InteractionChanged(automaticForeground) || NewInputAfterRelease(afterLayers) ||
            allowsMove != null && accepted.Moves.Any(m => !allowsMove(m));
        if (interrupted)
        {
            foreach (var move in accepted.Moves) geometryGuards[move.Window.Handle] = "input-changed";
            accepted = accepted with { Moves = [] };
            notes.Add("检测到新的手动调整，未覆盖窗口位置。");
        }
        var failures = SubmitMoves(accepted.Moves, deferMoves && !interrupted, notes, gestureWindow, out var firstSubmit, out var gestureSubmit);
        if (failures.Count > 0)
        {
            var refused = failures.Select(f => f.Move.Window.Handle).ToHashSet();
            accepted = accepted with { Moves = accepted.Moves.Where(m => !refused.Contains(m.Window.Handle)).ToArray() };
        }
        return new(accepted, notes.ToArray()) { Failures = failures, Interrupted = interrupted || readingChanged,
            FirstGeometrySubmittedTick = firstSubmit, GestureWindowSubmittedTick = gestureSubmit,
            PreflightMs = preflightMs, LayersMs = layersMs, GeometryMs = Stopwatch.GetElapsedTime(geometryStart).TotalMilliseconds,
            LayerSubmissions = layerSubmissions.ToArray(), GeometryGuards = geometryGuards };
    }

    public string[] ApplyLayers(IReadOnlyList<WindowLayerOrder> orders, IReadOnlyDictionary<nint, RectI>? targetRects = null) =>
        ApplyLayers(orders, targetRects, null);

    private string[] ApplyLayers(IReadOnlyList<WindowLayerOrder> orders, IReadOnlyDictionary<nint, RectI>? targetRects, nint? automaticForeground, List<LayerSubmission>? submissions = null)
    {
        var notes = new List<string>();
        foreach (var order in orders)
        {
            var current = Capture();
            if (InteractionChanged(automaticForeground) || !WindowLayerSafety.CanReorder(order.FrontToBack, current, targetRects))
            {
                submissions?.Add(new(order, "guarded"));
                notes.Add("层级未执行：窗口状态改变或被其他窗口隔开。");
                continue;
            }
            var originalOrder = current.Where(w => order.FrontToBack.Any(d => d.Handle == w.Handle)).OrderBy(w => w.ZOrder).ToArray();
            InvalidateCache();
            var succeeded = SetOrder(order.FrontToBack, automaticForeground, out int? error);
            var actual = Capture();
            if (!succeeded || !WindowLayerSafety.MatchesOrder(order, actual))
            {
                bool canRestore = !InteractionChanged(automaticForeground) && WindowLayerSafety.CanReorder(originalOrder, actual);
                bool restored = canRestore && SetOrder(originalOrder, automaticForeground, out _) &&
                    WindowLayerSafety.MatchesOrder(new(originalOrder), Capture());
                submissions?.Add(new(order, restored ? "restored" : canRestore ? "restore-failed" : "restore-blocked", error));
                notes.Add("层级调用未全部成功，已在安全条件允许时恢复原顺序。");
            }
            else
            {
                submissions?.Add(new(order, "submitted"));
                notes.Add("组内层级已核对，未设置永久置顶。");
            }
        }
        return notes.ToArray();
    }

    private static bool SetOrder(IReadOnlyList<WindowSnapshot> order, nint? automaticForeground, out int? error)
    {
        error = null;
        // Following members move behind their desired predecessor, preserving external neighbors.
        // No HWND_TOPMOST, foreground activation or cross-monitor promotion is used.
        for (var i = 1; i < order.Count; i++)
        {
            var window = order[i]; var predecessor = order[i - 1];
            if (InteractionChanged(automaticForeground) || !StillNormal(window) || !StillNormal(predecessor)) return false;
            AutomationGuard.Mark(window.Handle);
            if (!NativeMethods.SetWindowPos(window.Handle, predecessor.Handle, 0, 0, 0, 0,
                0x0001 | 0x0002 | NativeMethods.SwpNoActivate | NativeMethods.SwpNoOwnerZOrder))
            {
                error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                return false;
            }
        }
        return true;
    }

    private static bool StillNormal(WindowSnapshot window)
    {
        NativeMethods.GetWindowThreadProcessId(window.Handle, out var pid);
        return pid == window.ProcessId && NativeMethods.IsWindowVisible(window.Handle) && NativeMethods.IsWindowEnabled(window.Handle) &&
            !NativeMethods.IsIconic(window.Handle) && !NativeMethods.IsHungAppWindow(window.Handle) &&
            (NativeMethods.GetWindowLongPtr(window.Handle, NativeMethods.GwlExStyle).ToInt64() & 8) == 0;
    }
}
