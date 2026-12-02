using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;

namespace WinWindow;

internal static partial class Native
{
    internal const uint TrayCallback = 0x8000 + 90;
    internal const int TrayActivate = 0x0400, TrayKeyActivate = 0x0401, TrayContextMenu = 0x007B;
    private const uint TrayId = 1;
    private const uint NotifyAdd = 0, NotifyModify = 1, NotifyDelete = 2, NotifySetFocus = 3, NotifySetVersion = 4;
    private const uint NotifyMessage = 1, NotifyIcon = 2, NotifyTip = 4, NotifyInfo = 0x10, NotifyShowTip = 0x80;
    private const uint MenuDisabled = 3, MenuChecked = 8, MenuPopup = 0x10, MenuSeparator = 0x800;
    private const uint MenuRightButton = 2, MenuRightAlign = 8, MenuNoNotify = 0x80, MenuReturnCommand = 0x100;

    internal sealed record TrayMenuItem(string? Label, Action? Command = null, bool Enabled = true, bool Checked = false,
        IReadOnlyList<TrayMenuItem>? Children = null, bool IsDefault = false);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        internal uint Size;
        internal nint Window;
        internal uint Id, Flags, Callback;
        internal nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tooltip;
        internal uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Info;
        internal uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string InfoTitle;
        internal uint InfoFlags;
        internal Guid Guid;
        internal nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        internal uint Size;
        internal nint Window;
        internal uint Id;
        internal Guid Guid;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern bool Shell_NotifyIconW(uint message, in NotifyIconData data);

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(in NotifyIconIdentifier identifier, out Rect rect);

    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint idOrPopup, string? title);
    [DllImport("user32.dll")] private static extern bool SetMenuDefaultItem(nint menu, uint item, bool byPosition);
    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint parameters);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadIconW(nint module, nint resource);
    [DllImport("user32.dll")]
    private static extern nint CreateIconFromResourceEx(byte[] bits, uint size, bool icon, uint version, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private static NotifyIconData TrayData(nint window) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = window,
        Id = TrayId,
        Tooltip = "",
        Info = "",
        InfoTitle = ""
    };

    internal static nint LoadTrayIcon(nint window, Stream stream)
    {
        var dpi = GetDpiForWindow(window);
        int width = dpi == 0 ? GetSystemMetrics(49) : GetSystemMetricsForDpi(49, dpi);
        int height = dpi == 0 ? GetSystemMetrics(50) : GetSystemMetricsForDpi(50, dpi);
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        _ = reader.ReadUInt16();
        if (reader.ReadUInt16() != 1) return 0;
        int count = reader.ReadUInt16();
        int best = int.MaxValue, bestDepth = 0;
        uint offset = 0, length = 0;
        for (int i = 0; i < count; i++)
        {
            int w = reader.ReadByte(), h = reader.ReadByte();
            _ = reader.ReadUInt32();
            int depth = reader.ReadUInt16();
            uint size = reader.ReadUInt32(), start = reader.ReadUInt32();
            if ((long)start + size > stream.Length || size == 0) continue;
            w = w == 0 ? 256 : w;
            h = h == 0 ? 256 : h;
            // Prefer the requested size, then scale down a larger frame before enlarging a smaller one.
            int score = Math.Abs(w - width) + Math.Abs(h - height) + (w < width || h < height ? 512 : 0);
            if (score > best || score == best && depth <= bestDepth) continue;
            best = score;
            bestDepth = depth;
            offset = start;
            length = size;
        }
        if (length == 0) return 0;
        stream.Position = offset;
        byte[] image = reader.ReadBytes((int)length);
        return CreateIconFromResourceEx(image, (uint)image.Length, true, 0x00030000, width, height, 0);
    }

    internal static ImageSource? StockIcon(int resource) => CopyIcon(LoadIconW(0, resource));

    internal static bool AddTrayIcon(nint window, nint icon)
    {
        var data = TrayData(window);
        data.Flags = NotifyMessage | NotifyIcon | NotifyTip | NotifyShowTip;
        data.Callback = TrayCallback;
        data.Icon = icon;
        data.Tooltip = "WinWindow";
        if (!Shell_NotifyIconW(NotifyAdd, in data)) return false;
        data.Version = 4;
        if (Shell_NotifyIconW(NotifySetVersion, in data)) return true;
        _ = Shell_NotifyIconW(NotifyDelete, in data);
        return false;
    }

    internal static void RemoveTrayIcon(nint window) => Shell_NotifyIconW(NotifyDelete, TrayData(window));

    internal static void ShowTrayNotification(nint window, string message, bool warning)
    {
        var data = TrayData(window);
        data.Flags = NotifyInfo;
        data.InfoTitle = "WinWindow";
        data.Info = message.Length < 256 ? message : message[..255];
        data.InfoFlags = warning ? 2u : 1u;
        _ = Shell_NotifyIconW(NotifyModify, in data);
    }

    internal static bool IsTrayCallback(nint lParam) => ((uint)(nuint)lParam >> 16) == TrayId;

    internal static Point TrayMenuPosition(nint window)
    {
        // WM_CONTEXTMENU in a notification callback has no documented coordinate payload.
        var id = new NotifyIconIdentifier { Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), Window = window, Id = TrayId };
        if (Shell_NotifyIconGetRect(in id, out var rect) == 0)
            return new Point { X = (rect.Left + rect.Right) / 2, Y = rect.Top };
        _ = GetCursorPos(out var point);
        return point;
    }

    internal static Action? ShowTrayMenu(nint window, Point point, IReadOnlyList<TrayMenuItem> items)
    {
        var commands = new List<Action?>();
        nint menu = BuildTrayMenu(items, commands);
        if (menu == 0) return null;
        uint selected;
        try
        {
            _ = SetForegroundWindow(window);
            uint alignment = GetSystemMetrics(40) != 0 ? MenuRightAlign : 0;
            selected = TrackPopupMenuEx(menu, MenuRightButton | MenuNoNotify | MenuReturnCommand | alignment,
                point.X, point.Y, window, 0);
            // USER32 requires a posted message after a notification-area menu closes.
            _ = PostMessage(window, 0, 0, 0);
            if (selected == 0) _ = Shell_NotifyIconW(NotifySetFocus, TrayData(window));
        }
        finally { _ = DestroyMenu(menu); }
        return selected != 0 && selected <= commands.Count ? commands[(int)selected - 1] : null;
    }

    private static nint BuildTrayMenu(IReadOnlyList<TrayMenuItem> items, List<Action?> commands)
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return 0;
        foreach (var item in items)
        {
            nint child = 0;
            uint flags = (item.Enabled ? 0u : MenuDisabled) | (item.Checked ? MenuChecked : 0u);
            nuint id = 0;
            if (item.Label == null) flags |= MenuSeparator;
            else if (item.Children is { Count: > 0 } children)
            {
                child = BuildTrayMenu(children, commands);
                if (child == 0) { _ = DestroyMenu(menu); return 0; }
                id = (nuint)child;
                flags |= MenuPopup;
            }
            else
            {
                commands.Add(item.Enabled ? item.Command : null);
                id = (nuint)commands.Count;
            }
            if (!AppendMenuW(menu, flags, id, item.Label?.Replace("&", "&&", StringComparison.Ordinal)))
            {
                if (child != 0) _ = DestroyMenu(child);
                _ = DestroyMenu(menu);
                return 0;
            }
            if (item.IsDefault) _ = SetMenuDefaultItem(menu, (uint)id, false);
        }
        return menu;
    }
}
