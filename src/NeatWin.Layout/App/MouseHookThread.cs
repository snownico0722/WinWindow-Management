using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using NeatWin.Core;
using NeatWin.Windows;

namespace NeatWin.App;

// WH_MOUSE_LL 把消息发回安装线程。布局线程即使在等窗口、采样或求解，也不能拖住系统分发下一次输入。
internal sealed class MouseHookThread : IDisposable
{
    internal sealed record Subscription(bool Attention, bool Trace, bool Predict, bool Restore, bool Preview, int Generation);
    internal readonly record struct Packet(Subscription Source, PointerObservation Input, bool Injected, RectI? PressOuter);

    private readonly nint _sink;
    private readonly uint _message;
    private readonly Thread _thread;
    private readonly NativeMethods.LowLevelMouseProc _callback;
    private readonly TaskCompletionSource<Dispatcher?> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<int, Packet> _pending = new();
    private static int s_sequence;
    private volatile bool _stopping;
    internal volatile Subscription Current;

    internal MouseHookThread(nint sink, uint message, Subscription source)
    {
        _sink = sink;
        _message = message;
        Current = source;
        _callback = OnMouse;
        _thread = new Thread(Run) { IsBackground = true, Name = "WinWindow pointer input" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        // 开启时立即报告真实的输入覆盖。安装异常或线程未就绪时仍允许无钩子的几何观察。
        if (!_ready.Task.Wait(TimeSpan.FromSeconds(2)) || _ready.Task.Result == null) Dispose();
    }

    internal bool Available => !_stopping && _thread.IsAlive;
    internal Thread Worker => _thread;
    internal bool HasPending => !_pending.IsEmpty;
    internal bool Take(int id, out Packet packet) => _pending.TryRemove(id, out packet);

    private void Run()
    {
        nint hook = 0;
        try
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            hook = NativeMethods.SetWindowsHookEx(NativeMethods.WhMouseLl, _callback, nint.Zero, 0);
            if (hook == 0) return;
            _ready.TrySetResult(dispatcher);
            if (!_stopping) Dispatcher.Run();
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"Mouse hook unavailable: {ex.Message}"); }
        finally
        {
            _stopping = true;
            if (hook != 0) _ = NativeMethods.UnhookWindowsHookEx(hook);
            _ready.TrySetResult(null);
        }
    }

    private nint OnMouse(int code, nint message, nint data)
    {
        try
        {
            // 高频移动不分配、不投递。轨迹依旧由原来的定时采样取得。
            if (!_stopping && code == NativeMethods.HcAction && Kind((int)message) is { } kind)
            {
                var source = Current;
                if (source.Attention || source.Trace || source.Predict || kind is "left-down" or "left-up")
                {
                    var raw = Marshal.PtrToStructure<NativeMethods.MsllHookStruct>(data);
                    var packet = Capture(source, kind, raw);
                    // 先发布后通知。两个线程的消息泵独立运行，旧实例的迟到消息也不能取走新实例的输入。
                    int id = Interlocked.Increment(ref s_sequence);
                    if (_pending.TryAdd(id, packet) && (_stopping || !NativeMethods.PostMessage(_sink, _message, id, 0)))
                        _pending.TryRemove(id, out _);
                }
            }
        }
        catch { /* 任意观测失败都必须放行系统输入。 */ }
        return NativeMethods.CallNextHookEx(nint.Zero, code, message, data);
    }

    private static string? Kind(int message) => message switch
    {
        NativeMethods.WmLButtonDown => "left-down", NativeMethods.WmLButtonUp => "left-up",
        NativeMethods.WmRButtonDown => "right-down", NativeMethods.WmRButtonUp => "right-up",
        NativeMethods.WmMButtonDown => "middle-down", NativeMethods.WmMButtonUp => "middle-up",
        NativeMethods.WmMouseWheel => "wheel", NativeMethods.WmMouseHWheel => "horizontal-wheel",
        0x020B => "x-down", // XBUTTON 只切断轨迹
        _ => null
    };

    private static Packet Capture(Subscription source, string kind, NativeMethods.MsllHookStruct raw)
    {
        bool injected = (raw.Flags & NativeMethods.MouseInputInjected) != 0;
        long now = Environment.TickCount64;
        long tick = now - unchecked((uint)now - raw.Time);
        var point = new PointI(raw.Point.X, raw.Point.Y);
        if (kind == "x-down" || injected && (source.Attention || source.Trace))
            return new(source, new(kind, 0, 0, 0, 0, point, null, tick), injected, null);

        // 命中目标与按下前的外框随点击立即改变。这里只取当时的原生标识和外框，
        // DWM 可见边框、客户区判断、订阅者回调都留给布局线程。
        nint hit = NativeMethods.WindowFromPoint(raw.Point);
        nint foreground = NativeMethods.GetForegroundWindow();
        bool wheel = kind is "wheel" or "horizontal-wheel";
        nint target = wheel && !NativeMethods.ScrollsInactiveWindows() ? foreground :
            hit == 0 ? 0 : NativeMethods.GetAncestor(hit, NativeMethods.GaRoot);
        NativeMethods.GetWindowThreadProcessId(target, out uint pid);
        RectI? outer = !injected && (source.Preview || source.Restore) && kind == "left-down" && pid != 0 && pid != Environment.ProcessId &&
            WindowManager.TryGetRect(target, out var rect) && !rect.IsEmpty ? rect : null;
        return new(source, new(kind, target, pid, hit, foreground, point,
            wheel ? unchecked((short)(raw.MouseData >> 16)) : null, tick), injected, outer);
    }

    public void Dispose()
    {
        _stopping = true;
        if (_ready.Task.IsCompletedSuccessfully && _ready.Task.Result is { HasShutdownStarted: false } dispatcher)
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        // 不等待布局线程回调，退出时也不让异常的消息泵无限阻塞关闭。
        _thread.Join(TimeSpan.FromSeconds(1));
        _pending.Clear();
    }
}
