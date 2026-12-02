using System.Runtime.InteropServices;
using NeatWin.Core;
using NeatWin.Windows;

namespace NeatWin.App;

/// <summary>
/// Tracks short-lived interaction context for Smart behavior B and requests follow-hand assistance
/// after a real user move/resize. Optional pointer approach sampling runs on the layout thread.
/// </summary>
internal sealed class AutoTidyManager : NativeWindow, IDisposable
{
    private const int MoveSizeStartMessage = 0x8000 + 71;
    private const int MoveSizeEndMessage = 0x8000 + 72;
    private const int PointerReleasedMessage = 0x8000 + 74;
    private const int PointerInputMessage = 0x8000 + 73;
    private const int PointerApproachResetMessage = 0x8000 + 75;
    private const int WmXButtonDown = 0x020B;
    private const int GesturePreviewMilliseconds = 48;
    private const int SettledPreviewRefreshMilliseconds = 300;
    private const int DragSampleMilliseconds = 25;
    private const int MaximumPointerSamples = 96;

    private readonly NativeMethods.WinEventProc _winEventProc;
    private readonly NativeMethods.LowLevelMouseProc _mouseProc;
    private readonly System.Windows.Forms.Timer _releaseTimer;
    private readonly System.Windows.Forms.Timer _dragTimer;
    private readonly System.Windows.Forms.Timer _predictionTimer;
    private readonly System.Windows.Forms.Timer _keyboardTimer;
    private readonly nint _eventHook;
    private nint _mouseHook;
    private long _suppressUntilTick;
    private bool _enabled;
    private readonly Dictionary<int, (PointerObservation Input, int Generation)> _pointerMessages = [];
    private int _pointerSequence;
    private int _predictionGeneration;
    private bool _predictPointer;
    private PointI? _lastPredictionPoint;
    private long? _lastPointerMotionTick;
    private bool _tracePointer, _restorePointer;
    private bool _trackTaskInput, _previewEnabled, _awaitingPointerUp;
    private bool _disposed;
    private ActiveGesture? _activeGesture;
    private ManualWindowGesture? _pendingGesture;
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
        CreateHandle(new CreateParams
        {
            Caption = "NeatWin.InteractionWindow",
            Parent = NativeMethods.HwndMessage,
        });

        _releaseTimer = new System.Windows.Forms.Timer { Interval = AutomaticLayoutScheduler.ReleaseRetryMilliseconds };
        _releaseTimer.Tick += OnReleaseTick;
        _dragTimer = new System.Windows.Forms.Timer { Interval = DragSampleMilliseconds };
        _dragTimer.Tick += OnDragTick;
        // 消息循环可能合并采样。运动速度按实际单调时钟间隔计算。
        _predictionTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _predictionTimer.Tick += OnPredictionTick;
        _keyboardTimer = new System.Windows.Forms.Timer { Interval = 120 };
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

        _mouseProc = OnLowLevelMouse;
        // Follow-hand is initially disabled. Geometry WinEvents remain available for explicit
        // tidy, but pointer polling and the global mouse hook are installed only when needed.
    }

    internal event Action<nint>? GestureStarted;
    internal event Action<ManualWindowGesture>? GestureProgress;
    internal event Action? GesturePointerReleased;
    internal event Action<ManualWindowGesture>? GestureObserved;
    internal event Action<ManualWindowGesture>? TidyRequested;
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
        if (_disposed || !_predictPointer || _mouseHook == 0 || _activeGesture != null || _pointerMessages.Count != 0)
            return false;
        if (NativeWindowActivity.PointerBusy || NativeMethods.GetAsyncKeyState(0x04) < 0 ||
            NativeMethods.GetAsyncKeyState(0x05) < 0 || NativeMethods.GetAsyncKeyState(0x06) < 0)
        {
            // 按下与其投递之间也可能经过提交检查；留住已发布的预测，交给真实左键事件核对。
            if (_lastPredictionPoint.HasValue && _pointerMessages.Count == 0 && NativeMethods.GetAsyncKeyState(0x01) >= 0)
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

    internal bool PointerHookAvailable => _mouseHook != 0;
    internal bool TaskInputAvailable => _trackTaskInput && _mouseHook != 0;
    internal bool IsGestureInProgress => _activeGesture != null;
    internal bool IsAvailable => _eventHook != nint.Zero;
    internal bool PointerTrackingActive => _dragTimer.Enabled || _mouseHook != nint.Zero;

    internal bool Enabled
    {
        get => _enabled;
        set
        {
            if (_disposed) return;
            _enabled = value && IsAvailable;
            UpdatePointerTracking();
            if (!_enabled)
            {
                _releaseTimer.Stop();
                _pendingGesture = null;
            }
        }
    }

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
        UpdatePointerTracking();
    }

    private void UpdatePointerTracking()
    {
        if (_enabled || _trackTaskInput || _tracePointer || _restorePointer || _predictPointer)
        {
            if (_mouseHook == nint.Zero)
                _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WhMouseLl, _mouseProc, nint.Zero, 0);
        }
        else if (_mouseHook != nint.Zero)
        {
            _ = NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = nint.Zero;
        }
        bool wantsClipboardAndKeyboard = _enabled || _trackTaskInput || _tracePointer;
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
            if (!_keyboardTimer.Enabled)
            {
                _hasKeyboardBaseline = false;
                _keyboardTimer.Start();
            }
        }
        else
        {
            if (_keyboardTimer.Enabled) KeyboardObservationReset?.Invoke();
            _keyboardTimer.Stop();
            _hasKeyboardBaseline = false;
            _clientDragStart = null;
        }
        if (_activeGesture != null && (_enabled || _previewEnabled)) _dragTimer.Start();
        else _dragTimer.Stop();
        _predictionTimer.Enabled = _predictPointer && _mouseHook != 0;
    }

    internal ManualWindowGesture? LastGesture { get; private set; }

    internal void SuppressFor(int milliseconds)
    {
        var until = Environment.TickCount64 + Math.Max(0, milliseconds);
        Interlocked.Exchange(ref _suppressUntilTick, until);
        _releaseTimer.Stop();
        _pendingGesture = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _enabled = false;
        _releaseTimer.Stop();
        _dragTimer.Stop();
        _predictionTimer.Stop();
        _releaseTimer.Tick -= OnReleaseTick;
        _dragTimer.Tick -= OnDragTick;
        _predictionTimer.Tick -= OnPredictionTick;
        _releaseTimer.Dispose();
        _dragTimer.Dispose();
        _predictionTimer.Dispose();
        _keyboardTimer.Stop();
        _keyboardTimer.Dispose();
        if (_clipboardListening && Handle != nint.Zero)
        {
            _ = NativeMethods.RemoveClipboardFormatListener(Handle);
            _clipboardListening = false;
        }
        _pointerMessages.Clear();

        if (_eventHook != nint.Zero)
        {
            _ = NativeMethods.UnhookWinEvent(_eventHook);
        }
        if (_mouseHook != nint.Zero)
        {
            _ = NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = nint.Zero;
        }

        DestroyHandle();
        GC.SuppressFinalize(this);
    }

    private bool IsSuppressed => Environment.TickCount64 < Interlocked.Read(ref _suppressUntilTick);

    private void OnWinEvent(
        nint hook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint eventThread,
        uint eventTime)
    {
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
            _ = NativeMethods.PostMessage(Handle, (uint)message, hwnd, unchecked((nint)(int)eventTime));
        }
    }

    private nint OnLowLevelMouse(int code, nint message, nint dataPointer)
    {
        try
        {
            int kind = (int)message;
            if (!_disposed && code >= NativeMethods.HcAction && _predictPointer && kind == WmXButtonDown)
                _ = NativeMethods.PostMessage(Handle, PointerApproachResetMessage, _predictionGeneration, 0);
            if (!_disposed && code >= NativeMethods.HcAction && kind == NativeMethods.WmLButtonUp &&
                (_activeGesture != null || _awaitingPointerUp))
                _ = NativeMethods.PostMessage(Handle, PointerReleasedMessage, 0, 0);
            string? action = kind switch
            {
                NativeMethods.WmLButtonDown => "left-down", NativeMethods.WmLButtonUp => "left-up",
                NativeMethods.WmRButtonDown => "right-down", NativeMethods.WmRButtonUp => "right-up",
                NativeMethods.WmMButtonDown => "middle-down", NativeMethods.WmMButtonUp => "middle-up",
                NativeMethods.WmMouseWheel => "wheel", NativeMethods.WmMouseHWheel => "horizontal-wheel",
                _ => null
            };
            if (!_disposed && code >= NativeMethods.HcAction && action != null &&
                (_enabled || _trackTaskInput || _tracePointer || _predictPointer ||
                    _restorePointer && kind is NativeMethods.WmLButtonDown or NativeMethods.WmLButtonUp))
            {
                var data = Marshal.PtrToStructure<NativeMethods.MsllHookStruct>(dataPointer);
                bool injected = (data.Flags & NativeMethods.MouseInputInjected) != 0;
                if (injected)
                {
                    if (_predictPointer)
                        _ = NativeMethods.PostMessage(Handle, PointerApproachResetMessage, _predictionGeneration, 0);
                    if (_trackTaskInput || _tracePointer)
                        return NativeMethods.CallNextHookEx(_mouseHook, code, message, dataPointer);
                }
                var hit = NativeMethods.WindowFromPoint(data.Point);
                var root = hit == 0 ? 0 : NativeMethods.GetAncestor(hit, NativeMethods.GaRoot);
                var foreground = NativeMethods.GetForegroundWindow();
                bool wheel = kind is NativeMethods.WmMouseWheel or NativeMethods.WmMouseHWheel;
                var target = wheel && !NativeMethods.ScrollsInactiveWindows() ? foreground : root;
                NativeMethods.GetWindowThreadProcessId(target, out uint pid);
                long now = Environment.TickCount64;
                long tick = now - unchecked((uint)now - data.Time);
                var input = new PointerObservation(action, target, pid, hit, foreground, new(data.Point.X, data.Point.Y),
                    wheel ? unchecked((short)(data.MouseData >> 16)) : null, tick);
                // WH_MOUSE_LL 内保持轻量。用仅本线程可解析的序号投递，窗口销毁后不重新命中测试。
                int id = unchecked(++_pointerSequence);
                if (NativeMethods.PostMessage(Handle, PointerInputMessage, id, 0))
                    _pointerMessages[id] = (input, !injected && _predictPointer ? _predictionGeneration : -1);
            }
        }
        catch
        {
            // Never let a managed exception escape a global low-level hook.
        }

        return NativeMethods.CallNextHookEx(_mouseHook, code, message, dataPointer);
    }

    protected override void WndProc(ref Message message)
    {
        switch (message.Msg)
        {
            case PointerApproachResetMessage:
                if (!_disposed && _predictPointer && (int)message.WParam == _predictionGeneration) ResetPointerApproach();
                return;
            case MoveSizeStartMessage:
                BeginGesture(message.WParam);
                return;
            case PointerReleasedMessage:
                _awaitingPointerUp = false;
                if (_pendingGesture != null) DispatchLightRelease();
                GesturePointerReleased?.Invoke();
                return;
            case MoveSizeEndMessage:
                EndGesture(message.WParam, unchecked((uint)(int)message.LParam));
                return;
            case NativeMethods.WmClipboardUpdate:
                OnClipboardUpdated();
                return;
            case PointerInputMessage:
                if (_disposed || !_pointerMessages.Remove((int)message.WParam, out var queued)) return;
                var input = queued.Input;
                _lastPointerHardwareTick = Math.Max(_lastPointerHardwareTick, input.Tick);
                if (_predictPointer && queued.Generation == _predictionGeneration)
                {
                    // 先核对按下时捕获的根窗与原始事件时刻，再向其他订阅者报告普通输入。
                    if (input.Kind == "left-down")
                    {
                        PointerPressed?.Invoke(input.Target, input.TargetPid, input.Point, input.Tick);
                        ResetPointerApproach();
                    }
                    else if (input.Kind != "left-up") ResetPointerApproach();
                }
                if (_restorePointer && input.Kind is "left-down" or "left-up") RestorePointer?.Invoke(input);
                if (_tracePointer || _trackTaskInput) PointerObserved?.Invoke(input);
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
                if (input.Target == 0 || AutomationGuard.IsUtility(input.Target)) return;
                // 松开是诊断证据，不能重复增加注意力。诊断单独开启时也不能给布局授权。
                if (_trackTaskInput && input.Kind is not ("left-up" or "right-up" or "middle-up") && input.TargetPid != 0)
                {
                    NativeMethods.GetWindowThreadProcessId(input.Target, out uint currentPid);
                    if (currentPid == input.TargetPid)
                        TaskInput?.Invoke(input.Target, input.TargetPid, input.Tick, input.Kind is "left-down" or "middle-down",
                            input.Kind == "left-down" && _clientDragStart != null);
                }
                return;
        }

        base.WndProc(ref message);
    }

    private void BeginGesture(nint hwnd)
    {
        if (_disposed || AutomationGuard.IsUtility(hwnd) || !WindowManager.TryGetVisualRect(hwnd, out var rect))
        {
            return;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return;
        // A genuine new drag overrides our own placement cooldown. SetWindowPos does not
        // start a user move/size loop, and must not hide a quick corrective gesture.
        Interlocked.Exchange(ref _suppressUntilTick, 0);
        _releaseTimer.Stop();
        _pendingGesture = null;
        _clientDragStart = null;
        var now = Environment.TickCount64;
        _ = NativeMethods.GetCursorPos(out var cursor);
        var samples = new List<PointerMotionSample>(MaximumPointerSamples)
        {
            new(new PointI(cursor.X, cursor.Y), 0),
        };
        _awaitingPointerUp = false;
        var active = new ActiveGesture(hwnd, pid, rect, GetWorkArea(hwnd), now, samples);
        _activeGesture = active;
        if (_predictPointer) ResetPointerApproach();
        GestureStarted?.Invoke(hwnd);
        if (_enabled || _previewEnabled) _dragTimer.Start();
        if (_previewEnabled) PublishPreview(active, rect, now);
    }

    private void EndGesture(nint hwnd, uint eventTime)
    {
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
        GestureObserved?.Invoke(gesture);
        if (_enabled && gesture.StartRect != gesture.EndRect)
        {
            _pendingGesture = gesture;
            DispatchLightRelease();
        }
    }

    private static ManualWindowGesture BuildGesture(ActiveGesture active, RectI rect, long now, long? releasedAt = null) =>
        new(active.WindowHandle, active.StartRect, rect, active.WorkArea, ClassifyGesture(active.StartRect, rect),
            active.Samples.ToArray(), Math.Max(1, now - active.StartTick), EstimateEndSpeed(active.Samples), releasedAt)
        { ProcessId = active.ProcessId };

    private void OnReleaseTick(object? sender, EventArgs e) => DispatchLightRelease();

    private void DispatchLightRelease()
    {
        _releaseTimer.Stop();
        if (_disposed || !_enabled || IsSuppressed || _activeGesture != null || _pendingGesture is not { } gesture) return;
        var foreground = NativeMethods.GetForegroundWindow();
        NativeMethods.GetWindowThreadProcessId(foreground, out var pid);
        var state = AutomaticLayoutPolicy.ReleaseState(gesture, foreground, pid, Environment.TickCount64, NativeWindowActivity.PointerBusy);
        if (state == GestureReleaseState.Wait) { _releaseTimer.Start(); return; }
        _pendingGesture = null;
        if (state == GestureReleaseState.Ready) TidyRequested?.Invoke(gesture);
    }

    private void OnDragTick(object? sender, EventArgs e)
    {
        if (_activeGesture is not { } active) return;
        AddPointerSample(active);
        long now = Environment.TickCount64;
        if (!_previewEnabled || now - active.PreviewTick < GesturePreviewMilliseconds ||
            !WindowManager.TryGetVisualRect(active.WindowHandle, out var rect)) return;
        NativeMethods.GetWindowThreadProcessId(active.WindowHandle, out var pid);
        if (active.ProcessId != pid || NativeMethods.GetForegroundWindow() != active.WindowHandle) return;
        PublishPreview(active, rect, now);
    }

    private void PublishPreview(ActiveGesture active, RectI rect, long now)
    {
        // Even if the frame stops changing, emit one settled speed sample after a fast
        // approach. A held, settled frame keeps existing preview data fresh without
        // submitting a new computation at pointer-sampling frequency.
        active.PreviewTick = now;
        bool settled = EstimateEndSpeed(active.Samples) < 100;
        if (active.PreviewRect is { } last && WindowStateRules.Near(last, rect) && active.PreviewSettled == settled &&
            (!settled || now - active.PreviewOfferedAt < SettledPreviewRefreshMilliseconds)) return;
        active.PreviewOfferedAt = now;
        active.PreviewRect = rect;
        active.PreviewSettled = settled;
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
        if (cursorMoved || advance <= 0 || age > _keyboardTimer.Interval * 2 ||
            _pointerMessages.Count != 0 || NativeWindowActivity.PointerBusy ||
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

    private static RectI GetWorkArea(nint hwnd)
    {
        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
        var info = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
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
        internal long PreviewTick { get; set; }
        internal long PreviewOfferedAt { get; set; }
        internal RectI? PreviewRect { get; set; }
        internal bool PreviewSettled { get; set; }
        internal RectI StartRect { get; } = startRect;
        internal RectI WorkArea { get; } = workArea;
        internal long StartTick { get; } = startTick;
        internal List<PointerMotionSample> Samples { get; } = samples;
    }

}
