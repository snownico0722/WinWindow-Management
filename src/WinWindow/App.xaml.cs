using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace WinWindow;

public partial class App : Application
{
    private const int ElevationCancelled = 1223;
    private const string ElevationHandoff = "--elevation-parent";
    internal const string FixtureControllerArgument = "--fixture-controller";
    internal const uint RejectFixtureSizeMessage = 0x8016;
    private Mutex? _instance;
    private bool _ownsInstance;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            // Chromium launches the registered host with the extension origin. Dispatch it
            // before single-instance and elevation so it stays a headless, read-only relay.
            if (e.Args.FirstOrDefault() is { } origin && origin.StartsWith("chrome-extension://", StringComparison.Ordinal))
            {
                var hostDirectory = NeatWin.App.BrowserBridge.ResolveHostDirectory(origin, Environment.ProcessPath);
                Shutdown(hostDirectory == null ? 1 : await Task.Run(() => NeatWin.App.BrowserBridge.RunNativeHostAsync(origin,
                    hostDirectory, Console.OpenStandardInput(), Console.OpenStandardOutput())));
                return;
            }
            if (e.Args.FirstOrDefault() == "--replay")
            {
                Native.AttachParentConsoleForReplay();
                Shutdown(await Task.Run(() => NeatWin.Core.LayoutReplayEngine.RunCli(e.Args[1..])));
                return;
            }
            if (e.Args.FirstOrDefault() == "--fixture") { OpenFixture(e.Args); return; }
            if (e.Args.FirstOrDefault() == "--self-test")
            {
                int result = await SmokeTests.RunAsync(e.Args.Length > 1 ? e.Args[1] : "TestResults");
                Shutdown(result); return;
            }
            bool dev = e.Args.Contains("--dev");
            string title = dev ? "WinWindow Management · Dev" : "WinWindow Management";
            bool isAdministrator = IsAdministrator();
            string? handoffDirectory = null;
            bool sameStartupUser = true;
            bool trayLaunch = e.Args.Contains("--minimized");
            if (isAdministrator && e.Args.Length >= 4 && e.Args[^4] == ElevationHandoff &&
                int.TryParse(e.Args[^3], NumberStyles.None, CultureInfo.InvariantCulture, out int parentId) &&
                parentId > 0 && parentId != Environment.ProcessId)
            {
                await WaitForStartupParentAsync(parentId);
                using var identity = WindowsIdentity.GetCurrent();
                sameStartupUser = string.Equals(e.Args[^2], identity.User?.Value, StringComparison.Ordinal);
                handoffDirectory = e.Args[^1];
            }
            try { _instance = new Mutex(true, @"Local\WinWindow.Management." + (dev ? "dev" : "main"), out _ownsInstance); }
            catch (UnauthorizedAccessException) { _ownsInstance = false; }
            if (!_ownsInstance)
            {
                if (trayLaunch) { Shutdown(); return; }
                // An elevated owner's mutex can deny access. Its window still
                // accepts the dedicated Show message; never start a duplicate.
                nint existing = 0;
                for (int i = 0; i < 10 && existing == 0; i++)
                {
                    existing = Native.FindWindow(null, title);
                    if (existing == 0) await Task.Delay(80);
                }
                if (existing == 0) throw new InvalidOperationException(UiText.Get("RunningNotFound"));
                Native.GetWindowThreadProcessId(existing, out uint pid);
                Native.AllowSetForegroundWindow(pid);
                if (!Native.PostMessage(existing, DesktopIntegration.WakeMessage, 0, 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), UiText.Get("WakeFailed"));
                Shutdown(); return;
            }
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), dev ? "WinWindow-Management-dev" : "WinWindow-Management");
            int dataIndex = Array.IndexOf(e.Args, "--data-dir");
            if (dev && dataIndex >= 0 && dataIndex + 1 < e.Args.Length) directory = Path.GetFullPath(e.Args[dataIndex + 1]);
            directory = handoffDirectory ?? directory;
            string? elevationError = null;
            if (!isAdministrator && !e.Args.Contains(DesktopIntegration.NoStartupElevation) &&
                StateStore.RequestAdministratorOnLaunch(directory))
            {
                try
                {
                    await Task.Run(() => RelaunchAsAdministrator(e.Args, directory));
                    Shutdown(); return;
                }
                // 用户取消权限提示后仍可管理普通窗口。这里继续当前实例的启动流程，让本次选择生效。
                catch (Win32Exception ex) when (ex.NativeErrorCode == ElevationCancelled) { }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { elevationError = ex.Message; }
            }
            var store = new StateStore(directory);
            string? startupError = null;
            if (trayLaunch && isAdministrator && sameStartupUser &&
                store.Preferences.StartWithWindows && store.Preferences.RunAsAdministrator)
            {
                try { DesktopIntegration.MigrateElevatedAutostart(); }
                catch (Exception ex)
                {
                    // 注册失败不能让本次登录启动失败；旧自启配置保持原状。
                    startupError = ex.Message;
                }
            }
            var window = new MainWindow(store, canConfigureStartup: sameStartupUser) { Title = title };
            MainWindow = window;
            SessionEnding += (_, _) => { window.SaveGeometry(); window.Manager.RestoreForSessionEnd(); };
            // A tray launch creates the native message endpoint without showing
            // and later hiding it. Otherwise initialization can hide a window
            // that the user has already woken, or briefly expose a false wake.
            if (trayLaunch) new WindowInteropHelper(window).EnsureHandle();
            else window.Show();
            await window.InitializeAsync();
            if (elevationError is not null) window.ShowStatus(UiText.Format("AdministratorLaunchFailed", elevationError));
            if (startupError is not null) window.ShowStatus(UiText.Format("AutostartRegistrationFailed", startupError));
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "WinWindow", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static async Task WaitForStartupParentAsync(int parentId)
    {
        // The original instance keeps the lock while Windows waits for confirmation.
        Process parent;
        try { parent = Process.GetProcessById(parentId); }
        catch (ArgumentException) { return; } // The parent already exited.
        using (parent) await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static void RelaunchAsAdministrator(string[] args, string dataDirectory)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException(UiText.Get("MissingExePath"));
        var start = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
        foreach (string arg in args) start.ArgumentList.Add(arg);
        start.ArgumentList.Add(ElevationHandoff);
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var identity = WindowsIdentity.GetCurrent();
        start.ArgumentList.Add(identity.User?.Value ?? "unknown");
        start.ArgumentList.Add(dataDirectory);
        using var process = Process.Start(start) ?? throw new InvalidOperationException(UiText.Get("AdministratorProcessMissing"));
    }

    private static void PublishFixtureHandle(string path, nint hwnd)
    {
        // Readers treat the marker's existence as readiness. Publish it only after its writer closes.
        var pending = path + ".tmp";
        File.WriteAllText(pending, hwnd.ToInt64().ToString());
        File.Move(pending, path);
    }

    private void OpenFixture(string[] args)
    {
        bool reject = args.Contains("reject");
        int controllerIndex = Array.IndexOf(args, FixtureControllerArgument);
        bool hasController = uint.TryParse(args.ElementAtOrDefault(controllerIndex + 1), out uint controllerPid) &&
            controllerIndex >= 0 && controllerPid is > 0 and < uint.MaxValue;
        // The current foreground fixture can permit its test controller to activate the next window.
        void PermitController(object? sender, EventArgs e) => Native.AllowSetForegroundWindow(controllerPid);
        if (!reject)
        {
            bool twins = args.Contains("twins");
            string title = twins ? "WinWindow duplicate fixture" : "窗口测试 · 文档工作区";
            var stalled = args.Contains("stall") ? new StalledTarget(args[3]) : null;
            var activity = args.Contains("activity") ? new ActivityTarget() : null;
            bool rejectSize = false;
            int rejectedSizes = 0;

            nint CommonMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
            {
                if (hasController && message == 0x0006 && ((int)wParam & 0xFFFF) != 0)
                    Native.AllowSetForegroundWindow(controllerPid);
                return 0;
            }

            nint TargetMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
            {
                if (message == 0x0002) // WM_DESTROY
                {
                    stalled?.Dispose();
                    activity?.Dispose();
                    _ = Dispatcher.BeginInvoke(new Action(Shutdown));
                }
                if (message == RejectFixtureSizeMessage)
                {
                    if (wParam == 1) { rejectSize = true; rejectedSizes = 0; }
                    else if (wParam == 0) rejectSize = false;
                    handled = true;
                    return rejectedSizes;
                }
                if (rejectSize && message == 0x0046) // WM_WINDOWPOSCHANGING
                {
                    // WINDOWPOS: two HWNDs, x/y/cx/cy, then flags. Reject sizing but allow the simulated move.
                    int flagsOffset = 2 * IntPtr.Size + 4 * sizeof(int);
                    int flags = Marshal.ReadInt32(lParam, flagsOffset);
                    if ((flags & 1) == 0)
                    {
                        Marshal.WriteInt32(lParam, flagsOffset, flags | 1); // SWP_NOSIZE
                        rejectedSizes++;
                    }
                }
                if (activity != null) activity.Observe(message, wParam);
                _ = CommonMessage(hwnd, message, wParam, lParam, ref handled);
                return stalled?.OnMessage(message, ref handled) ?? 0;
            }

            if (twins) _ = Native.CreateFixtureWindow(title, CommonMessage, 32515);
            var target = Native.CreateFixtureWindow(title, TargetMessage, twins ? 32516 : 0);
            activity?.Start(target);
            PublishFixtureHandle(args[1], target);
            return;
        }
        var window = new Window
        {
            Title = "窗口测试 · 拒绝最小化", Width = 640, Height = 420,
            Content = new TextBlock { Text = "WinWindow WPF 兼容性验证", Margin = new Thickness(32), FontSize = 24 }
        };
        if (hasController) window.Activated += PermitController;
        MainWindow = window; window.Closed += (_, _) => Shutdown();
        window.StateChanged += (_, _) =>
        {
            if (window.WindowState == WindowState.Minimized) window.Dispatcher.BeginInvoke(new Action(() => window.WindowState = WindowState.Normal), DispatcherPriority.Send);
        };
        window.Show(); PublishFixtureHandle(args[1], new WindowInteropHelper(window).Handle);
    }
    // Standalone fixture with an application-controlled pause and a measurable heartbeat.
    private sealed class ActivityTarget : IDisposable
    {
        private readonly DispatcherTimer _clock = new(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        private bool _running;
        private int _ticks;

        internal void Start(nint hwnd)
        {
            _clock.Tick += (_, _) =>
            {
                if (_running) _ticks++;
                bool focused = Native.GetForegroundWindow() == hwnd &&
                    Native.GetActiveWindow() == hwnd &&
                    Native.GetFocus() == hwnd;
                _ = Native.SetWindowTextW(hwnd, $"activity:{(_running ? "running" : "paused")}:{(focused ? "focused" : "unfocused")}:{_ticks}");
            };
            _clock.Start();
        }

        internal void Observe(int message, nint wParam)
        {
            if (message == Native.AppActivationMessage) _running = wParam != 0;
            else if (message == 0x0006 && ((int)wParam & 0xFFFF) == 0) _running = false;
            else if (message == 0x0008) _running = false;
        }

        public void Dispose() => _clock.Stop();
    }

    internal const uint StallFixtureMessage = 0x8015;

    // Block a real cross-thread native operation for the regression test.
    private sealed class StalledTarget : IDisposable
    {
        private readonly EventWaitHandle _entered, _release;
        private bool _armed;

        public StalledTarget(string name)
        {
            _entered = EventWaitHandle.OpenExisting(name + ".entered");
            _release = EventWaitHandle.OpenExisting(name + ".release");
        }

        internal nint OnMessage(int message, ref bool handled)
        {
            if (message == 0x8014) { _armed = true; handled = true; return 0; }
            if (message == StallFixtureMessage)
            {
                _entered.Set(); _release.WaitOne(); handled = true; return 0;
            }
            if (_armed && message == 0x0046 && (Native.InSendMessageEx(0) & 9) == 1)
            {
                _armed = false;
                _entered.Set(); _release.WaitOne();
            }
            return 0;
        }

        public void Dispose()
        {
            _entered.Dispose();
            _release.Dispose();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        (MainWindow as MainWindow)?.Cleanup();
        if (_ownsInstance) _instance?.ReleaseMutex();
        _instance?.Dispose(); base.OnExit(e);
    }
}
