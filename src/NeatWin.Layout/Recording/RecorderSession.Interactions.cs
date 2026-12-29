using NeatWin.Core;
using NeatWin.Windows;

namespace NeatWin.Recording;

internal sealed partial class RecorderSession
{
    internal DesktopInteractionHistory InputHistory { get; } = new();
    internal Action<DesktopInteraction>? InteractionObserver { get; init; }
    private readonly List<DesktopInteraction> _interactionBatch = [];
    private long _sequence, _lastInteractionFlush;
    private readonly List<DesktopInteraction> _pointerBatch = [];
    private int _droppedPointerStrokes;
    private IReadOnlyList<WindowSnapshot>? _pointerWindows;
    private long _pointerWindowsTick;
    private readonly Queue<long> _pointerGeometryChanges = new(64);
    private long _pointerGeometryDiscardedThrough = long.MinValue;
    internal bool TracksPointerStrokes => TraceInput;

    internal (IReadOnlyList<WindowSnapshot> Desktop, long? Tick) ObservePointerDesktop()
    {
        if (!TraceInput) return ([], null);
        if (_pointerWindows == null)
        {
            _pointerWindows = _manager.Capture();
            _pointerWindowsTick = Environment.TickCount64;
        }
        return (_pointerWindows, _pointerWindowsTick);
    }
    private readonly Dictionary<(nint Handle, uint Pid), (long Tick, RectI Rect)> _geometryEvents = [];

    internal void ReportInteractionCoverage(bool pointer)
    {
        if (!TraceInput) return;
        PublishInteraction(new(_session, ++_sequence, Environment.TickCount64, "coverage", 0, 0, null,
            Detail: $"pointer={pointer};window={_contextHook != 0};foreground={_foregroundHook != 0};menu={_menuHook != 0}"));
    }
    private int _droppedInteractions;
    private bool SnapshotInput => InteractionObserver != null && SnapshotWantsSurfaces?.Invoke() == true;
    private bool TraceInput => _ownsSingleton && !_disposed && (CanWriteDiagnostics || SnapshotInput);
    private static string? H(nint h) => h == 0 ? null : $"0x{h:X}";

    internal void RecordHandoffSignal(string kind, nint target, uint pid, long tick, string detail, PointI? point = null)
    {
        if (!TraceInput) return;
        PublishInteraction(new(_session, ++_sequence, tick, kind, EventWindowId(target, pid), pid, H(target),
            Point: point, Detail: detail, Identity: _activity.RawIdentity(target, pid, false)));
    }

    internal void KeyboardObserved(nint target, uint pid, long tick)
    {
        var sequence = ++_sequence;
        InputHistory.KeyboardInput(target, pid, tick);
        if (TraceInput)
            PublishInteraction(new(_session, sequence, tick, "non-pointer-activity", EventWindowId(target, pid), pid, H(target)));
    }

    internal void PointerObserved(PointerObservation pointer)
    {
        var sequence = ++_sequence;
        bool tracksWindow = pointer.Target != 0 && pointer.TargetPid != 0 && !AutomationGuard.IsUtility(pointer.Target);
        bool click = pointer.Kind is "left-down" or "right-down";
        bool wheel = pointer.Kind is "wheel" or "horizontal-wheel";
        bool trace = TraceInput;
        RectI? frame = tracksWindow && (click || wheel || trace) &&
            NativeMethods.GetWindowThreadProcessId(pointer.Target, out var pid) != 0 && pid == pointer.TargetPid &&
            WindowManager.TryGetVisualRect(pointer.Target, out var visual) ? visual : null;
        bool? clientClick = click && frame.HasValue ? WindowManager.ContainsClientPoint(pointer.Target, pointer.Point) : null;
        if (tracksWindow)
        {
            // 客户区边界由系统提供。标题栏样式、软件名和窗口内容不参与点击归类。
            InputHistory.Pointer(pointer.Kind, pointer.Target, pointer.TargetPid, pointer.Tick, sequence, pointer.Point,
                frame, clientClick == true);
        }
        if (!trace) return;
        PublishInteraction(new DesktopInteraction(_session, sequence, pointer.Tick, pointer.Kind, EventWindowId(pointer.Target, pointer.TargetPid),
            pointer.TargetPid, H(pointer.Target), Frame: frame, Foreground: H(pointer.Foreground), Point: pointer.Point,
            WheelDelta: pointer.Delta, Hit: H(pointer.Hit), Identity: _activity.RawIdentity(pointer.Target, pointer.TargetPid, false))
            { ClientClick = clientClick });
    }

    internal void RecordPointerPrediction(PointerAim? aim, nint actual, uint pid, PointI point, long tick, long? issuedTick,
        MouseStroke stroke, IReadOnlyList<WindowSnapshot> desktop, long? observedTick, WindowSnapshot? source,
        MouseMotionFeatures? features)
    {
        if (!TraceInput) return;
        var geometry = PointerGeometry(desktop, observedTick, actual, pid, point, tick);
        // 钩子只交付物理按点和命中。外框在派发时读取，单独保留实际读取时间。
        RectI? outer = actual != 0 && pid != 0 && NativeMethods.GetWindowThreadProcessId(actual, out uint livePid) != 0 &&
            livePid == pid && WindowManager.TryGetRect(actual, out var frame) && PointerAim.Contains(frame, point)
            ? frame : null;
        int id = EventWindowId(actual, pid);
        var prediction = new DesktopInteraction(_session, ++_sequence, tick, "pointer-prediction",
            id, pid, H(actual), Frame: outer, Point: point,
            Identity: _activity.RawIdentity(actual, pid, false))
        {
            PointerPrediction = RecordedPointerPrediction.AtPress(aim, actual, pid, tick, issuedTick),
        };
        PublishInteraction(prediction);
        if (stroke.Before(tick) is { } path && tick - path.Samples[^1].Tick <= MouseStroke.QuietMs)
            PublishPointerStroke(new(_session, ++_sequence, tick, "pointer-click", id, pid, H(actual), Frame: outer, Point: point)
            {
                PointerMotion = new(path.Samples, geometry, path.Travel, path.Compacted, source?.Handle.ToInt64(),
                    source?.ProcessId, source?.Dpi, features, prediction.Sequence)
            });
    }

    internal void RecordPointerSettled(MouseStroke stroke, long tick, IReadOnlyList<WindowSnapshot> desktop, long? observedTick,
        WindowSnapshot? source, MouseMotionFeatures? features)
    {
        if (!TraceInput || stroke.Before(tick) is not { } path) return;
        var last = path.Samples[^1];
        // 停稳时指针仍在这点。即使可见区域证据缺失，实机命中仍独立保留。
        var hit = NativeMethods.WindowFromPoint(new NativeMethods.Point { X = last.Point.X, Y = last.Point.Y });
        var handle = hit == 0 ? 0 : NativeMethods.GetAncestor(hit, NativeMethods.GaRoot);
        uint pid = 0;
        if (handle != 0) NativeMethods.GetWindowThreadProcessId(handle, out pid);
        var geometry = PointerGeometry(desktop, observedTick, handle, pid, last.Point, tick);
        RectI? frame = handle != 0 && WindowManager.TryGetRect(handle, out var bounds) ? bounds : null;
        PublishPointerStroke(new(_session, ++_sequence, tick, "pointer-settled", EventWindowId(handle, pid),
            pid, H(handle), Frame: frame, Point: last.Point, Identity: _activity.RawIdentity(handle, pid, false))
        {
            PointerMotion = new(path.Samples, geometry, path.Travel, path.Compacted, source?.Handle.ToInt64(),
                source?.ProcessId, source?.Dpi, features)
        });
    }

    private RecordedPointerGeometry? PointerGeometry(IReadOnlyList<WindowSnapshot> desktop, long? observed,
        nint handle, uint pid, PointI point, long tick)
    {
        // 允许点击本身造成的前台变更。同一笔点击前的已知几何变更会使旧遮挡无效。
        if (observed is not long previous || _pointerGeometryDiscardedThrough > previous ||
            _pointerGeometryChanges.Any(change => change > previous && change < tick)) return null;
        return RecordedPointerGeometry.AtPoint(desktop, observed, handle, pid, point, tick);
    }

    private void PublishPointerStroke(DesktopInteraction item)
    {
        item = item with { DeliveredTick = Environment.TickCount64, DeliveredAt = DateTimeOffset.UtcNow };
        if (SnapshotInput) InteractionObserver?.Invoke(item);
        if (!CanWriteDiagnostics) return;
        if (_pointerBatch.Count < 256) _pointerBatch.Add(item);
        else _droppedPointerStrokes++;
    }

    internal void RecordPointerDeferral(PointerAim aim)
    {
        if (!TraceInput) return;
        PublishInteraction(new(_session, ++_sequence, Environment.TickCount64, "pointer-layout-deferred",
            EventWindowId(aim.Window, aim.ProcessId), aim.ProcessId, H(aim.Window), Point: aim.Point));
    }

    internal bool TracksLayerReturns => TraceInput;
    internal void RecordLayerReturn(WindowSnapshot window, LayerReturnEvidence evidence)
    {
        if (TraceInput)
            PublishInteraction(new DesktopInteraction(_session, ++_sequence, Environment.TickCount64, "layer-return",
                _identity.Id(window), window.ProcessId, H(window.Handle)) { LayerReturn = evidence });
    }

    internal long? WorkspaceChanged(WindowSnapshot window, string detail)
    {
        if (!TraceInput) return null;
        var seq = ++_sequence;
        PublishInteraction(new(_session, seq, Environment.TickCount64, "workspace-difference",
            detail == "removed" ? 0 : _identity.Id(window), window.ProcessId, H(window.Handle),
            Frame: window.VisualRect, Owner: H(window.Owner), Detail: detail,
            Identity: detail == "removed" ? null : _activity.RawIdentity(window.Handle, window.ProcessId, false)));
        return seq;
    }

    private int EventWindowId(nint handle, uint pid) => handle == 0 || pid == 0 ? 0 : _identity.Id(handle, pid);

    private void ObserveNativeInteraction(uint type, nint hwnd, int obj, int child, uint time)
    {
        if (hwnd == 0 || _disposed || !_ownsSingleton) return;
        bool caret = obj == -8 && type == 0x800B;
        bool menu = type is >= 4 and <= 7;
        if (!caret && !menu && (obj != 0 || child != 0)) return;
        if (TraceInput && !caret && !menu && (type == 3 ||
            type is >= 0x8000 and <= 0x8004 or 0x800A or 0x800B &&
            (NativeMethods.GetAncestor(hwnd, NativeMethods.GaRoot) == hwnd ||
                type == 0x8001 && _pointerWindows?.Any(w => w.Handle == hwnd) == true)))
        {
            _pointerWindows = null;
            if (_pointerGeometryChanges.Count == 64)
                _pointerGeometryDiscardedThrough = Math.Max(_pointerGeometryDiscardedThrough, _pointerGeometryChanges.Dequeue());
            _pointerGeometryChanges.Enqueue(EventTick(time));
        }
        string? kind = type switch
        {
            3 => "foreground", 4 => "menu-start", 5 => "menu-end", 6 => "popup-start", 7 => "popup-end",
            0x8000 => "create", 0x8001 => "destroy", 0x8002 => "show", 0x8003 => "hide", 0x800C => "name-change",
            0x800B => caret ? "caret-location" : "window-location", _ => null
        };
        if (kind == null || !TraceInput && !(caret && LiveSensing)) return;
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GaRoot);
        if (!caret && !menu && root != 0 && root != hwnd) return;
        if (caret && (root == 0 || root != NativeMethods.GetForegroundWindow())) return;
        var target = caret ? root : hwnd;
        NativeMethods.GetWindowThreadProcessId(target, out var pid);
        if (pid == Environment.ProcessId) return;
        var tick = EventTick(time);
        RectI? bounds = null;
        if (kind == "window-location")
        {
            if (pid == 0 || !WindowManager.TryGetRect(hwnd, out var frame)) return;
            var key = (hwnd, pid);
            if (_geometryEvents.TryGetValue(key, out var prior) && (tick - prior.Tick < 100 || prior.Rect == frame)) return;
            if (_geometryEvents.Count >= 1024) _geometryEvents.Clear();
            _geometryEvents[key] = (tick, frame); bounds = frame;
        }
        else if (kind == "destroy")
            foreach (var key in _geometryEvents.Keys.Where(k => k.Handle == hwnd).ToArray()) _geometryEvents.Remove(key);

        var seq = ++_sequence;
        var (caretRect, caretScreen) = caret ? NativeWindowActivity.CaretGeometry(root) : default;
        RectI? caretFrame = caretScreen.HasValue && WindowManager.TryGetVisualRect(target, out var visual) ? visual : null;
        if (caretRect is { } rect && pid != 0) InputHistory.CaretMoved(target, pid, tick, seq, rect, caretFrame, caretScreen);
        if (!TraceInput) return;
        // 销毁通知可能晚于 HWND 失效。保留原句柄和时钟；未知身份不回填成新窗口的身份。
        bool present = pid != 0 && type != 0x8001;
        var identity = present ? _activity.RawIdentity(target, pid, !caret && bounds == null) : null;
        PublishInteraction(new(_session, seq, tick, kind, present ? EventWindowId(target, pid) : 0, present ? pid : 0,
            H(target), identity?.ClassName,
            bounds ?? caretFrame ?? (present && !caret && WindowManager.TryGetRect(target, out var outer) ? outer : null),
            present && !caret ? H(NativeMethods.GetWindow(target, NativeMethods.GwOwner)) : null, H(NativeMethods.GetForegroundWindow()),
            Point: caretScreen, Identity: identity, CaretClientRect: caretRect));
    }

    private void PublishInteraction(DesktopInteraction item)
    {
        item = item with { DeliveredTick = Environment.TickCount64, DeliveredAt = DateTimeOffset.UtcNow };
        if (SnapshotInput) InteractionObserver?.Invoke(item);
        if (!CanWriteDiagnostics) return;
        // 消息回调只写有界内存。磁盘延迟和日志轮换不应阻塞鼠标派发。
        if (_interactionBatch.Count < 4096) _interactionBatch.Add(item);
        else _droppedInteractions++;
    }

    // 记录有顺序，不能像几何预览那样只留最后一个。一个后台写入者只持有冻结的上一批，
    // 当前批次仍在原来的容量上限内接收输入。失败时从未完成的那项重试，不重复已成功的前缀。
    private readonly Queue<Action> _inputWrites = new();
    private Task? _inputWriter;

    private void WriteInputs()
    {
        while (_inputWrites.TryPeek(out var write))
        {
            write();
            _inputWrites.Dequeue();
        }
    }

    private void FinishInputWrites()
    {
        if (_inputWriter == null) return;
        try { _inputWriter.GetAwaiter().GetResult(); }
        catch (Exception ex) { _error = ex.Message; }
        finally { _inputWriter = null; }
    }

    private void FlushInputs(bool wait)
    {
        // 只有明确的暂停、导出、退出才等待。常规时钟不和磁盘争用消息线程。
        if (!wait && _inputWriter is { IsCompleted: false }) return;
        FinishInputWrites();
        if (_inputWrites.Count > 0)
        {
            if (!wait) { _inputWriter = Task.Run(WriteInputs); return; }
            try { WriteInputs(); }
            catch (Exception ex) { _error = ex.Message; return; }
        }
        if (wait || _interactionBatch.Count >= 128 || Environment.TickCount64 - _lastInteractionFlush >= 1000)
        {
            _lastInteractionFlush = Environment.TickCount64;
            if (_interactionBatch.Count > 0)
            {
                var interactions = _interactionBatch.ToList();
                int dropped = _droppedInteractions;
                _inputWrites.Enqueue(() => _store.AppendInteractions(_session, interactions, dropped));
                _interactionBatch.Clear();
                _droppedInteractions = 0;
            }
            if (_pointerBatch.Count > 0)
            {
                var strokes = _pointerBatch.ToList();
                int dropped = _droppedPointerStrokes;
                _inputWrites.Enqueue(() => _store.AppendPointerStrokes(_session, strokes, dropped));
                _pointerBatch.Clear();
                _droppedPointerStrokes = 0;
            }
        }
        if (_gestureEvents.Count > 0)
        {
            var gestures = new GestureBatch(1, _session, DateTimeOffset.UtcNow, _gestureEvents.ToArray(), _droppedGestureEvents);
            _inputWrites.Enqueue(() => _store.AppendGestures(gestures));
            _gestureEvents.Clear();
            _droppedGestureEvents = 0;
        }
        if (_inputWrites.Count == 0) return;
        _inputWriter = Task.Run(WriteInputs);
        if (wait) FinishInputWrites();
    }
}
