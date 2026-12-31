using System.Diagnostics;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using NeatWin.Core;
using NeatWin.Windows;

namespace NeatWin.App;

/// <summary>
/// Tracks short-lived interaction context for Smart behavior B and requests follow-hand assistance
/// after a real user move/resize. Optional pointer approach sampling runs on the layout thread.
/// </summary>
internal sealed class AutoTidyManager : IDisposable
{
    private const int MoveSizeStartMessage = 0x8000 + 71;
    private const int MoveSizeEndMessage = 0x8000 + 72;
    private const int PointerInputMessage = 0x8000 + 73;
    private const int SettledPreviewRefreshMilliseconds = 300;
    private const int DragSampleMilliseconds = 25;
    private const int MaximumPointerSamples = 96;

    private readonly HwndSource _messages;
    private nint Handle => _messages.Handle;
    private readonly NativeMethods.WinEventProc _winEventProc;
    private readonly DispatcherTimer _dragTimer;
    private readonly DispatcherTimer _predictionTimer;
    private readonly DispatcherTimer _keyboardTimer;
    private readonly nint _eventHook;
    private MouseHookThread? _mouse;
    private bool PendingPointer => _mouse?.HasPending == true;
    private int _predictionGeneration;
    private bool _predictPointer;
    private PointI? _lastPredictionPoint;
    private long? _lastPointerMotionTick;
    private bool _tracePointer, _restorePointer;
    private bool _trackTaskInput, _previewEnabled, _awaitingPointerUp;
    private bool _disposed;
    private ActiveGesture? _activeGesture;
    private (nint Window, uint Process, RectI Outer, PointI Pointer, long Tick)? _frameAtPress;
    private bool _clipboardListening;
    private uint _lastClipboardSequence;
    private (nint Root, uint Pid, PointI Point, long Tick)? _clientDragStart;
    private uint _lastSampledInputTick;
    private NativeMethods.Point _lastKeyboardSampleCursor;
    private bool _hasKeyboardBaseline;
    private nint _lastKeyboardForeground;
    private long _lastPointerHardwareTick;

    internal AutoTidyManager()
    {
        _messages = new HwndSource(new HwndSourceParameters("NeatWin.InteractionWindow")
        {
            ParentWindow = NativeMethods.HwndMessage,
            WindowStyle = 0
        });
        _messages.AddHook(OnMessage);

        _dragTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(DragSampleMilliseconds) };
        _dragTimer.Tick += OnDragTick;
        // 消息循环可能合并采样。运动速度按实际单调时钟间隔计算。
        _predictionTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(16) };
        _predictionTimer.Tick += OnPredictionTick;
        _keyboardTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        _keyboardTimer.Tick += OnKeyboardTick;

        _winEventProc = OnWinEvent;
        _eventHook = NativeMethods.SetWinEventHook(
            NativeMethods.EventSystemMoveSizeStart,
            NativeMethods.EventSystemMoveSizeEnd,
            nint.Zero,
            _winEventProc,
            0,
            0,
            NativeMethods.WinEventOutOfContext | NativeMethods.WinEventSkipOwnProcess);
    }

    internal event Action<nint>? GestureStarted;
    internal event Action<ManualWindowGesture>? GestureProgress;
    internal event Action? GesturePointerReleased;
    // 原生事件与消息由同一整理线程接收。若重入覆盖了时间戳，保留空值，不能借用另一轮的延迟。
    private (nint Handle, uint Time, long Lag, long Stamp)? _postedRelease;
    internal readonly record struct ReleaseReceipt(long? EventToCallbackMs, double? CallbackToMessageMs, long MessageStamp);
    internal event Action<ManualWindowGesture, ReleaseReceipt>? GestureObserved;
    internal event Action<nint, uint, long, bool, bool>? TaskInput;
    internal event Action<nint, uint, uint, long>? ClipboardChanged;
    internal event Action<nint, uint, nint, uint, PointI, long>? CrossWindowGesture;
    internal event Action<nint, uint, long>? KeyboardObserved;
    internal event Action? KeyboardObservationReset;
    internal event Action<PointI, long>? PointerMoved;
    internal event Action<PointI, long>? PointerSampled;
    internal event Action<long>? PointerSettled;
    internal event Action<nint, uint, PointI, long>? PointerPressed;
    internal event Action? PointerApproachReset;

    internal void SetPointerPrediction(bool enabled, bool reset = false)
    {
        if (_disposed || !reset && _predictPointer == enabled) return;
        // 同一开关可以跨自动档位保持开启；队列中的旧按键和旧轨迹不能进入新档位。
        _predictionGeneration++;
        _predictPointer = enabled;
        _clientDragStart = null;
        _frameAtPress = null;
        _awaitingPointerUp = false;
        ResetPointerApproach();
        UpdatePointerTracking();
    }

    private void ResetPointerApproach()
    {
        _lastPredictionPoint = null;
        _lastPointerMotionTick = null;
        PointerApproachReset?.Invoke();
    }

    private void OnPredictionTick(object? sender, EventArgs e)
    {
        if (!RefreshPointerPrediction() || _lastPointerMotionTick is not long moved) return;
        long now = Environment.TickCount64;
        if (now - moved <= PointerAim.LifetimeMs) return;
        // 停稳只结束观测。由真实按下结束的片段已在消息回调中消费。
        _lastPointerMotionTick = null;
        PointerSettled?.Invoke(now);
    }

    internal bool RefreshPointerPrediction()
    {
        // 布局线程忙时 WM_TIMER 自然合并。普通移动不经过消息投递，也不逐事件命中测试。
        if (_disposed || !_predictPointer || !PointerHookAvailable || _activeGesture != null || PendingPointer)
            return false;
        if (NativeWindowActivity.PointerBusy || NativeMethods.GetAsyncKeyState(0x04) < 0 ||
            NativeMethods.GetAsyncKeyState(0x05) < 0 || NativeMethods.GetAsyncKeyState(0x06) < 0)
        {
            // 按下与其投递之间也可能经过提交检查；留住已发布的预测，交给真实左键事件核对。
            if (_lastPredictionPoint.HasValue && !PendingPointer && NativeMethods.GetAsyncKeyState(0x01) >= 0)
                ResetPointerApproach();
            return false;
        }
        if (!NativeMethods.GetCursorPos(out var cursor)) return false;
        var point = new PointI(cursor.X, cursor.Y);
        long now = Environment.TickCount64;
        PointerSampled?.Invoke(point, now);
        if (_lastPredictionPoint != point)
        {
            _lastPredictionPoint = point;
            _lastPointerMotionTick = now;
            PointerMoved?.Invoke(point, now);
        }
        return true;
    }

    internal event Action<PointerObservation>? PointerObserved;
    internal event Action<PointerObservation>? RestorePointer;
    internal void SetRestorePointer(bool enabled)
    {
        if (_disposed || _restorePointer == enabled) return;
        _restorePointer = enabled;
        UpdatePointerTracking();
    }

    internal void SetPointerObservation(bool enabled)
    {
        if (_disposed) return;
        _tracePointer = enabled;
        UpdatePointerTracking();
    }

    internal bool PointerHookAvailable => _mouse?.Available == true;
    internal Thread? PointerThread => _mouse?.Worker;
    internal bool TaskInputAvailable => _trackTaskInput && PointerHookAvailable;
    internal bool IsGestureInProgress => _activeGesture != null;
    internal bool IsAvailable => _eventHook != nint.Zero;
    internal bool PointerTrackingActive => _dragTimer.IsEnabled || PointerHookAvailable;

    internal void SetAttentionInput(bool enabled)
    {
        if (_disposed) return;
        _trackTaskInput = enabled;
        UpdatePointerTracking();
    }

    internal void SetGesturePreview(bool enabled)
    {
        if (_disposed) return;
        _previewEnabled = enabled && IsAvailable;
        if (!_previewEnabled) _frameAtPress = null;
        UpdatePointerTracking();
    }

    private void UpdatePointerTracking()
    {
        if (_trackTaskInput || _tracePointer || _restorePointer || _predictPointer)
        {
            var source = new MouseHookThread.Subscription(_trackTaskInput, _tracePointer, _predictPointer,
                _restorePointer, _previewEnabled, _predictionGeneration);
            if (_mouse is { Available: true }) _mouse.Current = source;
            else
            {
                _mouse?.Dispose();
                _mouse = new MouseHookThread(Handle, PointerInputMessage, source);
            }
        }
        else if (_mouse != null)
        {
            _mouse.Dispose();
            _mouse = null;
            _frameAtPress = null;
            _awaitingPointerUp = false;
        }
        bool wantsClipboardAndKeyboard = _trackTaskInput || _tracePointer;
        if (wantsClipboardAndKeyboard && !_clipboardListening && Handle != nint.Zero)
        {
            _lastClipboardSequence = NativeMethods.GetClipboardSequenceNumber();
            _clipboardListening = NativeMethods.AddClipboardFormatListener(Handle);
        }
        else if (!wantsClipboardAndKeyboard && _clipboardListening)
        {
            if (Handle != nint.Zero) _ = NativeMethods.RemoveClipboardFormatListener(Handle);
            _clipboardListening = false;
        }
        if (wantsClipboardAndKeyboard)
        {
            if (!_keyboardTimer.IsEnabled)
            {
                _hasKeyboardBaseline = false;
                _keyboardTimer.Start();
            }
        }
        else
        {
            if (_keyboardTimer.IsEnabled) KeyboardObservationReset?.Invoke();
            _keyboardTimer.Stop();
            _hasKeyboardBaseline = false;
            _clientDragStart = null;
        }
        if (_activeGesture != null && _previewEnabled) _dragTimer.Start();
        else _dragTimer.Stop();
        _predictionTimer.IsEnabled = _predictPointer && PointerHookAvailable;
    }

    internal ManualWindowGesture? LastGesture { get; private set; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dragTimer.Stop();
        _predictionTimer.Stop();
        _dragTimer.Tick -= OnDragTick;
        _predictionTimer.Tick -= OnPredictionTick;
        _keyboardTimer.Stop();
        _keyboardTimer.Tick -= OnKeyboardTick;
        if (_clipboardListening && Handle != nint.Zero)
        {
            _ = NativeMethods.RemoveClipboardFormatListener(Handle);
            _clipboardListening = false;
        }
        _mouse?.Dispose();
        _mouse = null;

        if (_eventHook != nint.Zero)
        {
            _ = NativeMethods.UnhookWinEvent(_eventHook);
        }
        _messages.Dispose();
    }


    private void OnWinEvent(
        nint hook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint eventThread,
        uint eventTime)
    {
        long callback = Stopwatch.GetTimestamp();
        long tick = Environment.TickCount64;
        if (_disposed || hwnd == nint.Zero || AutomationGuard.IsUtility(hwnd))
        {
            return;
        }

        var message = eventType == NativeMethods.EventSystemMoveSizeStart
            ? MoveSizeStartMessage
            : eventType == NativeMethods.EventSystemMoveSizeEnd
                ? MoveSizeEndMessage
                : 0;
        if (message != 0)
        {
            if (message == MoveSizeEndMessage)
                _postedRelease = (hwnd, eventTime, unchecked((uint)tick - eventTime), callback);
            if (!NativeMethods.PostMessage(Handle, (uint)message, hwnd, unchecked((nint)(int)eventTime)) &&
                message == MoveSizeEndMessage) _postedRelease = null;
        }
    }

    private nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case MoveSizeStartMessage:
                handled = true;
                BeginGesture(wParam, unchecked((uint)(int)lParam));
                return 0;
            case MoveSizeEndMessage:
                handled = true;
                EndGesture(wParam, unchecked((uint)(int)lParam));
                return 0;
            case NativeMethods.WmClipboardUpdate:
                handled = true;
                OnClipboardUpdated();
                return 0;
            case PointerInputMessage:
                handled = true;
                if (_disposed || _mouse == null || !_mouse.Take((int)wParam, out var queued)) return 0;
                var input = queued.Input;
                var source = queued.Source;
                if (source.Generation != _predictionGeneration) return 0;
                if (input.Kind == "left-up" && (_activeGesture != null || _awaitingPointerUp))
                {
                    _awaitingPointerUp = false;
                    GesturePointerReleased?.Invoke();
                }
                if (input.Kind == "left-down")
                {
                    _frameAtPress = (_previewEnabled || _restorePointer) && queued.PressOuter is { } outer
                        ? (input.Target, input.TargetPid, outer, input.Point, input.Tick) : null;
                }
                bool predict = source.Predict && _predictPointer;
                if (queued.Injected || input.Kind == "x-down")
                {
                    if (predict) ResetPointerApproach();
                    if (input.Kind == "x-down" || source.Attention || source.Trace) return 0;
                }
                _lastPointerHardwareTick = Math.Max(_lastPointerHardwareTick, input.Tick);
                if (predict && !queued.Injected)
                {
                    // 先核对按下时捕获的根窗与原始事件时刻，再向其他订阅者报告普通输入。
                    if (input.Kind == "left-down")
                    {
                        PointerPressed?.Invoke(input.Target, input.TargetPid, input.Point, input.Tick);
                        ResetPointerApproach();
                    }
                    else if (input.Kind != "left-up") ResetPointerApproach();
                }
                if (source.Restore && _restorePointer && !queued.Injected && input.Kind is "left-down" or "left-up")
                    RestorePointer?.Invoke(input);
                // 观察期间切换开关时，已排队的输入不能进入新开的记录或学习链。
                bool attention = source.Attention && _trackTaskInput;
                if (!attention && !(source.Trace && _tracePointer)) return 0;
                PointerObserved?.Invoke(input);
                if (input.Kind == "left-down")
                {
                    _clientDragStart = _activeGesture == null && input.Target != 0 && input.TargetPid != 0 &&
                        input.TargetPid != Environment.ProcessId && !AutomationGuard.IsUtility(input.Target) &&
                        WindowManager.ContainsClientPoint(input.Target, input.Point)
                        ? (input.Target, input.TargetPid, input.Point, input.Tick) : null;
                }
                else if (input.Kind == "left-up")
                {
                    var dragStart = _clientDragStart;
                    _clientDragStart = null;
                    if (dragStart is { } start && _activeGesture == null && input.Target != 0 && input.Target != start.Root &&
                        input.TargetPid != 0 && input.TargetPid != Environment.ProcessId && !AutomationGuard.IsUtility(input.Target))
                    {
                        long elapsed = input.Tick - start.Tick;
                        long dx = (long)input.Point.X - start.Point.X;
                        long dy = (long)input.Point.Y - start.Point.Y;
                        if (elapsed is >= 120 and <= 15_000 && dx * dx + dy * dy >= 24L * 24L)
                        {
                            NativeMethods.GetWindowThreadProcessId(start.Root, out uint liveSourcePid);
                            NativeMethods.GetWindowThreadProcessId(input.Target, out uint liveTargetPid);
                            if (liveSourcePid == start.Pid && liveTargetPid == input.TargetPid &&
                                WindowManager.ContainsClientPoint(input.Target, input.Point))
                                CrossWindowGesture?.Invoke(start.Root, start.Pid, input.Target, input.TargetPid, input.Point, input.Tick);
                        }
                    }
                }
                if (input.Target == 0 || AutomationGuard.IsUtility(input.Target)) return 0;
                // 松开是诊断证据，不能重复增加注意力。诊断单独开启时也不能给布局授权。
                if (attention && input.Kind is not ("left-up" or "right-up" or "middle-up") && input.TargetPid != 0)
                {
                    NativeMethods.GetWindowThreadProcessId(input.Target, out uint currentPid);
                    if (currentPid == input.TargetPid)
                        TaskInput?.Invoke(input.Target, input.TargetPid, input.Tick, input.Kind is "left-down" or "middle-down",
                            input.Kind == "left-down" && _clientDragStart != null);
                }
                return 0;
        }

        return 0;
    }

    private void BeginGesture(nint hwnd, uint eventTime)
    {
        if (_disposed || AutomationGuard.IsUtility(hwnd) || !WindowManager.TryGetVisualRect(hwnd, out var rect))
        {
            return;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return;
        _clientDragStart = null;
        long now = Environment.TickCount64;
        long started = now - unchecked((uint)now - eventTime);
        _ = NativeMethods.GetCursorPos(out var cursor);
        PointI first = new(cursor.X, cursor.Y);
        if (_frameAtPress is { } press && press.Window == hwnd && press.Process == pid &&
            started - press.Tick is >= 0 and <= 2000)
        {
            // 移动事件到达时位置可能已变。用同窗当前的边框间距还原按下时的可见框。
            if (WindowManager.TryGetRect(hwnd, out var outer) && !outer.IsEmpty)
            {
                var start = RectI.FromEdges(press.Outer.Left + (rect.Left - outer.Left),
                    press.Outer.Top + (rect.Top - outer.Top), press.Outer.Right + (rect.Right - outer.Right),
                    press.Outer.Bottom + (rect.Bottom - outer.Bottom));
                if (!start.IsEmpty) rect = start;
            }
            first = press.Pointer;
        }
        _frameAtPress = null;
        var samples = new List<PointerMotionSample>(MaximumPointerSamples) { new(first, 0) };
        _awaitingPointerUp = false;
        var active = new ActiveGesture(hwnd, pid, rect, GetWorkArea(hwnd), started, samples);
        _activeGesture = active;
        if (_predictPointer) ResetPointerApproach();
        GestureStarted?.Invoke(hwnd);
        if (_previewEnabled) _dragTimer.Start();
        if (_previewEnabled) PublishPreview(active, rect, now);
    }

    private void EndGesture(nint hwnd, uint eventTime)
    {
        long message = Stopwatch.GetTimestamp();
        var receipt = new ReleaseReceipt(null, null, message);
        if (_postedRelease is { } posted && posted.Handle == hwnd && posted.Time == eventTime)
        {
            receipt = new(posted.Lag, Stopwatch.GetElapsedTime(posted.Stamp, message).TotalMilliseconds, message);
            _postedRelease = null;
        }
        var active = _activeGesture;
        if (_disposed || active == null || active.WindowHandle != hwnd) return;
        _activeGesture = null;
        _dragTimer.Stop();
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != active.ProcessId || !WindowManager.TryGetVisualRect(hwnd, out var endRect)) return;
        AddPointerSample(active);
        var observedAt = Environment.TickCount64;
        long releasedAt = observedAt - unchecked((uint)observedAt - eventTime);
        var gesture = BuildGesture(active, endRect, releasedAt, releasedAt);
        LastGesture = gesture;
        _awaitingPointerUp = NativeMethods.GetAsyncKeyState(0x01) < 0;
        if (_trackTaskInput && active.StartRect != endRect) TaskInput?.Invoke(hwnd, pid, observedAt, false, false);
        GestureObserved?.Invoke(gesture, receipt);
    }

    private static ManualWindowGesture BuildGesture(ActiveGesture active, RectI rect, long now, long? releasedAt = null) =>
        new(active.WindowHandle, active.StartRect, rect, active.WorkArea, ClassifyGesture(active.StartRect, rect),
            active.Samples.ToArray(), Math.Max(1, now - active.StartTick), EstimateEndSpeed(active.Samples), releasedAt)
        { ProcessId = active.ProcessId };

    private void OnDragTick(object? sender, EventArgs e)
    {
        if (_activeGesture is not { } active) return;
        AddPointerSample(active);
        long now = Environment.TickCount64;
        if (!_previewEnabled ||
            !WindowManager.TryGetVisualRect(active.WindowHandle, out var rect)) return;
        NativeMethods.GetWindowThreadProcessId(active.WindowHandle, out var pid);
        if (active.ProcessId != pid || NativeMethods.GetForegroundWindow() != active.WindowHandle) return;
        PublishPreview(active, rect, now);
    }

    private void PublishPreview(ActiveGesture active, RectI rect, long now)
    {
        // 只在原来的拖动采样点比较，不多开轮询。哪怕一像素也会改变遮挡，
        // 不能用近似位置刷新旧预览。定住时只续期，最终速度由松手事件提供。
        if (active.PreviewRect == rect && now - active.PreviewOfferedAt < SettledPreviewRefreshMilliseconds) return;
        active.PreviewOfferedAt = now;
        active.PreviewRect = rect;
        GestureProgress?.Invoke(BuildGesture(active, rect, now));
    }

    private void AddPointerSample(ActiveGesture active)
    {
        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            return;
        }

        var elapsed = Math.Max(0, Environment.TickCount64 - active.StartTick);
        var sample = new PointerMotionSample(new PointI(cursor.X, cursor.Y), elapsed);
        if (active.Samples.Count >= MaximumPointerSamples)
        {
            active.Samples.RemoveAt(0);
        }
        active.Samples.Add(sample);
    }

    private void OnClipboardUpdated()
    {
        if (_disposed) return;
        // 零隐私剪贴板监测：仅读取系统剪贴板全局单调序号与前台窗口句柄，绝不调用 OpenClipboard 或读取任何内容。
        uint seq = NativeMethods.GetClipboardSequenceNumber();
        if (seq == 0 || seq == _lastClipboardSequence) return;
        _lastClipboardSequence = seq;
        var lastInfo = new NativeMethods.LastInput { Size = (uint)Marshal.SizeOf<NativeMethods.LastInput>() };
        long now = Environment.TickCount64;
        if (!NativeMethods.GetLastInputInfo(ref lastInfo) || unchecked((uint)now - lastInfo.Time) > 1_500) return;
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg == 0 || AutomationGuard.IsUtility(fg) || NativeWindowActivity.IsShellForeground(fg)) return;
        var root = NativeMethods.GetAncestor(fg, NativeMethods.GaRoot);
        if (root != 0) fg = root;
        var owner = NativeMethods.GetClipboardOwner();
        if (owner == 0 || (owner != fg && NativeMethods.GetAncestor(owner, NativeMethods.GaRoot) != fg)) return;
        NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId) return;
        ClipboardChanged?.Invoke(fg, pid, seq, now);
    }

    private void OnKeyboardTick(object? sender, EventArgs e)
    {
        if (_disposed || _activeGesture != null || !NativeMethods.GetCursorPos(out var cursor)) return;
        var lastInfo = new NativeMethods.LastInput { Size = (uint)Marshal.SizeOf<NativeMethods.LastInput>() };
        if (!NativeMethods.GetLastInputInfo(ref lastInfo)) return;
        long now = Environment.TickCount64;
        nint fg = NativeMethods.GetForegroundWindow();
        if (!_hasKeyboardBaseline || fg != _lastKeyboardForeground)
        {
            KeyboardObservationReset?.Invoke();
            _hasKeyboardBaseline = true;
            _lastKeyboardForeground = fg;
            _lastSampledInputTick = lastInfo.Time;
            _lastKeyboardSampleCursor = cursor;
            return;
        }
        bool cursorMoved = cursor.X != _lastKeyboardSampleCursor.X || cursor.Y != _lastKeyboardSampleCursor.Y;
        _lastKeyboardSampleCursor = cursor;
        if (lastInfo.Time == _lastSampledInputTick) return;
        int advance = unchecked((int)(lastInfo.Time - _lastSampledInputTick));
        _lastSampledInputTick = lastInfo.Time;
        uint age = unchecked((uint)now - lastInfo.Time);
        long inputTick = now - age;
        // 输入时钟未标注设备类型。只把稳定前台期间未被指针解释的短时输入留给保护逻辑。
        if (cursorMoved || advance <= 0 || age > _keyboardTimer.Interval.TotalMilliseconds * 2 ||
            PendingPointer || NativeWindowActivity.PointerBusy ||
            Math.Abs(inputTick - _lastPointerHardwareTick) <= 48) return;
        if (fg == 0 || AutomationGuard.IsUtility(fg) || NativeWindowActivity.IsShellForeground(fg)) return;
        var root = NativeMethods.GetAncestor(fg, NativeMethods.GaRoot);
        if (root != 0) fg = root;
        NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId) return;
        KeyboardObserved?.Invoke(fg, pid, inputTick);
    }

    private static ManualGestureKind ClassifyGesture(RectI start, RectI end)
    {
        var moved = Math.Abs(start.Left - end.Left) >= 3 || Math.Abs(start.Top - end.Top) >= 3;
        var resized = Math.Abs(start.Width - end.Width) >= 3 || Math.Abs(start.Height - end.Height) >= 3;
        return moved && resized
            ? ManualGestureKind.MoveAndResize
            : resized ? ManualGestureKind.Resize : ManualGestureKind.Move;
    }

    private static double EstimateEndSpeed(IReadOnlyList<PointerMotionSample> samples)
    {
        if (samples.Count < 2)
        {
            return 0;
        }

        var end = samples[^1];
        var startIndex = samples.Count - 2;
        while (startIndex > 0 && end.ElapsedMilliseconds - samples[startIndex].ElapsedMilliseconds < 90)
        {
            startIndex--;
        }
        var start = samples[startIndex];
        var dt = Math.Max(1, end.ElapsedMilliseconds - start.ElapsedMilliseconds) / 1000.0;
        var dx = end.Point.X - start.Point.X;
        var dy = end.Point.Y - start.Point.Y;
        return Math.Sqrt((dx * dx) + (dy * dy)) / dt;
    }

    internal static RectI GetWorkArea(nint hwnd)
    {
        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
        var info = new NativeMethods.MonitorInfo();
        if (monitor != nint.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return RectI.FromEdges(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
        }
        return default;
    }

    private sealed class ActiveGesture(
        nint windowHandle, uint processId,
        RectI startRect,
        RectI workArea,
        long startTick,
        List<PointerMotionSample> samples)
    {
        internal nint WindowHandle { get; } = windowHandle;
        internal uint ProcessId { get; } = processId;
        internal long PreviewOfferedAt { get; set; }
        internal RectI? PreviewRect { get; set; }
        internal RectI StartRect { get; } = startRect;
        internal RectI WorkArea { get; } = workArea;
        internal long StartTick { get; } = startTick;
        internal List<PointerMotionSample> Samples { get; } = samples;
    }

}
