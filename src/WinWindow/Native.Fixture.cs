using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace WinWindow;

internal static partial class Native
{
    private const string FixtureWindowClass = "WinWindow.TestFixture";
    private static readonly Dictionary<nint, HwndSourceHook> FixtureHooks = new();
    private static bool _fixtureClassRegistered;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint FixtureWindowProc(nint window, int message, nint wParam, nint lParam);
    private static readonly FixtureWindowProc FixtureProcedure = DispatchFixtureMessage;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FixtureClass
    {
        internal uint Style;
        internal FixtureWindowProc Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Brush;
        internal string? MenuName;
        internal string ClassName;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetModuleHandleW(nint name);
    [DllImport("user32.dll", EntryPoint = "RegisterClassW", ExactSpelling = true, SetLastError = true)]
    private static extern ushort RegisterFixtureClass(in FixtureClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowExW(uint extendedStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DefWindowProcW(nint window, int message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadIconW(nint module, nint resource);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint LoadCursorW(nint module, nint resource);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern bool SetWindowTextW(nint window, string title);

    internal static nint CreateFixtureWindow(string title, HwndSourceHook onMessage, int icon = 0)
    {
        nint instance = GetModuleHandleW(0);
        if (!_fixtureClassRegistered)
        {
            var windowClass = new FixtureClass
            {
                Style = 8, // CS_DBLCLKS
                Procedure = FixtureProcedure,
                Instance = instance,
                Icon = LoadIconW(0, 32512),
                Cursor = LoadCursorW(0, 32512),
                Brush = 6, // COLOR_WINDOW + 1
                ClassName = FixtureWindowClass
            };
            if (RegisterFixtureClass(in windowClass) == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            _fixtureClassRegistered = true;
        }

        // A standard USER32 window supports external constant alpha and synchronous window messages.
        const int useDefault = unchecked((int)0x80000000);
        const uint overlappedWindow = 0x00CF0000;
        var window = CreateWindowExW(0, FixtureWindowClass, title, overlappedWindow,
            useDefault, useDefault, 640, 420, 0, 0, instance, 0);
        if (window == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        FixtureHooks.Add(window, onMessage);
        if (icon != 0)
        {
            nint handle = LoadIconW(0, icon);
            const uint setIcon = 0x80;
            _ = SendMessageTimeout(window, setIcon, 0, handle, 0, 100, out _);
            _ = SendMessageTimeout(window, setIcon, 1, handle, 0, 100, out _);
        }
        _ = ShowWindow(window, Normal);
        return window;
    }

    private static nint DispatchFixtureMessage(nint window, int message, nint wParam, nint lParam)
    {
        bool handled = false;
        if (message == 0x0082) FixtureHooks.Remove(window); // WM_NCDESTROY
        if (FixtureHooks.TryGetValue(window, out var hook))
        {
            var result = hook(window, message, wParam, lParam, ref handled);
            if (handled) return result;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }
}
