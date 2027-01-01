using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Media;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;

namespace WinWindow;

internal sealed class DesktopIntegration : IDisposable
{
    public static readonly uint WakeMessage = Native.RegisterWindowMessage("WinWindow.Management.Show.v1");
    private readonly MainWindow _window;
    private readonly nint _hwnd;
    private readonly HwndSource _source;
    private static readonly uint TaskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
    private readonly HwndSource _tray;
    private readonly nint _trayIcon;
    private readonly WindowManager _manager;
    private bool _trayRegistered, _showingTrayMenu, _undoAvailable;
    private readonly Native.EventProc _eventCallback;
    private readonly List<nint> _hooks = new();
    private readonly IDisposable? _audioWatch;
    private int _audioQueued;
    private Dictionary<int, string> _actions = new();
    private Dictionary<string, string> _hotkeys = new();
    private bool _disposed, _eventQueued, _foregroundPending;
    public event Action<string>? ActionRequested;
    public event Action<bool>? WindowsChanged;
    internal nint LastExternalForeground { get; private set; }
    public event Action<WindowItem>? RecoveryRequested;

    public DesktopIntegration(MainWindow window, WindowManager manager)
    {
        _window = window;
        _manager = manager;
        _hwnd = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(_hwnd)!;
        _source.AddHook(Message);
        if (WakeMessage == 0) throw new Win32Exception(UiText.Get("WakeUnavailable"));
        // Only this parameterless Show request is permitted across UIPI.
        if (!Native.ChangeWindowMessageFilterEx(_hwnd, WakeMessage, 1, 0))
            window.ShowStatus(UiText.Format("WakePermission", Marshal.GetLastPInvokeError()));
        // 托盘单独接收 shell 回调和 TaskbarCreated 广播，弹菜单时无需激活工作台。
        _tray = new HwndSource(new HwndSourceParameters("WinWindow.Tray")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, hidden
            ExtendedWindowStyle = (int)Native.ToolWindow
        });
        _tray.AddHook(TrayMessage);
        using var iconStream = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/WinWindow;component/Assets/WinWindow.ico")).Stream;
        _trayIcon = Native.LoadTrayIcon(_tray.Handle, iconStream);
        RegisterTray();
        _audioWatch = Native.WatchAudioChanges(endpointChanged =>
        {
            const int endpointBit = 2, sessionBit = 1;
            var dispatcher = _window.Dispatcher;
            if (dispatcher.HasShutdownStarted ||
                System.Threading.Interlocked.Or(ref _audioQueued, endpointChanged ? endpointBit : sessionBit) != 0) return;
            _ = dispatcher.BeginInvoke(new Action(() =>
            {
                int changes = System.Threading.Interlocked.Exchange(ref _audioQueued, 0);
                if (_disposed || !manager.HasManagedWindows) return;
                _ = (changes & endpointBit) != 0 ? manager.OnAudioEndpointChangedAsync() : manager.OnAudioSessionCreatedAsync();
            }));
        });
        var initialForeground = Native.GetForegroundWindow();
        Native.GetWindowThreadProcessId(initialForeground, out uint lastForegroundProcess);
        _window.LayoutFocus.Visit(initialForeground, lastForegroundProcess, Environment.TickCount64);
        if (initialForeground != 0 && Native.IsTarget(initialForeground)) LastExternalForeground = initialForeground;
        _eventCallback = (_, ev, hwnd, objectId, childId, _, eventTime) =>
        {
            if (_disposed || hwnd == 0 || (ev >= 0x8000 && (objectId != 0 || childId != 0)) || _window.Dispatcher.HasShutdownStarted) return;
            var now = Environment.TickCount64;
            long tick = now - unchecked((uint)now - eventTime);
            if (ev is 0x8000 or 0x8002 or 0x16 or 0x17 && Native.GetAncestor(hwnd, 2) == hwnd)
            {
                Native.GetWindowThreadProcessId(hwnd, out var surfacePid);
                if (ev == 0x8000) _window.LayoutFocus.Created(hwnd, surfacePid, tick);
                else
                {
                    if (ev is 0x16 or 0x17) _window.LayoutFocus.MinimizeChanged(hwnd, surfacePid, tick, restoring: ev == 0x17);
                    if (ev != 0x16) _window.LayoutFocus.Shown(hwnd, surfacePid, tick);
                }
            }
            if (ev == 0x8001) _window.LayoutFocus.Retire(hwnd);
            if (ev == 3)
            {
                Native.GetWindowThreadProcessId(hwnd, out var current);
                _window.LayoutFocus.Visit(hwnd, current, tick);
                if (Native.IsTarget(hwnd)) LastExternalForeground = hwnd;
                var previous = lastForegroundProcess;
                lastForegroundProcess = current;
                if (previous != 0 && current != previous)
                    _window.Dispatcher.BeginInvoke(new Action(() => { if (!_disposed) manager.OnApplicationDeactivated(previous); }));
                _foregroundPending = true;
            }
            if (_eventQueued) return;
            _eventQueued = true;
            _window.Dispatcher.BeginInvoke(new Action(() =>
            {
                bool foreground = _foregroundPending;
                _eventQueued = _foregroundPending = false;
                if (!_disposed) WindowsChanged?.Invoke(foreground);
            }));
        };
        AddHook(3, 3); AddHook(0x16, 0x17); AddHook(0x8000, 0x8003); AddHook(0x800C, 0x800C);
    }

    private void RegisterTray()
    {
        _trayRegistered = _trayIcon != 0 && Native.AddTrayIcon(_tray.Handle, _trayIcon);
    }

    private nint TrayMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (_disposed) return 0;
        if (TaskbarCreated != 0 && (uint)message == TaskbarCreated)
        {
            RegisterTray();
            return 0;
        }
        if ((uint)message != Native.TrayCallback || !Native.IsTrayCallback(lParam)) return 0;
        handled = true;
        switch ((ushort)lParam)
        {
            case Native.TrayActivate:
            case Native.TrayKeyActivate:
                Dispatch("togglePanel");
                break;
            case Native.TrayContextMenu when !_showingTrayMenu:
                _showingTrayMenu = true;
                try { Native.ShowTrayMenu(hwnd, Native.TrayMenuPosition(hwnd), BuildTrayItems())?.Invoke(); }
                finally { _showingTrayMenu = false; }
                break;
        }
        return 0;
    }

    private Native.TrayMenuItem[] BuildTrayItems()
    {
        Native.TrayMenuItem Command(string key, string action, bool enabled = true, bool isDefault = false) =>
            new(UiText.Get(key), () => Dispatch(action), enabled, IsDefault: isDefault);

        var managed = _manager.Items.Where(item => item.IsManaged || item.Remembered)
            .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var pinned = managed.Select(item => new Native.TrayMenuItem(TrayTitle(item.Title, 44),
            () => _window.Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (!_disposed) await _window.ExecuteRowAsync(item, "pin");
            })), Checked: item.Pinned)).ToArray();
        var hidden = _manager.Items.Where(item => item.IsManaged &&
                (item.IsHidden || item.IsParked || item.IsIconCollapsed || item.Opacity == 0))
            .Select(item => new Native.TrayMenuItem(TrayTitle(item.Title, 40),
                () => _window.Dispatcher.BeginInvoke(new Action(() => { if (!_disposed) RecoveryRequested?.Invoke(item); }))))
            .ToArray();

        return
        [
            Command("OpenPanel", "show", isDefault: true),
            Command("ToggleCapsule", "compact"),
            new(null),
            Command("Arrange", "arrange"),
            Command("UndoLast", "undoLayout", _undoAvailable),
            new(null),
            Command("AddWindow", "pickWindow"),
            new(UiText.Get("TrayManaged"), Enabled: pinned.Length != 0, Children: pinned),
            new(UiText.Get("FindHidden"), Enabled: hidden.Length != 0, Children: hidden),
            Command("UnpinAll", "unpinAll", managed.Any(item => item.Pinned || item.WantsPin)),
            Command("RestoreAll", "recover"),
            new(null),
            Command("Quit", "quit")
        ];
    }

    private static string TrayTitle(string title, int limit)
    {
        if (title.Length <= limit) return title;
        if (char.IsHighSurrogate(title[limit - 1])) limit--;
        return title[..limit] + "…";
    }

    internal void SetUndoAvailable(bool available) => _undoAvailable = available;

    private void AddHook(uint first, uint last)
    {
        nint hook = Native.SetWinEventHook(first, last, 0, _eventCallback, 0, 0, 0);
        if (hook != 0) _hooks.Add(hook);
    }

    private void Dispatch(string action) => _window.Dispatcher.BeginInvoke(new Action(() => { if (!_disposed) ActionRequested?.Invoke(action); }));

    private nint Message(nint hwnd, int msg, nint wp, nint lp, ref bool handled)
    {
        if ((uint)msg == WakeMessage && wp == 0 && lp == 0) { Dispatch("show"); handled = true; }
        else if (msg == 0x0312 && _actions.TryGetValue(wp.ToInt32(), out string? action))
        {
            if (!_window.CaptureRegisteredHotkey(_hotkeys[action])) Dispatch(action == "show" ? "togglePanel" : action);
            handled = true;
        }
        return 0;
    }

    public void Notify(string message) => NotifyTray(message, warning: true);

    internal void NotifyInfo(string message) => NotifyTray(message, warning: false);

    private void NotifyTray(string message, bool warning)
    {
        if (_trayRegistered) Native.ShowTrayNotification(_tray.Handle, message, warning);
    }

    private readonly SoundPlayer _pinSound = new(typeof(DesktopIntegration).Assembly
        .GetManifestResourceStream("WinWindow.Resources.PinFeedback.wav")!);

    internal void PlayPinSound() => _pinSound.Play();

    public static (uint Modifiers, uint Key) ParseHotkey(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (0, 0);
        string[] parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        uint mods = 0;
        for (int i = 0; i < parts.Length - 1; i++)
            mods |= parts[i].ToLowerInvariant() switch { "win" => 8u, "ctrl" => 2u, "alt" => 1u, "shift" => 4u, _ => throw new ArgumentException(UiText.Get("InvalidModifier")) };
        if (mods == 0 || !Enum.TryParse(parts.LastOrDefault(), true, out Key key) || key is Key.None or Key.System or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            throw new ArgumentException(UiText.Get("MissingShortcutKey"));
        return (mods, (uint)KeyInterop.VirtualKeyFromKey(key));
    }

    private Dictionary<int, string> Register(Dictionary<string, string> settings)
    {
        var result = new Dictionary<int, string>();
        try
        {
            int id = 1;
            foreach (var entry in settings)
            {
                // 批量还原仍可从托盘菜单调用，但旧版本的快捷键动作不再注册。
                if (entry.Key == "recover") continue;
                var key = ParseHotkey(entry.Value);
                if (key.Key == 0) continue;
                if (!Native.RegisterHotKey(_hwnd, id, key.Modifiers | 0x4000, key.Key)) throw new Win32Exception(UiText.Format("ShortcutRegistrationFailed", entry.Value));
                result.Add(id++, entry.Key);
            }
            return result;
        }
        catch { foreach (int id in result.Keys) Native.UnregisterHotKey(_hwnd, id); throw; }
    }

    public void ApplyHotkeys(Dictionary<string, string> settings)
    {
        // 两个动作可能互换快捷键，旧绑定会占着新方案要用的键。整组释放后再注册，遇到占用时尝试恢复旧方案。
        foreach (int id in _actions.Keys) Native.UnregisterHotKey(_hwnd, id);
        try { _actions = Register(settings); _hotkeys = new(settings); }
        catch { _actions = Register(_hotkeys); throw; }
    }

    internal const string NoStartupElevation = "--no-startup-elevation";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const int TaskNotFound = unchecked((int)0x80070002);

    private static bool DevelopmentStartup => Environment.GetCommandLineArgs().Contains("--dev");
    private static string StartupName => DevelopmentStartup ? "WinWindowManagement-dev" : "WinWindowManagement";
    private static string StartupExecutable =>
        Environment.ProcessPath ?? throw new InvalidOperationException(UiText.Get("MissingExePath"));

    private static string StartupArguments(bool suppressElevation)
    {
        string host = string.Equals(Path.GetFileNameWithoutExtension(StartupExecutable), "dotnet",
            StringComparison.OrdinalIgnoreCase) ? $"\"{Path.GetFullPath(Environment.GetCommandLineArgs()[0])}\" " : "";
        return host + (DevelopmentStartup ? "--dev " : "") + "--minimized" +
            (suppressElevation ? " " + NoStartupElevation : "");
    }

    private static string StartupCommand(bool suppressElevation) =>
        $"\"{StartupExecutable}\" {StartupArguments(suppressElevation)}";

    internal static void MigrateElevatedAutostart()
    {
        // 只迁移我们正在用的旧自启项；手动启动不改写最后一次设置。
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(StartupName) is string command &&
            string.Equals(command, StartupCommand(false), StringComparison.OrdinalIgnoreCase))
            SetAutostart(true, true, true);
    }

    internal static void SetAutostart(bool enabled, bool administrator, bool elevated)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new InvalidOperationException(UiText.Get("StartupIdentityUnavailable"));
        string taskName = StartupName + "-" + sid;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        var serviceType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(serviceType)!;
        service.Connect();
        dynamic folder = service.GetFolder(@"\");
        bool hadTask;
        try { _ = folder.GetTask(taskName); hadTask = true; }
        catch (Exception e) when (e.HResult == TaskNotFound) { hadTask = false; }

        if (enabled && administrator && elevated)
        {
            const int logonTrigger = 9, execAction = 0, interactiveToken = 3, highest = 1;
            const int createOrUpdate = 6, doNotAddPrincipalAce = 0x10;
            dynamic definition = service.NewTask(0);
            definition.RegistrationInfo.Description = "Start WinWindow in the current user's notification area.";
            definition.Principal.UserId = sid;
            definition.Principal.LogonType = interactiveToken;
            definition.Principal.RunLevel = highest;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT0S";
            dynamic trigger = definition.Triggers.Create(logonTrigger);
            trigger.UserId = sid;
            dynamic action = definition.Actions.Create(execAction);
            action.Path = StartupExecutable;
            action.Arguments = StartupArguments(true);
            action.WorkingDirectory = Path.GetDirectoryName(StartupExecutable)!;
            // 当前用户可查询状态，但必须以管理员身份修改高权限任务。
            string sddl = $"O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;{sid})";
            folder.RegisterTaskDefinition(taskName, definition, createOrUpdate | doNotAddPrincipalAce,
                sid, null, interactiveToken, sddl);
            try { key.DeleteValue(StartupName, false); }
            catch
            {
                if (!hadTask) folder.DeleteTask(taskName, 0);
                throw;
            }
            return;
        }

        if (enabled && administrator && hadTask) return;

        string? previous = key.GetValue(StartupName) as string;
        if (enabled) key.SetValue(StartupName, StartupCommand(!administrator));
        else key.DeleteValue(StartupName, false);
        try
        {
            if (hadTask) folder.DeleteTask(taskName, 0);
        }
        catch
        {
            // 删除失败时恢复旧入口，不留下两条自启动作。
            if (previous is null) key.DeleteValue(StartupName, false);
            else key.SetValue(StartupName, previous);
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _audioWatch?.Dispose();
        foreach (int id in _actions.Keys) Native.UnregisterHotKey(_hwnd, id);
        foreach (nint hook in _hooks) Native.UnhookWinEvent(hook);
        _source.RemoveHook(Message);
        if (_trayRegistered) Native.RemoveTrayIcon(_tray.Handle);
        _tray.Dispose();
        if (_trayIcon != 0) Native.DestroyIcon(_trayIcon);
        _pinSound.Dispose();
    }
}
