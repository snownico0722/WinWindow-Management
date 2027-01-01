using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using NeatWin.Core;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;

namespace WinWindow;

internal static class SmokeTests
{
    private static StreamWriter? _results;
    private static void Report(string message) => _results!.WriteLine(message);
    private static void Assert(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + name);
        Report("PASS: " + name);
    }
    private static async Task WaitAsync(string name, Func<bool> condition, int milliseconds = 3000)
    {
        Report("CHECK: " + name);
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > milliseconds) throw new TimeoutException(name);
            await Task.Delay(25);
        }
    }
    private static Process Start(params string[] args) => StartExecutable(
        Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前可执行文件路径。"), args);

    private static Process StartExecutable(string executable, string[] args)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("无法启动测试进程。");
    }
    private static async Task<(Process Process, nint Hwnd)> FixtureAsync(string directory, bool reject, string? stall = null, bool activity = false, bool twins = false, string? executable = null)
    {
        string file = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".hwnd");
        var args = new List<string> { "--fixture", file };
        if (reject) args.Add("reject");
        if (activity) args.Add("activity");
        if (twins) args.Add("twins");
        if (stall is not null) { args.Add("stall"); args.Add(stall); }
        args.Add(App.FixtureControllerArgument);
        args.Add(Environment.ProcessId.ToString());
        var process = executable is null ? Start(args.ToArray()) : StartExecutable(executable, args.ToArray());
        for (int i = 0; i < 100; i++)
        {
            if (File.Exists(file) && long.TryParse(await File.ReadAllTextAsync(file), out long hwnd)) return (process, (nint)hwnd);
            if (process.HasExited) throw new InvalidOperationException("测试窗口提前退出。");
            await Task.Delay(100);
        }
        process.Kill(true); process.Dispose(); throw new TimeoutException("测试窗口没有就绪。");
    }
    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
    }
    private static void CheckSnapshotHistoryWindow(NeatWin.Core.LayoutRunObservation decision, NeatWin.Core.SurfaceEvent surface)
    {
        long tick = Environment.TickCount64;
        using var history = new DesktopSnapshotHistory(() => Volatile.Read(ref tick));
        history.SetEnabled(true, 0, () => new HashSet<nint>());
        var gesture = new NeatWin.Core.GestureEvent(1, 7, "start", tick, null, null, 96, false);
        void Observe()
        {
            history.Observe(decision with { RequestId = tick.ToString() });
            history.ObserveGesture("lookback-boundary", gesture with { Tick = tick });
            history.ObserveSurface(surface with { Tick = tick });
        }

        Observe();
        var startup = history.BeginCapture();
        history.EndCapture(startup);
        Assert(startup.EarliestTick == startup.Tick, "recently enabled history reports only the available interval");
        Interlocked.Increment(ref tick);
        Observe();
        Interlocked.Add(ref tick, 300_000);
        var full = history.BeginCapture();
        history.EndCapture(full);
        Assert(full.EarliestTick == full.Tick - 300_000 &&
            full.PastDecisions is [var plan] && plan.Tick == full.EarliestTick &&
            full.PastGestures is [var drag] && drag.Event.Tick == full.EarliestTick &&
            full.PastSurfaces is [var card] && card.Tick == full.EarliestTick,
            "snapshot retains decisions, drag gestures and local surface changes at five minutes and expires older events");

        for (int i = 0; i < DesktopSnapshotHistory.MaxPastSurfaceEvents; i++)
            history.ObserveSurface(surface with { Tick = tick });
        var crowded = history.BeginCapture();
        history.EndCapture(crowded);
        Assert(crowded.SurfaceDroppedThrough == full.EarliestTick &&
            crowded.PastSurfaces.Length == DesktopSnapshotHistory.MaxPastSurfaceEvents,
            "snapshot reports the missing part of surface history when the rolling buffer fills");
    }

    private static async Task CheckTitleRestoreAsync(NeatWin.Windows.WindowManager windows, NeatWin.Core.WindowSnapshot fixture)
    {
        var full = fixture.VisualRect with { Y = fixture.WorkArea.Y, Height = fixture.WorkArea.Height };
        var move = new TidyMove(fixture, full);
        using var input = new NeatWin.App.AutoTidyManager();
        bool held = false;
        using var restore = new NeatWin.App.ReversibleVerticalFillManager(input, _ => false, () => held);
        windows.ApplyLayout(new([move], [], []));
        bool At(RectI rect) => windows.Capture().Any(w => w.Handle == fixture.Handle && WindowStateRules.Near(w.VisualRect, rect));
        await WaitAsync("native restore fixture fills the work area", () => At(full));
        Native.SetForegroundWindow(fixture.Handle);
        await WaitAsync("title restore fixture has real foreground", () => Native.GetForegroundWindow() == fixture.Handle);
        restore.Track([move], true, "fill");
        var title = new PointI(full.Left + full.Width / 2, full.Top + (int)Math.Round(15 * fixture.Dpi / 96d));
        var press = new PointerObservation("left-down", fixture.Handle, fixture.ProcessId, fixture.Handle, fixture.Handle,
            title, null, Environment.TickCount64);
        // 只模拟按键和手势采样。焦点、标题命中、外框变化、异步提交和结果复核均走真实 Windows。
        held = true;
        await restore.PointerChangedAsync(press);
        Assert(At(full), "holding the title alone does not restore");
        await restore.PointerChangedAsync(press with { Kind = "left-up" });
        async Task MoveTo(RectI rect)
        {
            var before = windows.Capture().Single(w => w.Handle == fixture.Handle);
            windows.Apply([new(before, rect)]);
            await WaitAsync("fixture follows simulated drag " + rect, () => At(rect));
        }
        ManualWindowGesture Drag(RectI from, RectI to, PointI grip, bool released)
        {
            long now = Environment.TickCount64;
            var cursor = new PointI(grip.X + to.X - from.X, grip.Y + to.Y - from.Y);
            return new(fixture.Handle, from, to, fixture.WorkArea, ManualGestureKind.Move,
                [new(grip, 0), new(cursor, 100)], 100, 0, released ? now : null) { ProcessId = fixture.ProcessId };
        }

        var unarmed = full with { Y = full.Y + 46 };
        await MoveTo(unarmed);
        held = false;
        Assert(restore.Complete(Drag(full, unarmed, title, true)) == null && At(unarmed),
            "a released title click cannot authorize a later unrelated movement");
        await MoveTo(full);
        restore.Track([move], true, "fill");
        held = true;
        await restore.PointerChangedAsync(press with { Tick = Environment.TickCount64 - 100 });
        var side = full with { X = full.X + 28, Y = full.Y + 4 };
        await MoveTo(side);
        held = false;
        Assert(restore.Complete(Drag(full, side, title, true)) == null && At(side), "horizontal move keeps full height");
        var wider = side with { Width = side.Width + 36 };
        var resize = new TidyMove(windows.Capture().Single(w => w.Handle == fixture.Handle), wider);
        windows.Apply([resize]);
        restore.Track([resize], true, "width");
        await WaitAsync("filled window gets a new width", () => At(wider));

        var down = wider with { Y = wider.Y + 64 };
        var body = title with { Y = wider.Top + wider.Height / 2 };
        await restore.PointerChangedAsync(press with { Point = body, Tick = Environment.TickCount64 - 100 });
        Assert(restore.Complete(Drag(wider, wider, body, true)) == null && At(wider), "client click leaves window filled");
        foreach (bool duringMove in new[] { true, false })
        {
            if (!duringMove)
            {
                var before = windows.Capture().Single(w => w.Handle == fixture.Handle);
                wider = wider with { Y = full.Y };
                await MoveTo(wider);
                restore.Track([new(before, wider)], true);
            }
            held = true;
            await restore.PointerChangedAsync(press with { Tick = Environment.TickCount64 - 100 });
            await MoveTo(down);
            var expected = down with { Height = fixture.VisualRect.Height };
            if (duringMove)
            {
                restore.Progress(Drag(wider, down, title, false));
                await WaitAsync("restore during native movement preserves position and new width", () => At(expected));
            }
            held = false;
            var result = restore.Complete(Drag(wider, duringMove ? expected : down, title, true));
            Assert(result?.Target == expected && result?.Cause == (duringMove ? "fill" : null),
                "a downward move restores only height, including fast release");
            await WaitAsync("downward move restored", () => At(expected));
            Assert(restore.Detached(windows.Capture(), Environment.TickCount64)?.Contains(fixture.Handle) == true,
                "a verified detached window resists immediate refill");
        }
        // 目标进程可以收到异步请求却在 WM_WINDOWPOSCHANGING 拒绝改高。仍全高不是已恢复。
        await MoveTo(fixture.VisualRect);
        restore.Clear();
        windows.ApplyLayout(new([move], [], []));
        await WaitAsync("fixture fills again for rejected restore", () => At(full));
        restore.Track([move], true, "fill");
        int RejectionControl(int command)
        {
            var sent = NeatWin.Windows.NativeMethods.SendMessageTimeout(fixture.Handle, App.RejectFixtureSizeMessage,
                command, 0, NeatWin.Windows.NativeMethods.SmtoAbortIfHung, 250, out var count);
            if (sent == 0) throw new TimeoutException("fixture size rejection control");
            return (int)count;
        }
        RejectionControl(1);
        var firstDrop = full with { Y = full.Y + (int)Math.Ceiling(64 * fixture.Dpi / 96d) };
        held = true;
        await restore.PointerChangedAsync(press with { Tick = Environment.TickCount64 - 100 });
        await MoveTo(firstDrop);
        int beforeReject = RejectionControl(2);
        held = false;
        var rejected = restore.Complete(Drag(full, firstDrop, title, true));
        Assert(rejected.HasValue && !rejected.Value.Confirmed, "accepted async request is not a confirmed restore");
        await WaitAsync("target really rejected the size request", () => RejectionControl(2) > beforeReject && At(firstDrop));
        Assert(restore.Detached(windows.Capture(), Environment.TickCount64)?.Contains(fixture.Handle) != true,
            "a rejected resize cannot hold a detached height");
        RejectionControl(0);
        var secondGrip = title with { Y = title.Y + firstDrop.Y - full.Y };
        var secondDrop = firstDrop with { Y = firstDrop.Y + (int)Math.Ceiling(32 * fixture.Dpi / 96d) };
        held = true;
        await restore.PointerChangedAsync(press with { Point = secondGrip, Tick = Environment.TickCount64 - 100 });
        await MoveTo(secondDrop);
        held = false;
        var retried = restore.Complete(Drag(firstDrop, secondDrop, secondGrip, true));
        Assert(retried?.Cause == "fill" && retried?.Target.Height == fixture.VisualRect.Height,
            "another deliberate drag retains the original height even after moving away from the top");
        await WaitAsync("retry restores the original height", () => At(secondDrop with { Height = fixture.VisualRect.Height }));
        Assert(restore.Detached(windows.Capture(), Environment.TickCount64)?.Contains(fixture.Handle) == true,
            "height protection starts only with observed geometry");
        windows.ApplyLayout(new([new(windows.Capture().Single(w => w.Handle == fixture.Handle), fixture.VisualRect)], [], []));
        await WaitAsync("title restore fixture returns to its original bounds", () => At(fixture.VisualRect));
    }

    private static async Task CheckNativeGeometryBatchAsync(NeatWin.Windows.WindowManager windows,
        nint first, nint second, string output, List<Process> processes)
    {
        static RectI Shift(NeatWin.Core.WindowSnapshot source) =>
            source.VisualRect with { X = source.VisualRect.X + (source.VisualRect.X > source.WorkArea.X + 48 ? -40 : 40) };
        bool Reached(TidyMove move) => windows.Capture().Any(w => w.Handle == move.Window.Handle &&
            WindowStateRules.Near(w.VisualRect, move.TargetVisualRect));

        var before = windows.Capture();
        var sources = new[] { before.Single(w => w.Handle == first), before.Single(w => w.Handle == second) };
        var moves = sources.Select(w => new TidyMove(w, Shift(w))).ToArray();
        var batch = new IntentLayoutPlan(moves, [], []);
        // 整组都是真实的跨进程窗口；只固定预测器返回值，不移动系统指针或激活测试窗口。
        bool checkedTarget = false;
        var deferred = windows.ApplyLayout(batch, null, gestureWindow: second, deferForPointer: (live, proposed) =>
        {
            checkedTarget = live.Any(w => w.Handle == second && w.ProcessId == sources[1].ProcessId &&
                w.VisualRect == sources[1].VisualRect) && proposed.Moves.Contains(moves[1]);
            return checkedTarget;
        });
        Assert(checkedTarget && deferred.Interrupted && deferred.Plan.Moves.Count == 0 &&
            deferred.FirstGeometrySubmittedTick == null && deferred.GestureWindowSubmittedTick == null &&
            sources.All(w => Reached(new(w, w.VisualRect))),
            "a predicted click on one native fixture defers both moves before submission");
        var applied = windows.ApplyLayout(batch, null, gestureWindow: second, deferForPointer: (_, _) => false);
        Assert(applied is { Failures.Count: 0, Plan.Moves.Count: 2, Notes.Length: 0 } &&
            applied.FirstGeometrySubmittedTick is long submitted && applied.GestureWindowSubmittedTick == submitted,
            "responsive cross-process geometry batch succeeds without individual retries");
        await WaitAsync("both responsive fixtures reach their batch geometry targets", () => moves.All(Reached));
        var after = windows.Capture();
        var handles = new[] { first, second };
        Assert(before.Where(w => handles.Contains(w.Handle)).Select(w => (w.Handle, w.IsTopmost, w.IsForeground))
            .SequenceEqual(after.Where(w => handles.Contains(w.Handle)).Select(w => (w.Handle, w.IsTopmost, w.IsForeground))),
            "geometry batch preserves fixture activation and stacking");
        var undo = windows.ApplyLayout(LayoutUndoPlanner.Create(applied.Plan, after));
        Assert(undo is { Failures.Count: 0, Plan.Moves.Count: 2 }, "native batch geometry can be undone");
        await WaitAsync("batch undo restores both fixtures", () => sources.All(w => Reached(new(w, w.VisualRect))));

        // 主窗不在提交列表里。用真实 HWND 验证过期接缝不能漏过原生提交前的最后一次检查。
        var stale = new ManualWindowGesture(first, sources[0].VisualRect, Shift(sources[0]), sources[0].WorkArea,
            ManualGestureKind.Resize, [], 100, 0) { ProcessId = sources[0].ProcessId };
        var divider = new IntentLayoutPlan([moves[1]], [], []) { IsDividerGesture = true };
        var skipped = windows.ApplyLayout(divider, null, new TaskLayoutContext(RecentGesture: stale));
        Assert(skipped.Interrupted && skipped.Plan.Moves.Count == 0 && Reached(new(sources[1], sources[1].VisualRect)),
            "stale divider release cannot move the untouched native peer");

        string gate = "WinWindow-layout-stall-" + Guid.NewGuid().ToString("N");
        using var entered = new EventWaitHandle(false, EventResetMode.ManualReset, gate + ".entered");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, gate + ".release");
        var stalled = await FixtureAsync(output, false, stall: gate);
        processes.Add(stalled.Process);
        var desk = windows.Capture();
        var responsive = desk.Single(w => w.Handle == first);
        var blocked = desk.Single(w => w.Handle == stalled.Hwnd);
        var responsiveMove = new TidyMove(responsive, Shift(responsive));
        var blockedMove = new TidyMove(blocked, Shift(blocked));
        Assert(Native.PostMessage(stalled.Hwnd, App.StallFixtureMessage, 0, 0), "post stall to one fixture's window thread");
        var watchdog = Task.Run(() => { if (!release.WaitOne(3_000)) release.Set(); });
        try
        {
            await WaitAsync("stalled fixture has stopped processing window messages", () => entered.WaitOne(0));
            var fallback = windows.ApplyLayout(new([responsiveMove, blockedMove], [], []), null, gestureWindow: first);
            Assert(!release.WaitOne(0) && fallback.FirstGeometrySubmittedTick.HasValue &&
                fallback.GestureWindowSubmittedTick.HasValue && fallback.Failures.All(f => f.Move.Window.Handle != first),
                "a recently blocked window cannot delay its responsive geometry partner");
            await WaitAsync("responsive async geometry finishes while its partner remains blocked",
                () => Reached(responsiveMove), 1_500);
            Assert(!release.WaitOne(0), "responsive fallback finishes before the blocked window resumes");
        }
        finally
        {
            release.Set();
            await watchdog;
            Stop(stalled.Process);
            await stalled.Process.WaitForExitAsync();
        }
        windows.ApplyLayout(new([new(windows.Capture().Single(w => w.Handle == first), responsive.VisualRect)], [], []));
        await WaitAsync("restore the responsive fixture after the fallback test", () => Reached(new(responsive, responsive.VisualRect)));
    }

    public static async Task<int> RunAsync(string output)
    {
        output = Path.GetFullPath(output); Directory.CreateDirectory(output);
        using var report = new StreamWriter(Path.Combine(output, "smoke-tests.txt")) { AutoFlush = true };
        _results = report;
        string data = Path.Combine(output, "isolated-state-" + Guid.NewGuid().ToString("N"));
        var processes = new List<Process>();
        WindowManager? manager = null; MainWindow? shell = null;
        int exit = 0;
        try
        {
            Assert(Native.ToAlpha(0) == 0 && Native.ToAlpha(100) == 255 && Enumerable.Range(0, 101).All(x => Native.ToPercent(Native.ToAlpha(x)) == x), "opacity accepts zero and round-trips 0–100");
            Assert(!OwnWindowPolicy.Topmost(false, false, true, false) && OwnWindowPolicy.Topmost(false, false, true, true) && OwnWindowPolicy.Topmost(false, true, false, false), "manual, focus and compact topmost are independent");
            Assert(!OwnWindowPolicy.Enforce(false, false, true, false, true) && !OwnWindowPolicy.Enforce(true, true, true, false, true) && !OwnWindowPolicy.Enforce(true, false, false, false, true), "hidden, minimized and focus-only windows never enforce absolute topmost");
            Assert(DesktopIntegration.ParseHotkey("Win+Ctrl+Shift+R") == (14u, 82u) && DesktopIntegration.ParseHotkey("") == (0u, 0u), "hotkey parsing and disabled bindings");
            if (string.IsNullOrEmpty(typeof(App).Assembly.Location))
            {
                CheckNativeResource("x86", Machine.I386);
                CheckNativeResource("x64", Machine.Amd64);
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
                    await CheckPackagedMediaSessionsAsync();
            }
            await CheckCrossVersionLaunchGuardAsync(output);
            await CheckHeadlessReplayAsync(output);
            CheckSmartArrangeScenarios();
            Assert(StateStore.RequestAdministratorOnLaunch(data), "new installations request administrator startup by default");
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "settings.json"), "{\"CloseToTray\":true,\"Hotkeys\":{\"recover\":\"Ctrl+Alt+Shift+F8\",\"opacityUp\":\"Ctrl+Alt+Shift+F12\"}}");
            Assert(StateStore.RequestAdministratorOnLaunch(data), "settings from earlier builds default to administrator startup");
            var store = new StateStore(data);
            Assert(store.Preferences.Width == 600, "new and missing saved widths default to 600 DIP");
            Assert(store.Preferences.ShowTitleToolbars, "old configurations default to showing the existing quick toolbars");
            Assert(!store.Preferences.Hotkeys.ContainsKey("recover") && store.Preferences.Hotkeys["undoLayout"] == "" &&
                store.Preferences.Hotkeys["opacityUp"] == "Ctrl+Alt+Shift+F12",
                "legacy restore hotkey is retired without reassigning it or changing other customized shortcuts");
            store.Preferences.Width = 500; // A saved pre-redesign window must expand to the new minimum.
            store.Preferences.Language = "zh-CN";
            store.Preferences.Rules.Add(new() { Title = "roundtrip", Opacity = 0, ClickThrough = true }); store.SavePreferences();
            Assert(new StateStore(data).Preferences.Rules.Single().Opacity == 0, "settings preserve zero opacity");
            store.Preferences.Rules.Clear(); store.SavePreferences();
            var twins = await FixtureAsync(output, false, twins: true);
            processes.Add(twins.Process);
            await CheckDuplicateRulesAsync(twins.Hwnd, data);
            var normal = await FixtureAsync(output, false); processes.Add(normal.Process);
            manager = new WindowManager(store);
            var item = manager.SelectTarget(normal.Hwnd);
            long originalStyle = Native.Style(item.Hwnd); bool originalPin = Native.IsTopmost(item.Hwnd);
            Assert(item.Identity is not null && !Native.Matches(item.Identity with { ProcessStarted = item.Identity.ProcessStarted + 1 }), "recovery rejects a different process lifetime");
            var layoutWindows = new NeatWin.Windows.WindowManager();
            var source = layoutWindows.Capture().Single(w => w.Handle == item.Hwnd);
            Assert(source.IsManageable, "layout sees the normal fixture");
            CheckActivityRecording(source, data);
            var target = source.VisualRect with { X = source.VisualRect.X + (source.VisualRect.X > source.WorkArea.X + 40 ? -32 : 32) };
            var stale = layoutWindows.ApplyLayout(new([new(source, target)], [], []),
                automaticForeground: (nint)(-1), gestureWindow: source.Handle);
            Assert(stale.Interrupted && stale.Plan.Moves.Count == 0 &&
                stale.FirstGeometrySubmittedTick == null && stale.GestureWindowSubmittedTick == null &&
                layoutWindows.Capture().Single(w => w.Handle == source.Handle).VisualRect == source.VisualRect,
                "a departed foreground leaves the native window in place and produces no submission timestamp");
            Assert(NeatWin.Windows.NativeWindowActivity.IsShellForeground(NeatWin.Windows.NativeMethods.GetShellWindow()),
                "the desktop is an automation boundary, including a session without a shell window");
            long releaseTick = Environment.TickCount64;
            var applied = layoutWindows.ApplyLayout(new([new(source, target)], [], []),
                automaticForeground: null, gestureWindow: normal.Hwnd);
            long returnedTick = Environment.TickCount64;
            Assert(applied.Plan.Moves.Count == 1 && applied.Failures.Count == 0 &&
                applied.GestureWindowSubmittedTick is long submitted && submitted >= releaseTick && submitted <= returnedTick &&
                applied.FirstGeometrySubmittedTick == submitted, "the native fixture move records the target's successful submission");
            bool Reached(NeatWin.Core.RectI rect) => layoutWindows.Capture().Any(w => w.Handle == item.Hwnd &&
                w.ProcessId == (uint)normal.Process.Id && NeatWin.Core.WindowStateRules.Near(w.VisualRect, rect));
            await WaitAsync("fixture reaches layout target", () => Reached(target));
            Report($"Native fixture timing: synthetic release to target submission {applied.GestureWindowSubmittedTick - releaseTick} ms");
            var undo = NeatWin.Core.LayoutUndoPlanner.Create(applied.Plan, layoutWindows.Capture());
            var restored = layoutWindows.ApplyLayout(undo, automaticForeground: null, gestureWindow: twins.Hwnd);
            Assert(restored.Plan.Moves.Count == 1 && restored.Failures.Count == 0 && restored.FirstGeometrySubmittedTick.HasValue &&
                restored.GestureWindowSubmittedTick == null, "undoing the native move cannot count as submission for another fixture");
            await WaitAsync("layout undo restores fixture geometry", () => Reached(source.VisualRect));
            await CheckNativeGeometryBatchAsync(layoutWindows, normal.Hwnd, twins.Hwnd, output, processes);
            await CheckTitleRestoreAsync(layoutWindows, layoutWindows.Capture().Single(w => w.Handle == normal.Hwnd));
            Stop(twins.Process);
            await twins.Process.WaitForExitAsync();
            await manager.SetPinAsync(item, true);
            Assert(store.Preferences.Rules.Single().Pinned, "pinning automatically persists a rule");
            Native.SetTopmost(item.Hwnd, false);
            await manager.ReinforcePinnedAsync();
            Assert(Native.IsTopmost(item.Hwnd), "restore a managed pin after TOPMOST is lost");
            Assert(!layoutWindows.Capture().Single(w => w.Handle == item.Hwnd).IsManageable, "layout protects a WinWindow-pinned target");
            Assert(Native.IsTopmost(item.Hwnd), "native topmost is actually applied");
            await manager.SetOpacityAsync(item, 0);
            Assert(Native.GetLayeredWindowAttributes(item.Hwnd, out _, out byte alpha, out _) && alpha == 0, "native opacity really reaches zero");
            Assert(layoutWindows.Capture().All(w => w.Handle != item.Hwnd), "a fully transparent window does not obstruct layout");
            await manager.SetClickThroughAsync(item, true);
            Assert((Native.Style(item.Hwnd) & Native.Transparent) != 0, "native click-through is applied");
            Assert(store.Preferences.Rules.Single().ClickThrough && store.Preferences.Rules.Single().Opacity == 0,
                "remembered styles include zero opacity and click-through");
            Assert(store.ReadRecovery().Count == 1, "restorable snapshot is durable before mutations");
            CheckLockedState(data, store.ReadRecovery().Single());
            await manager.ReleaseAsync(item);
            Assert(Native.IsTopmost(item.Hwnd) == originalPin && (Native.Style(item.Hwnd) & (Native.Layered | Native.Transparent)) == (originalStyle & (Native.Layered | Native.Transparent)), "release restores original style bits and pin state");
            Native.ShowWindowAsync(item.Hwnd, Native.Maximized); await Task.Delay(250);
            var before = Native.GetPlacement(item.Hwnd);
            await manager.ParkAsync(item);
            Assert(Native.IsIconic(item.Hwnd) && item.IsParked, "force minimize produces a real iconic window");
            await manager.RestoreParkingAsync(item, false);
            Assert(Native.IsWindowVisible(item.Hwnd) && !Native.IsIconic(item.Hwnd) && Native.GetPlacement(item.Hwnd).ShowCmd == before.ShowCmd, "restore preserves pre-minimize maximized state");
            await manager.ParkAsync(item);
            Native.ShowWindowAsync(item.Hwnd, Native.Restore);
            await WaitAsync("externally parked window is usable again", () => Native.HasReachableFrame(item.Hwnd));
            Assert(item.IsParked, "the recovery record still exists before refresh");
            await manager.RefreshAsync();
            Assert(!item.IsParked, "refresh retires the old location after an external wake");
            await manager.ReleaseAsync(item);
            var rejected = await FixtureAsync(output, true); processes.Add(rejected.Process);
            var stubborn = manager.SelectTarget(rejected.Hwnd);
            bool rejectedOpacity = false;
            try { await manager.SetOpacityAsync(stubborn, 0); }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException) { rejectedOpacity = true; }
            Assert(rejectedOpacity && stubborn.Opacity == 100 && (Native.Style(stubborn.Hwnd) & Native.Layered) == 0, "WPF opacity veto is reported without claiming success");
            await manager.ReleaseAsync(stubborn);
            Assert(stubborn.Original is null, "an unchanged unsupported window does not block release");
            // User32 may minimize a real WPF HWND even when the fixture tries to restore itself.
            // Withhold both minimize requests to exercise the real hide and restore paths deterministically.
            var minimizeAttempts = new List<string>(2);
            await manager.ParkAsync(stubborn, forceMinimize: _ => minimizeAttempts.Add("force"),
                minimizeWithoutActivation: (_, _) => minimizeAttempts.Add("placement"));
            Assert(minimizeAttempts.SequenceEqual(new[] { "force", "placement" }), "both minimize requests are tried before hiding");
            Assert(!Native.IsWindowVisible(stubborn.Hwnd) && !Native.IsIconic(stubborn.Hwnd) &&
                stubborn.IsHidden && stubborn.IsParked, "refused minimization falls back to hidden");
            await manager.RestoreParkingAsync(stubborn, false);
            Assert(Native.IsWindowVisible(stubborn.Hwnd) && !Native.IsIconic(stubborn.Hwnd) &&
                !stubborn.IsHidden && !stubborn.IsParked, "hidden fallback can be restored");
            await manager.ReleaseAsync(stubborn);
            await CheckLateCollapseRecoveryAsync(output, processes);
            await manager.SetOpacityAsync(item, 0);
            var recovered = new WindowManager(store);
            await recovered.RecoverPreviousSessionAsync();
            await WaitAsync("startup recovery", () => store.ReadRecovery().Count == 0);
            Assert((Native.Style(item.Hwnd) & Native.Layered) == (originalStyle & Native.Layered), "startup recovery restores a surviving invisible window");
            Assert(store.Preferences.Rules.Single().Opacity == 0, "crash recovery preserves the saved opacity rule");
            await recovered.RefreshAsync();
            await WaitAsync("reapply saved opacity after crash recovery", () =>
                Native.GetLayeredWindowAttributes(item.Hwnd, out _, out byte opacity, out _) && opacity == 0 &&
                !recovered.Items.Single(x => x.Hwnd == item.Hwnd).IsBusy);
            await recovered.ShutdownAsync();
            await manager.ReleaseAsync(item);
            manager.SetRemembered(item, false);
            Native.ShowWindowAsync(item.Hwnd, Native.Normal);
            shell = new MainWindow(store, true); Application.Current.MainWindow = shell;
            Assert(shell.Width == 600 && shell.MinWidth == 600, "a saved 500 DIP workbench opens at the new 600 DIP minimum");
            shell.Show(); await shell.InitializeAsync(); await Task.Delay(150);
            shell.ShowShell();
            await WaitAsync("foreground before toggling the workbench", () => Native.GetForegroundWindow() == new WindowInteropHelper(shell).Handle);
            await shell.OnDesktopActionAsync("togglePanel");
            Assert(!shell.IsVisible, "the workbench shortcut hides the foreground workbench");
            await shell.OnDesktopActionAsync("togglePanel");
            Assert(shell.IsVisible, "the same shortcut shows the hidden workbench");
            var languages = ((Panel)shell.FindName("LanguageChoices")).Children.OfType<RadioButton>().ToArray();
            void SelectLanguage(string tag)
            {
                var radio = languages.Single(button => (string)button.Tag == tag);
                radio.IsChecked = true;
                radio.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            var arrange = (Button)shell.FindName("ArrangeButton");
            SelectLanguage("en");
            await WaitAsync("English applies to the visible workbench", () => Equals(arrange.Content, "Arrange"));
            Assert(NeatWin.App.LayoutStrings.LayoutText.Get("NothingToUndo") == "No arrangement to undo.",
                "the layout worker uses the workbench language");
            store.SavePreferences();
            Assert(new StateStore(data).Preferences.Language == "en", "the display language survives a restart");
            SelectLanguage("zh-CN");
            await WaitAsync("Chinese applies without restarting", () => Equals(arrange.Content, "整理桌面"));
            // GitHub's interactive runner can open its own windows between executable tests.
            // Scope this two-window scenario on both the UI and layout worker, using the real fixture HWNDs.
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
                NeatWin.Windows.WindowManager.CaptureFilterForTests = hwnd => hwnd == item.Hwnd || hwnd == stubborn.Hwnd;
            try { await CheckArrangeButtonAsync(shell, layoutWindows, item.Hwnd, stubborn.Hwnd); }
            finally { NeatWin.Windows.WindowManager.CaptureFilterForTests = null; }
            await shell.Manager.RefreshAsync();
            var chosen = shell.Manager.Items.First(x => x.Hwnd == item.Hwnd);
            var game = await FixtureAsync(output, false, activity: true);
            processes.Add(game.Process);
            using (var desktop = new DesktopIntegration(shell, shell.Manager))
            {
                await shell.AddTargetAsync(game.Hwnd, pin: false);
                var gameItem = shell.Manager.Items.Single(w => w.Hwnd == game.Hwnd);
                Assert(gameItem.IsManaged && !Native.IsTopmost(game.Hwnd), "adding a background target does not pin it");
                var workbench = new WindowInteropHelper(shell).Handle;
                try
                {
                    await WaitAsync("fixture pauses after the workbench takes foreground", () =>
                    {
                        if (Native.GetForegroundWindow() != workbench)
                        {
                            shell.ShowShell();
                            return false;
                        }
                        return Native.Title(game.Hwnd).StartsWith("activity:paused:unfocused:");
                    }, 5000);
                }
                catch (TimeoutException ex)
                {
                    throw new TimeoutException(
                        $"Foreground handoff did not settle. Foreground={Native.GetForegroundWindow()}, workbench={workbench}, fixture={game.Hwnd}, state={Native.Title(game.Hwnd)}.", ex);
                }
                var gameRow = await FindRowAsync(shell, gameItem);
                Assert(!store.Preferences.EnhancedBackgroundKeep && !store.Preferences.LockBackgroundCursorPos,
                    "enhanced injection and cursor coordinate lock are off by default");
                bool nativeKeep = Native.HasNoFocusLossSupport();
                var keepRunning = (ToggleButton)gameRow.FindName("BackgroundToggle");
                keepRunning.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitAsync("default gentle toggle resumes a background fixture without injection", () =>
                    gameItem.BackgroundEnabled && !gameItem.IsBusy &&
                    Native.Title(game.Hwnd).StartsWith("activity:running:unfocused:"), 5000);
                var kept = gameItem.Identity!;
                bool Guard(long started) => shell.Manager.KeepsRunning(kept.Hwnd, (uint)kept.ProcessId, started, kept.ClassName);
                Assert(Guard(kept.ProcessStarted) && !Guard(kept.ProcessStarted + 1) &&
                    !shell.Manager.KeepsRunning(kept.Hwnd, (uint)kept.ProcessId, kept.ProcessStarted, kept.ClassName + "Other"),
                    "automatic close protection matches the exact kept window lifetime");
                Assert(!Native.IsNoFocusLossInjected(game.Hwnd) && !Native.HasLoadedNoFocusLossModule(game.Process.Id),
                    "default background keep does not inject native hooks");

                var peer = await FixtureAsync(output, false);
                processes.Add(peer.Process);
                await shell.AddTargetAsync(peer.Hwnd, pin: false);
                var peerItem = shell.Manager.Items.Single(w => w.Hwnd == peer.Hwnd);
                await shell.Manager.SetBackgroundEnabledAsync(peerItem, true, updateRule: false);
                var enhancedBox = (CheckBox)shell.FindName("EnhancedBackgroundBox");
                var lockCursorBox = (CheckBox)shell.FindName("LockCursorPosBox");
                Assert(!lockCursorBox.IsEnabled, "cursor coordinate lock requires enhanced injection");
                enhancedBox.IsChecked = true;
                enhancedBox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert(lockCursorBox.IsEnabled, "enabling enhanced injection unlocks the cursor lock option");
                await WaitAsync("enabling enhanced injection upgrades the active background target", () =>
                    gameItem.BackgroundEnabled && !gameItem.IsBusy &&
                    Native.Title(game.Hwnd).StartsWith(nativeKeep ? "activity:running:focused:" : "activity:running:"), 5000);
                if (nativeKeep)
                    Assert(Native.IsNoFocusLossInjected(game.Hwnd) && Native.HasLoadedNoFocusLossModule(game.Process.Id),
                        "native NoFocusLoss library is loaded when enhanced injection is enabled");
                if (nativeKeep)
                    await WaitAsync("the global switch also updates the second opted-in game", () =>
                        Native.IsNoFocusLossInjected(peer.Hwnd) && !peerItem.IsBusy, 5000);
                Assert(!Native.IsNoFocusLossInjected(normal.Hwnd), "a managed window with keep-active off is unaffected");
                lockCursorBox.IsChecked = true;
                lockCursorBox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitAsync("cursor coordinate lock applies live", () => !gameItem.IsBusy, 5000);

                Native.SetForegroundWindow(game.Hwnd);
                await WaitAsync("fixture becomes foreground", () => Native.GetForegroundWindow() == game.Hwnd);
                shell.ShowShell();
                await WaitAsync("foreground returns to workbench", () => Native.GetForegroundWindow() == new WindowInteropHelper(shell).Handle);
                await Task.Delay(150);
                var title = Native.Title(game.Hwnd);
                await WaitAsync("background fixture heartbeat advances after switching away",
                    () => Native.Title(game.Hwnd).StartsWith(nativeKeep ? "activity:running:focused:" : "activity:running:") &&
                        Native.Title(game.Hwnd) != title);
                Assert(Native.GetForegroundWindow() != game.Hwnd && !Native.IsTopmost(game.Hwnd), "background keep leaves keyboard focus and z-order alone");

                enhancedBox.IsChecked = false;
                enhancedBox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitAsync("disabling enhanced mode unloads hooks and keeps the default activation notice", () =>
                    gameItem.BackgroundEnabled && !gameItem.IsBusy &&
                    Native.Title(game.Hwnd).StartsWith("activity:running:unfocused:"), 5000);
                Assert(!Native.HasLoadedNoFocusLossModule(game.Process.Id), "switching to default mode unloads the library");
                await WaitAsync("turning global enhancement off returns both games to gentle mode", () =>
                    peerItem.BackgroundEnabled && !peerItem.IsBusy && !Native.HasLoadedNoFocusLossModule(peer.Process.Id), 5000);
                await shell.Manager.RemoveAsync(peerItem);
                Stop(peer.Process); await peer.Process.WaitForExitAsync();
                enhancedBox.IsChecked = true;
                enhancedBox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitAsync("enhanced mode can be reapplied", () => !gameItem.IsBusy &&
                    (!nativeKeep || Native.Title(game.Hwnd).StartsWith("activity:running:focused:")), 5000);

                // Adding and removing the peer can recycle the original WPF row.
                gameRow = await FindRowAsync(shell, gameItem);
                keepRunning = (ToggleButton)gameRow.FindName("BackgroundToggle");
                var muteToggle = (ToggleButton)gameRow.FindName("MuteButton");
                muteToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitAsync("row mute button toggles mute state and remembers rule", () =>
                    gameItem.Muted && !gameItem.IsBusy && store.Preferences.Rules.Any(r => r.Id == gameItem.RuleId && r.Muted));
                muteToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitAsync("row mute button unmutes cleanly", () =>
                    !gameItem.Muted && !gameItem.IsBusy && store.Preferences.Rules.Any(r => r.Id == gameItem.RuleId && !r.Muted));
                muteToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitAsync("row mute button re-mutes before removal", () => gameItem.Muted && !gameItem.IsBusy);

                keepRunning.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitAsync("turning off the row toggle restores the background pause", () =>
                    !gameItem.BackgroundEnabled && !gameItem.IsBusy && Native.Title(game.Hwnd).StartsWith("activity:paused:unfocused:"), 5000);
                Assert(!Guard(kept.ProcessStarted), "turning keep off releases automatic close protection");
                if (nativeKeep)
                    Assert(!Native.IsNoFocusLossInjected(game.Hwnd) && !Native.HasLoadedNoFocusLossModule(game.Process.Id),
                        "turning off the row toggle unloads the native NoFocusLoss library");
                keepRunning.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitAsync("enabling the row toggle again resumes the same window", () =>
                    gameItem.BackgroundEnabled && !gameItem.IsBusy &&
                    Native.Title(game.Hwnd).StartsWith(nativeKeep ? "activity:running:focused:" : "activity:running:"), 5000);
                await shell.Manager.RemoveAsync(gameItem);
                await WaitAsync("removal restores the fixture's background pause", () => Native.Title(game.Hwnd).StartsWith("activity:paused:unfocused:"));
                Assert(!gameItem.Muted, "removal restores mute state");
                if (nativeKeep)
                    Assert(!Native.IsNoFocusLossInjected(game.Hwnd) && !Native.HasLoadedNoFocusLossModule(game.Process.Id),
                        "removing a managed window unloads the native NoFocusLoss library");

                lockCursorBox.IsChecked = false;
                enhancedBox.IsChecked = false;
                enhancedBox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                store.SavePreferences();
            }
            Stop(game.Process);
            await game.Process.WaitForExitAsync();
            await shell.Manager.SetPinAsync(chosen, true); await shell.Manager.SetOpacityAsync(chosen, 68);
            string layoutData = Path.Combine(data, "layout-check");
            var notice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var layout = new NeatWin.App.DesktopLayout(layoutData, message => notice.TrySetResult(message)))
            {
                var settings = await layout.ReadSettingsAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert(settings.Preferences.Mode == NeatWin.Core.AutomaticLayoutMode.Off && settings.Recorder.IsPaused, "unified settings read the engine defaults without starting recording");
                await layout.UndoAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert(await notice.Task.WaitAsync(TimeSpan.FromSeconds(5)) == "没有可撤销的整理。", "embedded layout accepts commands on its own message loop");
                Assert(!Directory.Exists(Path.Combine(layoutData, "Recorder")), "opening layout settings leaves recording off");
                var originalRule = new WindowBehaviorRule("smoke-rule", "Fixture rule", "fixture-a.exe", ["fixture-b.exe"], WindowBehaviorAction.Close);
                string rulesSource = Path.Combine(output, Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(rulesSource, JsonSerializer.Serialize(new WindowBehaviorRules(Rules: [originalRule]), WindowBehaviorRules.Json));
                await layout.ImportBehaviorRulesAsync(rulesSource);
                var importedRules = (await layout.ReadSettingsAsync()).Behavior.Rules;
                Assert(importedRules.Length == 1 && !importedRules[0].Enabled, "a newly imported close rule cannot execute without explicit authorization");
                await layout.SetBehaviorEnabledAsync(originalRule.Id, true);
                var available = await layout.ReadBehaviorExportAsync();
                Assert(available.Rules.Length == 1 && available.Rules[0].FitKey == originalRule.FitKey, "rule export reads the currently configured definition");
                string exportFile = Path.Combine(output, Guid.NewGuid().ToString("N") + ".json");
                await layout.ExportBehaviorRulesAsync(exportFile, available.Rules);
                Assert(!File.ReadAllText(exportFile).Contains("\"Enabled\"", StringComparison.Ordinal), "portable rule files contain no execution grants");
                await layout.ImportBehaviorRulesAsync(exportFile);
                Assert((await layout.ReadSettingsAsync()).Behavior.Rules.Single().Enabled, "reimporting the same exact rule retains its existing authorization");
                File.WriteAllText(rulesSource, JsonSerializer.Serialize(new WindowBehaviorRules(Rules: [originalRule with { Id = "smoke-new" }]), WindowBehaviorRules.Json));
                await layout.ImportBehaviorRulesAsync(rulesSource);
                Assert(!(await layout.ReadSettingsAsync()).Behavior.Rules.Single().Enabled, "a different rule identity cannot inherit a prior execution grant");
            }
            shell.SelectForTest(chosen);
            await shell.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            shell.UpdateLayout(); Capture(shell, Path.Combine(output, "workbench-light.png"));
            Palette.Apply(true); shell.UpdateLayout(); await Task.Delay(100);
            Capture(shell, Path.Combine(output, "workbench-dark.png"));
            ((Button)shell.FindName("BrandArea")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Task.Delay(100);
            nint own = new WindowInteropHelper(shell).Handle;
            Assert(shell.Width == 216 && shell.Height == 36 && Native.IsTopmost(own), "compact mode pins the native HWND, independently of WPF Topmost");
            shell.UpdateLayout();
            var compactPick = (Button)shell.FindName("CompactPickerButton");
            var compactArrange = (Button)shell.FindName("CompactArrangeButton");
            Rect InShell(FrameworkElement control) => control.TransformToAncestor(shell).TransformBounds(new Rect(control.RenderSize));
            var pickBounds = InShell(compactPick);
            var arrangeBounds = InShell(compactArrange);
            Assert(compactPick.IsVisible && compactArrange.IsVisible && pickBounds.Width >= 24 && arrangeBounds.Width >= 24 &&
                InShell((Button)shell.FindName("BrandArea")).Right <= pickBounds.Left && pickBounds.Right <= arrangeBounds.Left &&
                arrangeBounds.Right <= shell.ActualWidth, "both capsule actions fit beside the managed-window count");
            var capsuleTitle = (TextBlock)shell.FindName("BrandTitleText");
            var measuredTitle = new FormattedText(capsuleTitle.Text, System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, new Typeface(capsuleTitle.FontFamily, capsuleTitle.FontStyle, capsuleTitle.FontWeight, capsuleTitle.FontStretch),
                capsuleTitle.FontSize, capsuleTitle.Foreground, VisualTreeHelper.GetDpi(capsuleTitle).PixelsPerDip);
            Assert(capsuleTitle.ActualWidth + 1 >= measuredTitle.Width, "the capsule shows the complete name and managed-window count");
            Capture(shell, Path.Combine(output, "compact-dark.png"));
            var workArea = SystemParameters.WorkArea;
            var capsuleAnchor = new Point(workArea.Left + 80, workArea.Top + 70);
            shell.Left = capsuleAnchor.X; shell.Top = capsuleAnchor.Y;
            shell.SaveGeometry();
            Assert(store.Preferences.Left is double savedLeft && Math.Abs(savedLeft - capsuleAnchor.X) < 2 &&
                store.Preferences.Top is double savedTop && Math.Abs(savedTop - capsuleAnchor.Y) < 2,
                "saving while compact remembers the new expansion anchor");
            ((Button)shell.FindName("BrandArea")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync("expanding uses the moved capsule anchor", () =>
                Math.Abs(shell.Left - capsuleAnchor.X) < 2 && Math.Abs(shell.Top - capsuleAnchor.Y) < 2);
            Assert(shell.Width >= 600 && shell.MinWidth == 600 && double.IsPositiveInfinity(shell.MaxWidth), "expanding restores the 600 DIP minimum and no maximum width");
            Palette.Apply(false); shell.Width = 600; shell.Height = 380; shell.UpdateLayout();
            Capture(shell, Path.Combine(output, "workbench-minimum.png"));
            await CheckFooterModesAsync(shell, store, output);
            ((ToggleButton)shell.FindName("SettingsButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await shell.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(100); shell.UpdateLayout();
            Assert(((TextBox)shell.FindName("ShowKeyBox")).Text == "Win+Ctrl+Space", "settings retain the actual hotkey text");
            Capture(shell, Path.Combine(output, "settings-minimum.png"));
            var nav = (ListBox)shell.FindName("SettingsNav");
            Assert(((ToggleButton)shell.FindName("SettingsButton")).IsChecked == true, "settings icon stays pressed while its page is open");
            string[] pages = ["GeneralSection", "WindowManagementSection", "KeysSection", "LayoutSection",
                "PlacementSection", "BehaviorSection", "DataSection"];
            Assert(nav.Items.OfType<ListBoxItem>().Where(i => i.IsEnabled).Select(i => i.Tag as string).SequenceEqual(pages),
                "seven settings categories follow the approved navigation order");
            var windowManagementNav = nav.Items.OfType<ListBoxItem>().Single(i => Equals(i.Tag, "WindowManagementSection"));
            SelectLanguage("en");
            await WaitAsync("the added settings category uses the English resource", () =>
                windowManagementNav.Content is TextBlock { Text: "Window management" });
            SelectLanguage("zh-CN");
            await WaitAsync("the settings category switches back to Chinese", () =>
                windowManagementNav.Content is TextBlock { Text: "窗口管理" });
            void OpenSection(string name)
            {
                nav.SelectedItem = nav.Items.OfType<ListBoxItem>().Single(item => Equals(item.Tag, name));
                shell.UpdateLayout();
                Assert(pages.All(p => ((ScrollViewer)shell.FindName(p)).IsVisible == (p == name)),
                    "only the selected settings category is visible: " + name);
            }
            OpenSection("GeneralSection");
            var administratorStartup = (CheckBox)shell.FindName("AdministratorStartupBox");
            Assert(administratorStartup.IsVisible && administratorStartup.IsChecked == true, "administrator startup is checked by default in App and startup");
            var absoluteBox = (CheckBox)shell.FindName("AbsoluteBox");
            var aggressiveBox = (CheckBox)shell.FindName("AggressiveBox");
            Assert(absoluteBox.IsVisible && aggressiveBox.IsVisible && InShell(aggressiveBox).Left > InShell(absoluteBox).Left,
                "aggressive topmost is visibly subordinate to its parent option");
            administratorStartup.IsChecked = false;
            administratorStartup.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert(!StateStore.RequestAdministratorOnLaunch(store.DirectoryPath), "disabling administrator startup is persisted for the next launch");
            OpenSection("WindowManagementSection");
            var quickOpacityBox = (TextBox)shell.FindName("QuickOpacityBox");
            var enhancedSetting = (CheckBox)shell.FindName("EnhancedBackgroundBox");
            var cursorSetting = (CheckBox)shell.FindName("LockCursorPosBox");
            Assert(quickOpacityBox.IsVisible && store.Preferences.QuickOpacity == 50 && quickOpacityBox.Text == "50" &&
                !administratorStartup.IsVisible && ((CheckBox)shell.FindName("NotificationBox")).IsVisible,
                "window management contains quick opacity and pin feedback, separately from app startup");
            Assert(enhancedSetting.IsVisible && cursorSetting.IsVisible && !cursorSetting.IsEnabled &&
                InShell(cursorSetting).Left > InShell(enhancedSetting).Left,
                "background cursor control is indented and stays disabled without enhanced injection");
            shell.ShowShell();
            Assert(quickOpacityBox.Focus(), "focus the quick opacity editor");
            quickOpacityBox.Text = "25";
            quickOpacityBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(quickOpacityBox)!,
                Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Assert(quickOpacityBox.IsVisible && quickOpacityBox.Text == "50" && store.Preferences.QuickOpacity == 50,
                "Escape cancels the opacity draft without closing settings");
            quickOpacityBox.Text = "45";
            quickOpacityBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, quickOpacityBox, administratorStartup)
                { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            store.SavePreferences();
            Assert(new StateStore(store.DirectoryPath).Preferences.QuickOpacity == 45, "custom quick opacity preset persists across restarts");
            quickOpacityBox.Text = "50";
            quickOpacityBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, quickOpacityBox, administratorStartup)
                { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            store.SavePreferences();
            OpenSection("LayoutSection");
            var layoutPage = (ScrollViewer)shell.FindName("LayoutSection");
            await WaitAsync("integrated layout settings loaded", () => layoutPage.IsVisible && layoutPage.IsEnabled && ((CheckBox)shell.FindName("VerticalFill")).IsChecked.HasValue);
            var strength = ((Panel)shell.FindName("StrengthChoices")).Children.OfType<RadioButton>().Single(x => (string)x.Tag == "Assertive");
            var selectStrength = (ISelectionItemProvider)new RadioButtonAutomationPeer(strength).GetPattern(PatternInterface.SelectionItem)!;
            selectStrength.Select();
            var layoutSettings = new NeatWin.App.SettingsStore(Path.Combine(store.DirectoryPath, "Layout", "settings.json"));
            try
            {
                await WaitAsync("layout edit persists through unified UI", () =>
                    strength.IsChecked == true && layoutSettings.LoadTidyOptions().SmartStrength == SmartTidyStrength.Assertive);
            }
            catch (TimeoutException ex)
            {
                var status = ((TextBlock)shell.FindName("StatusText")).Text;
                throw new TimeoutException($"{ex.Message}; selected={strength.IsChecked}, saved={layoutSettings.LoadTidyOptions().SmartStrength}, status={status}", ex);
            }
            shell.UpdateLayout(); Capture(shell, Path.Combine(output, "settings-layout.png"));
            Assert(((FrameworkElement)shell.FindName("VideoChoices")).Margin.Left > ((CheckBox)shell.FindName("VideoBars")).Margin.Left,
                "video black-bar choices are grouped under their controlling option");
            Assert(((TextBlock)shell.FindName("LayoutModelNumber")).Text == NeatWin.Core.LayoutDispatch.ModelVersion &&
                ((TextBlock)shell.FindName("LearningModelNumber")).Text == NeatWin.Core.PlacementPreferences.ModelVersion, "desktop settings show both runtime model versions");
            Assert(shell.FindName("ViewingSection") == null && shell.FindName("AllowBleed") == null &&
                shell.FindName("ComfortWidth") == null && shell.FindName("RescueWindows") == null, "geometry tuning is retired from the live settings");
            Assert(shell.FindName("LearnedChoices") is TextBlock { Visibility: Visibility.Collapsed },
                "a new profile does not show an invented preference");
            OpenSection("BehaviorSection");
            var importBehavior = (Button)shell.FindName("ImportBehaviorButton");
            var exportBehavior = (Button)shell.FindName("ExportBehaviorButton");
            var executionHeading = (TextBlock)shell.FindName("BehaviorExecutionHeading");
            await WaitAsync("import and export rules are above the execution section", () =>
                importBehavior.IsVisible && exportBehavior.IsVisible && executionHeading.IsVisible &&
                importBehavior.TranslatePoint(new Point(0, 0), shell).Y < executionHeading.TranslatePoint(new Point(0, 0), shell).Y &&
                exportBehavior.TranslatePoint(new Point(0, 0), shell).Y < executionHeading.TranslatePoint(new Point(0, 0), shell).Y);
            var learnBehavior = (CheckBox)shell.FindName("LearnBehaviorSwitch");
            var autoEnable = (CheckBox)shell.FindName("AutoEnableBehaviorSwitch");
            await WaitAsync("auto-enable starts off until learning is enabled", () =>
                autoEnable.IsVisible && autoEnable.IsChecked == false && !autoEnable.IsEnabled);
            Assert(InShell(autoEnable).Left > InShell(learnBehavior).Left, "automatic rule enablement is indented under learning");
            learnBehavior.IsChecked = true;
            learnBehavior.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("enabling learning makes its auto-enable setting available", () => autoEnable.IsEnabled);
            autoEnable.IsChecked = true;
            autoEnable.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("auto-enable preference persists", () => layoutSettings.LoadBehaviorConfiguration().AutoEnableNewRules);
            autoEnable.IsChecked = false;
            autoEnable.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("auto-enable can be turned off", () => !layoutSettings.LoadBehaviorConfiguration().AutoEnableNewRules && autoEnable.IsEnabled);
            learnBehavior.IsChecked = false;
            learnBehavior.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("restore default behavior learning", () => !layoutSettings.LoadBehaviorConfiguration().Learn && !autoEnable.IsEnabled);
            OpenSection("DataSection");
            await WaitAsync("recorder shares the same settings window", () => ((CheckBox)shell.FindName("RecordSwitch")).IsVisible && !layoutPage.IsVisible);
            Assert(shell.FindName("ClearRecordsButton") is Button { IsVisible: true } &&
                shell.FindName("ClearPersonalizationButton") is Button { IsVisible: true },
                "software records and personalization have separate clear controls");
            var cleanupHeading = (TextBlock)shell.FindName("DataCleanupHeading");
            var openData = (Button)shell.FindName("OpenDataButton");
            var exportData = (Button)shell.FindName("ExportRecordsButton");
            Assert(openData.IsVisible && exportData.IsVisible && cleanupHeading.IsVisible &&
                InShell(cleanupHeading).Top > Math.Max(InShell(openData).Bottom, InShell(exportData).Bottom) &&
                InShell((Button)shell.FindName("ClearRecordsButton")).Top > InShell(cleanupHeading).Top &&
                InShell((Button)shell.FindName("ClearPersonalizationButton")).Top > InShell(cleanupHeading).Top,
                "file actions and the two destructive actions occupy separate ordered groups");
            var lookback = (CheckBox)shell.FindName("SnapshotLookbackSwitch");
            Assert(lookback.IsVisible && lookback.IsChecked == true, "snapshot lookback defaults to on in Recording and export");
            arrange.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("snapshot history observes previous layout and actual native window positions", () =>
            {
                var recent = shell.SnapshotHistory.BeginCapture();
                shell.SnapshotHistory.EndCapture(recent);
                return recent.PastWindows.Any(frame => frame.Tick < recent.Tick && frame.Windows.Any(w => w.Handle == DesktopSnapshot.Handle(item.Hwnd))) &&
                    recent.PastDecisions.Any(entry => entry.Observation.Trigger == "explicit" && entry.Observation.Actual is not null);
            }, 5000);
            OpenSection("KeysSection");
            await WaitAsync("hotkeys are reachable from the same sidebar", () => ((TextBox)shell.FindName("ShowKeyBox")).IsVisible);
            await CheckHotkeyDraftAsync(shell, store);
            OpenSection("PlacementSection");
            await WaitAsync("placement learning has its own settings page",
                () => ((CheckBox)shell.FindName("ReferenceEnabled")).IsVisible && ((CheckBox)shell.FindName("ImportedPlacementEnabled")).IsVisible);
            var importPlacement = (Button)shell.FindName("ImportPlacementButton");
            var placementResults = (TextBlock)shell.FindName("PlacementResultsHeading");
            await WaitAsync("placement settings and import precede the learning results", () =>
                importPlacement.IsVisible && placementResults.IsVisible &&
                InShell(importPlacement).Bottom < InShell(placementResults).Top &&
                shell.FindName("PlacementEmpty") is TextBlock { IsVisible: true, Text.Length: > 0 });
            OpenSection("BehaviorSection");
            await WaitAsync("continuous behavior learning has an independent settings page",
                () => ((CheckBox)shell.FindName("LearnBehaviorSwitch")).IsVisible && !((CheckBox)shell.FindName("ReferenceEnabled")).IsVisible);
            var gestureTick = Environment.TickCount64;
            shell.SnapshotHistory.ObserveGesture("smoke-gesture", new(1, 7, "start", gestureTick, new(10, 20, 300, 240),
                new(0, 0, 1920, 1040), 96, false));
            var card = new NeatWin.Core.SurfaceEvent(1, "smoke-surface", Environment.TickCount64, DateTimeOffset.UtcNow,
                "suppress", "chat-detail", 7, 8, null, null, new(10, 20, 300, 240), new(0, 0, 800, 700),
                true, true, false, false);
            var click = new NeatWin.Core.DesktopInteraction("smoke-input", 1, Environment.TickCount64, "right-down",
                7, 42, "0xA", Point: new(36, 55));
            shell.SnapshotHistory.ObserveInteraction(click);
            shell.SnapshotHistory.ObserveSurface(card);
            var snapshot = shell.SnapshotHistory.BeginCapture();
            CheckSnapshotHistoryWindow(snapshot.PastDecisions.First().Observation, card);
            shell.SnapshotHistory.ObserveSurface(card with { Tick = Environment.TickCount64, Action = "release",
                ReleaseReason = "geometry-changed", ReleasedChildRect = new(10, 20, 640, 480) });
            shell.SnapshotHistory.ObserveInteraction(click with { Sequence = 2, Kind = "right-up", Tick = Environment.TickCount64 });
            var snapshotDir = Directory.CreateDirectory(Path.Combine(output, Guid.NewGuid().ToString("N"))).FullName;
            File.WriteAllText(Path.Combine(snapshotDir, "第一版.zip"), "existing");
            var archivePath = await DesktopSnapshot.ExportAsync(new HashSet<nint>(), new WindowInteropHelper(shell).Handle,
                0, "Off", directory: snapshotDir, durationMs: 510, capture: snapshot);
            Assert(Path.GetFileName(archivePath) == "第二版.zip" && File.ReadAllText(Path.Combine(snapshotDir, "第一版.zip")) == "existing",
                "snapshot takes the next numbered name and preserves an existing file");
            shell.SnapshotHistory.EndCapture(snapshot);
            using (var archive = System.IO.Compression.ZipFile.OpenRead(archivePath))
            using (var timeline = new StreamReader(archive.GetEntry("timeline.jsonl")!.Open()))
            using (var decisions = new StreamReader(archive.GetEntry("layout-decisions.jsonl")!.Open()))
            using (var surfaces = new StreamReader(archive.GetEntry("surfaces-snapshot.jsonl")!.Open()))
            {
                var samples = (await timeline.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                using var inputLines = new StreamReader(archive.GetEntry("interactions-snapshot.jsonl")!.Open());
                var clicks = (await inputLines.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonSerializer.Deserialize<NeatWin.Core.DesktopInteraction>(line))
                    .Where(e => e?.Session == "smoke-input").ToArray();
                Assert(clicks is [{ Sequence: 1, Kind: "right-down" }, { Sequence: 2, Kind: "right-up" }],
                    "snapshot joins raw input from both sides of the click");
                using var header = JsonDocument.Parse(samples[0]);
                Assert(header.RootElement.GetProperty("LookbackMilliseconds").GetInt32() == 300_000 &&
                    header.RootElement.GetProperty("LookbackCollectionMilliseconds").GetInt64() == snapshot.Tick - snapshot.EarliestTick &&
                    header.RootElement.GetProperty("WindowHistorySpanMilliseconds").GetInt64() == snapshot.Tick - snapshot.PastWindows[0].Tick,
                    "snapshot records configured lookback, time since collection began, and sampled window span");
                var times = samples.Skip(1).Select(line =>
                {
                    using var frame = JsonDocument.Parse(line);
                    return frame.RootElement.GetProperty("ElapsedMs").GetInt64();
                }).ToArray();
                Assert(times.First() is >= -DesktopSnapshotHistory.LookbackMilliseconds and < 0 && times.Last() >= 510 &&
                    times.SequenceEqual(times.Order()) && samples.Any(line => line.Contains(DesktopSnapshot.Handle(item.Hwnd), StringComparison.Ordinal)) &&
                    archive.GetEntry("gestures-smoke-gesture.jsonl") is not null && archive.GetEntry("summary.txt") is not null && (await decisions.ReadToEndAsync()).Contains("\"Trigger\":\"explicit\"", StringComparison.Ordinal),
                    "snapshot ZIP includes the pre-click window timeline and earlier decisions alongside the live capture");
                var events = (await surfaces.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonSerializer.Deserialize<NeatWin.Core.SurfaceEvent>(line))
                    .Where(s => s?.Session == card.Session).ToArray();
                Assert(events is [ { Action: "suppress", WindowId: 7 }, { Action: "release", WindowId: 7, ReleaseReason: "geometry-changed" } ],
                    "snapshot ZIP includes local surface suppression before capture and release during capture");
            }
            File.Delete(archivePath);
            OpenSection("DataSection");
            lookback.IsChecked = false;
            lookback.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var disabledSnapshot = shell.SnapshotHistory.BeginCapture();
            shell.SnapshotHistory.ObserveSurface(card with { Tick = Environment.TickCount64 });
            shell.SnapshotHistory.EndCapture(disabledSnapshot);
            Assert(!disabledSnapshot.LookbackEnabled && disabledSnapshot.PastWindows.Length == 0 &&
                disabledSnapshot.PastDecisions.Length == 0 && disabledSnapshot.PastGestures.Length == 0 &&
                disabledSnapshot.PastSurfaces.Length == 0 && disabledSnapshot.LiveSurfaces.Any(s => s.Session == card.Session),
                "turning snapshot lookback off clears prior observations while the active capture still receives local surface transitions");
            await WaitAsync("snapshot lookback opt-out survives reload", () => !new StateStore(data).Preferences.SnapshotLookbackEnabled);
            // Capture all seven real WPF pages at a normal reading size, not mocked-up designs.
            double previousWidth = shell.Width, previousHeight = shell.Height;
            shell.Width = 700; shell.Height = 700;
            foreach (string page in pages)
            {
                OpenSection(page);
                var section = (ScrollViewer)shell.FindName(page);
                section.ScrollToTop();
                await shell.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                shell.UpdateLayout();
                Capture(shell, Path.Combine(output, "settings-" + page + ".png"));
            }
            shell.Width = previousWidth; shell.Height = previousHeight;
            ((ToggleButton)shell.FindName("SettingsButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var row = await FindRowAsync(shell, chosen);
            var slider = (Slider)row.FindName("OpacitySlider");
            var label = (TextBlock)row.FindName("BackgroundLabel");
            Assert(label.IsVisible == (row.ActualWidth >= 530), "the larger workbench minimum preserves row-width based background labels");
            shell.Width = 820;
            await WaitAsync("wide cards label the background switch", () => label.IsVisible);
            shell.SelectForTest(chosen);
            var focusButton = (ToggleButton)shell.FindName("SearchToggleButton");
            focusButton.Focus();
            var list = (ListBox)shell.FindName("WindowList");
            var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(chosen);
            var frame = (Border)container.Template.FindName("Outer", container);
            Assert(container.IsSelected && !container.IsKeyboardFocusWithin && Equals(frame.BorderBrush, shell.FindResource("Accent")), "the target stays visibly selected when the toolbar has focus");
            shell.UpdateLayout();
            Capture(shell, Path.Combine(output, "workbench-wide.png"));
            var passiveWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            int beforeWheel = shell.DesiredOpacity(chosen);
            slider.RaiseEvent(passiveWheel);
            Assert(!passiveWheel.Handled && shell.DesiredOpacity(chosen) == beforeWheel, "an unfocused slider leaves the wheel to the list");
            slider.Focus();
            var activeWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            slider.RaiseEvent(activeWheel);
            Assert(activeWheel.Handled && shell.DesiredOpacity(chosen) == beforeWheel - 5, "a focused slider accepts deliberate wheel edits");
            slider.Value = 25; slider.Value = 73;
            await WaitAsync("coalesced slider edit", () => Native.GetLayeredWindowAttributes(item.Hwnd, out _, out byte a, out _) && a == Native.ToAlpha(73));
            Assert(slider.IsEnabled && slider.Value == 73, "slider keeps accepting input and applies the latest value");
            await WaitAsync("slider completion", () => !chosen.IsBusy);
            await CheckPickerOutlineAsync(shell, chosen.Hwnd);
            await CheckHoverPreviewAsync(shell, chosen);
            await shell.AddTargetAsync(chosen.Hwnd); await shell.AddTargetAsync(chosen.Hwnd);
            Assert(chosen.Pinned && shell.Manager.Items.Count(x => x.Hwnd == chosen.Hwnd) == 1, "adding an existing row never unpins or duplicates it");
            row = await FindRowAsync(shell, chosen);
            ((ToggleButton)row.FindName("PinButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("inline unpin", () => !chosen.Pinned && !chosen.IsBusy);
            Assert(chosen.IsManaged && ((ListBox)shell.FindName("WindowList")).Items.Contains(chosen) && chosen.Opacity == 73, "row pin toggles only topmost, retaining membership and opacity");
            ((Button)row.FindName("ParkButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("inline minimize", () => Native.IsIconic(chosen.Hwnd) && !chosen.IsBusy);
            Assert((string)((Button)row.FindName("ParkButton")).ToolTip == "恢复窗口", "same row action changes from minimize to restore");
            ((Button)row.FindName("ParkButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("inline restore", () => !Native.IsIconic(chosen.Hwnd) && !chosen.IsBusy);
            Native.ShowWindowAsync(chosen.Hwnd, Native.Maximized); await Task.Delay(200);
            shell.ShowShell();
            ((Button)row.FindName("TitleButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("single-click target activation", () => Native.GetForegroundWindow() == chosen.Hwnd && !chosen.IsBusy);
            Assert(Native.GetPlacement(chosen.Hwnd).ShowCmd == Native.Maximized, "title brings a covered maximized target forward without resizing it");
            await shell.Manager.ReleaseAsync(chosen);
            Assert(chosen.IsManaged && chosen.Original is null, "restoring original settings preserves explicit list membership");
            await shell.AddTargetAsync(chosen.Hwnd); await shell.Manager.SetOpacityAsync(chosen, 41);
            await shell.Manager.UnpinAllAsync();
            Assert(!chosen.Pinned && chosen.IsManaged && chosen.Opacity == 41, "unpin all is not restore all or remove all");
            await Task.Run(() => Native.SetTopmost(stubborn.Hwnd, true));
            await shell.AddTargetAsync(stubborn.Hwnd);
            var extra = shell.Manager.Items.Single(x => x.Hwnd == stubborn.Hwnd);
            var extraRow = await FindRowAsync(shell, extra);
            ((Button)extraRow.FindName("RemoveButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("inline remove", () => !shell.Manager.Items.Contains(extra));
            Assert(Native.IsWindow(stubborn.Hwnd) && !Native.IsTopmost(stubborn.Hwnd), "row X unpins and removes, never closes or re-pins the target");
            await shell.Manager.RestoreAllAsync();
            Assert(store.ReadRecovery().Count == 0, "normal recovery clears the journal");
            shell.ShowShell(); await WaitAsync("own activation", () => Native.GetForegroundWindow() == own);
            Assert(Native.IsTopmost(own), "actual focus temporarily pins the workbench");
            Native.SetForegroundWindow(normal.Hwnd);
            await WaitAsync("focus-only pin must yield", () => Native.GetForegroundWindow() == normal.Hwnd && !Native.IsTopmost(own) && Native.IsAbove(normal.Hwnd, own));
            await Task.Delay(250);
            Assert(Native.GetForegroundWindow() == normal.Hwnd && Native.IsAbove(normal.Hwnd, own), "losing focus neither reactivates nor covers the new foreground app");
            store.Preferences.ManualTopmost = true; shell.ApplyOwnPolicy();
            await WaitAsync("manual pin sets workbench topmost without activating it", () =>
            {
                nint foreground = Native.GetForegroundWindow();
                if (foreground != normal.Hwnd)
                    throw new InvalidOperationException($"Manual pin changed foreground from 0x{normal.Hwnd:X} to 0x{foreground:X}.");
                return Native.IsTopmost(own);
            }, 700);
            store.Preferences.ManualTopmost = false; shell.ApplyOwnPolicy();
            shell.WindowState = WindowState.Minimized; await Task.Delay(150);
            Assert(Native.IsIconic(own) && !Native.IsTopmost(own), "minimized workbench is not raised by policy");
            shell.ShowShell(); await WaitAsync("minimized wake", () => !Native.IsIconic(own) && Native.GetForegroundWindow() == own);
            shell.Hide(); shell.ShowShell();
            Assert(Native.IsWindowVisible(own), "hidden workbench can be explicitly shown");
            store.Preferences.PinWhenFocused = false; shell.ShowShell();
            Assert(!Native.IsTopmost(own), "wake raise is cleaned up immediately with focus policy off");
            // 这些用例会启动和关闭其他进程，放在工作台焦点回归之后。
            await CheckTitleBarOverlayAndLaunchAsync(shell, chosen, store, output, processes);
            await CheckLaunchButtonAsync(shell, store, output);
            shell.Cleanup(); shell.Close(); shell = null;
            await manager.RestoreAllAsync(); manager = null;
            foreach (var p in processes) { Stop(p); await p.WaitForExitAsync(); }
            await DesktopRegressionAsync(output, processes);
            await CheckGameRecoveryAsync(output, processes);
        }
        catch (Exception e) { Report(e.ToString()); exit = 1; }
        finally
        {
            if (shell is not null) { await shell.Manager.ShutdownAsync(); shell.Cleanup(); shell.Close(); }
            if (manager is not null) await manager.ShutdownAsync();
            foreach (var process in processes) { Stop(process); process.Dispose(); }
            _results = null;
        }
        return exit;
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.17763")]
    private static async Task CheckPackagedMediaSessionsAsync()
    {
        // 调用录制器使用的 WinRT API。空会话列表也要能读出，应用依赖缺失属于打包失败。
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert(manager.GetSessions() is not null, "the packaged app loads the WinRT projection and queries media sessions");
    }

    private static async Task CheckCrossVersionLaunchGuardAsync(string output)
    {
        string root = Path.Combine(output, $"upgrade-{Guid.NewGuid():N}");
        string executable = $"upgrade-{Guid.NewGuid():N}.exe";
        string VersionPath(string version) => Path.GetFullPath(Path.Combine(root, "app-" + version, executable));
        string oldPath = VersionPath("1.0.0"), newPath = VersionPath("1.1.0");
        string source = Environment.ProcessPath!;
        foreach (var path in new[] { oldPath, newPath })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(source, path);
            File.SetAttributes(path, FileAttributes.Normal);
        }
        var running = await FixtureAsync(output, false, executable: newPath);
        try
        {
            Assert(!Native.CanLaunchApplication(oldPath), "an already running updated app blocks launching its older executable");
        }
        finally
        {
            using (running.Process)
            {
                Stop(running.Process);
                await running.Process.WaitForExitAsync();
            }
            // Windows 可能在进程退出后短暂占用刚执行的映像。保留清理检查，给系统一点时间释放文件。
            var cleanup = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                    break;
                }
                catch (Exception ex) when (ex is (UnauthorizedAccessException or IOException) && cleanup.ElapsedMilliseconds < 3000)
                {
                    await Task.Delay(100);
                }
            }
        }
    }

    private static void CheckLockedState(string data, WindowSnapshot snapshot)
    {
        var store = new StateStore(Path.Combine(data, "locked-state"));
        store.Preferences.Language = "zh-CN";
        store.SavePreferences();
        var settingsPath = Path.Combine(store.DirectoryPath, "settings.json");
        StateStore blocked;
        using (File.Open(settingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
            blocked = new(store.DirectoryPath);
        blocked.Preferences.Language = "en";
        blocked.SavePreferences();
        Assert(new StateStore(store.DirectoryPath).Preferences.Language == "zh-CN",
            "a failed startup read cannot replace settings after a file lock releases");

        store.WriteRecovery([snapshot]);
        var recoveryPath = Path.Combine(store.DirectoryPath, "recovery.json");
        using (File.Open(recoveryPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert(store.TryReadRecovery() == null, "a locked recovery journal is distinguished from an empty journal");
        bool writeBlocked = false;
        try { store.WriteRecovery([]); }
        catch (IOException) { writeBlocked = true; }
        Assert(writeBlocked && store.TryReadRecovery()?.Single().Identity == snapshot.Identity,
            "recovery only resumes after the preserved journal is read successfully");

        const string corrupt = "[{";
        File.WriteAllText(recoveryPath, corrupt);
        Assert(store.TryReadRecovery() is { Count: 0 } &&
            Directory.EnumerateFiles(store.DirectoryPath, "recovery.json.invalid-*").Any(file => File.ReadAllText(file) == corrupt),
            "corrupt recovery content is preserved separately before starting a fresh journal");
        store.WriteRecovery([snapshot]);
        Assert(store.TryReadRecovery()?.Single().Identity == snapshot.Identity, "management resumes after a corrupt journal is isolated");
    }

    private static StateStore ChildStore(string output, bool tray)
    {
        var store = new StateStore(Path.Combine(output, "desktop-" + Guid.NewGuid().ToString("N")));
        store.Preferences.CloseToTray = tray;
        store.Preferences.RunAsAdministrator = false;
        store.Preferences.Hotkeys = new()
        {
            ["show"] = "Ctrl+Alt+Shift+F5", ["pin"] = "Ctrl+Alt+Shift+F6", ["park"] = "Ctrl+Alt+Shift+F7",
            ["undoLayout"] = "Ctrl+Alt+Shift+F8", ["opacityUp"] = "Ctrl+Alt+Shift+F9", ["opacityDown"] = "Ctrl+Alt+Shift+F10"
        };
        store.SavePreferences(); return store;
    }
    private static async Task<(Process Process, nint Hwnd)> StartMainAsync(StateStore store, List<Process> processes)
    {
        Assert(Native.FindWindow(null, "WinWindow Management · Dev") == 0, "test will not use an existing development instance");
        var process = Start("--dev", "--data-dir", store.DirectoryPath, "--minimized"); processes.Add(process);
        nint hwnd = 0;
        await WaitAsync("real desktop integration startup", () =>
        {
            hwnd = Native.FindWindow(null, "WinWindow Management · Dev");
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            return hwnd != 0 && pid == process.Id;
        }, 6000);
        if (!await Task.Run(() => process.WaitForInputIdle(6000))) throw new TimeoutException("Desktop process did not enter its message loop.");
        await WaitAsync("startup finished hiding to tray", () => !Native.IsWindowVisible(hwnd), 6000);
        return (process, hwnd);
    }
    private static async Task WakeAsync(StateStore store, nint hwnd)
    {
        using var second = Start("--dev", "--data-dir", store.DirectoryPath);
        try
        {
            await WaitAsync("second launch exits", () => second.HasExited);
            Assert(second.ExitCode == 0, "single-instance handoff reports success");
            await WaitAsync("second launch wakes existing instance", () => Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd) && Native.GetForegroundWindow() == hwnd);
        }
        finally { Stop(second); }
    }
    private static WindowRule Rule(nint hwnd)
    {
        var id = Native.Identity(hwnd)!;
        return new() { ProcessPath = id.ProcessPath, ClassName = id.ClassName, Title = Native.Title(hwnd), Pinned = true };
    }
    private static async Task CheckDuplicateRulesAsync(nint hwnd, string data)
    {
        var store = new StateStore(Path.Combine(data, "duplicates"));
        var manager = new WindowManager(store);
        var identity = manager.SelectTarget(hwnd).Identity!;
        WindowRule Rule(int opacity) => new() { ProcessPath = identity.ProcessPath, ClassName = identity.ClassName,
            Title = Native.Title(hwnd), Opacity = opacity };
        var first = Rule(62);
        store.Preferences.Rules.Add(first);
        await manager.RefreshAsync();
        await WaitAsync("restore first duplicate rule", () => manager.Items.Any(x => x.RuleId == first.Id && !x.IsBusy && x.Opacity == 62));
        var pair = manager.Items.Where(x => x.Identity?.ProcessId == identity.ProcessId && first.Matches(x)).ToArray();
        Assert(pair.Length == 2 && pair.Count(x => x.RuleId == first.Id) == 1 && pair.Count(x => x.Opacity == 100) == 1,
            "one saved rule claims exactly one of two identically titled windows");
        await WaitAsync("duplicate windows load their own icons", () => pair.All(x => x.Icon is not null));
        byte[] Pixels(WindowItem window)
        {
            var bitmap = new System.Windows.Media.Imaging.FormatConvertedBitmap(
                (System.Windows.Media.Imaging.BitmapSource)window.Icon!, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            var stride = bitmap.PixelWidth * 4;
            var pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);
            return pixels;
        }
        Assert(!Pixels(pair[0]).SequenceEqual(Pixels(pair[1])), "window-specific icons distinguish windows from one executable");
        var second = Rule(83);
        store.Preferences.Rules.Add(second);
        await manager.RefreshAsync();
        await WaitAsync("restore the other duplicate", () => pair.Any(x => x.RuleId == second.Id && !x.IsBusy && x.Opacity == 83));
        await manager.RefreshAsync();
        Assert(pair.Any(x => x.RuleId == first.Id && x.Opacity == 62), "later refreshes preserve both assignments");
        var forgotten = pair.Single(x => x.RuleId == first.Id);
        manager.SetRemembered(forgotten, false);
        await manager.SetOpacityAsync(forgotten, 54);
        Assert(forgotten.RuleId is null && store.Preferences.Rules.Count == 1, "explicitly forgotten windows stay forgotten after an edit");
        await manager.ShutdownAsync();
    }

    private static void CheckNativeResource(string architecture, Machine expected)
    {
        string name = $"WinWindow.Native.NoFocusLoss.{architecture}.dll";
        using var stream = typeof(App).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Packaged native resource missing: {name}");
        using var image = new PEReader(stream);
        var header = image.PEHeaders.CoffHeader;
        Assert(header.Machine == expected && header.Characteristics.HasFlag(Characteristics.Dll),
            $"published EXE embeds the {architecture} NoFocusLoss DLL");
    }

    private static void CheckActivityRecording(NeatWin.Core.WindowSnapshot fixture, string root)
    {
        var recorder = new NeatWin.Reference.IntentReferenceStore(Path.Combine(root, "ActivityFixture"));
        var activity = new NeatWin.Recording.DesktopActivity(recorder.Placement);
        var tracker = new ObservationIdentityTracker();
        var frame = tracker.Capture([fixture], NeatWin.Recording.DesktopActivity.Displays(), w => activity.AppKey(w, true));
        var tick = Environment.TickCount64;
        var first = activity.Sample("fixture", tick, frame, [fixture], tracker, false);
        var next = activity.Sample("fixture", tick + 5000, frame, [fixture], tracker, false);
        Assert(frame.Windows.Single().AppKey?.Length == 24 && next.Processes.Single().WorkingSetBytes > 0 &&
            next.Windows.Single().ComparedCells is null && first.ObservedMilliseconds == 0 && next.ObservedMilliseconds == 5000,
            "native recorder correlates a window and process and marks disabled visual sampling unknown");
        var gap = activity.Sample("fixture", tick + 60000, frame, [fixture], tracker, false);
        Assert(gap.ObservedMilliseconds == 0 && gap.Windows.Single().ForegroundMs is null, "recorder excludes interruptions from usage time");
        recorder.AppendActivity(next, frame, next.Tick);
        var coverage = new NeatWin.Core.FocusCoverage(tick, tick + 1, 1, 2, "observed", [new(tick + 1, 2)], 0, null, null);
        recorder.AppendFocusBoundary("fixture", "export", coverage);
        recorder.AppendGestures(new(1, "fixture", DateTimeOffset.UtcNow, [], 0));
        using var diagnostics = new NeatWin.Reference.LayoutDiagnosticWriter(recorder);
        var scheduledId = Guid.NewGuid();
        diagnostics.Enqueue("layout-lifecycle", new LayoutDiagnostic("fixture", tick, DateTimeOffset.UtcNow, "queued", scheduledId, 1));
        diagnostics.Enqueue("layout-lifecycle", new LayoutDiagnostic("fixture", tick + 1, DateTimeOffset.UtcNow, "desktop-focus", scheduledId, 1));
        diagnostics.Flush();
        var path = Path.Combine(root, "activity-fixture.zip");
        recorder.ExportRecords(path, diagnostics.Coverage());
        using (var archive = System.IO.Compression.ZipFile.OpenRead(path))
            Assert(archive.Entries.Any(e => e.Name.StartsWith("activity-")) && archive.Entries.Any(e => e.Name.StartsWith("gestures-")) &&
                archive.Entries.Any(e => e.Name.StartsWith("focus-")) && archive.GetEntry("identity.key") == null &&
                archive.GetEntry("compiled-rules.json") != null && archive.GetEntry("layout-guide.md") != null &&
                archive.GetEntry("layout-coverage.json") != null && archive.Entries.Any(e => e.Name.StartsWith("layout-lifecycle-")),
                "export includes activity and queued diagnostics but excludes the installation identity secret");
        recorder.Clear();
    }

    private static void CheckSmartArrangeScenarios()
    {
        var area = new RectI(0, 0, 1920, 1040);
        var rect = new RectI(250, 150, 1300, 720);
        NeatWin.Core.WindowSnapshot Window(int rank, RectI bounds) =>
            new(rank + 1, bounds, bounds, area, 1, default, true, false, true, rank);
        var stack = new[] { Window(0, rect), Window(1, rect with { X = 270, Y = 170 }),
            Window(2, rect with { X = 290, Y = 190 }) };
        var analyzer = new VisibilityAnalyzer();
        IntentLayoutPlan Manual(NeatWin.Core.WindowSnapshot[] windows, bool allowResize = true, TaskLayoutContext? context = null) => LayoutDispatch.Create(
            LayoutRoute.ManualAlgorithm, analyzer.SelectForManualArrange(windows, true), new(), null,
            windows, context ?? new(Profile: new(AllowUsefulResize: allowResize), ExplicitArrange: true));
        static OcclusionMetrics.Exposure Exposure(NeatWin.Core.WindowSnapshot window, IReadOnlyList<NeatWin.Core.WindowSnapshot> desktop) =>
            IntentLayoutPlanner.ScreenExposure(window.VisualRect, desktop.Where(w => w.ZOrder < window.ZOrder).Select(w => w.VisualRect),
                window.WorkArea, window.Dpi);

        var spread = Manual(stack);
        var placed = TaskLayoutSession.Project(stack, spread);
        Assert(placed.All(w => w.VisualRect.Intersect(area) == w.VisualRect) &&
            Exposure(placed[0], placed).Visible == 1 &&
            placed.Skip(1).All(w => Exposure(w, placed).AccessWidth > Exposure(stack.Single(old => old.Handle == w.Handle), stack).AccessWidth),
            "explicit Smart keeps the front window visible and improves access to both background windows");
        Assert(Manual(stack, allowResize: false).Moves.All(m => m.TargetVisualRect.Width == m.Window.VisualRect.Width &&
            m.TargetVisualRect.Height == m.Window.VisualRect.Height), "manual arrange respects disabled resizing");
        Assert(analyzer.SelectForManualArrange(stack, true).Count == 3 &&
            analyzer.SelectVisibleWorkingSet(stack, includeStackAccess: true).Count == 1,
            "full desktop and gesture-only assistance have distinct working sets");
        var session = new TaskLayoutSession();
        var now = DateTimeOffset.UtcNow;
        session.Requested(stack, spread, now);
        session.Verify(placed);
        Assert(session.Capture(placed, new(), [], null, now).VerifiedRepeat &&
            !session.Capture(placed, new(), [], null, now, explicitArrange: true).VerifiedRepeat,
            "a verified automatic pass does not suppress the next explicit arrange");
        var fixedCover = Window(0, area) with { IsManageable = false, IsTopmost = true };
        Assert(analyzer.SelectForManualArrange([fixedCover, stack[1]], true).Count == 0,
            "a fixed covering surface shields windows behind it from manual arrange");
        Assert(Manual([Window(0, new(0, 0, 956, 1040)), Window(1, new(964, 0, 956, 1040))]).Moves.Count == 0,
            "already aligned windows stay in place after a manual arrange");
        var offscreen = Window(0, rect with { X = area.Right + 50 });
        Assert(Manual([offscreen]).Moves.Single().TargetVisualRect.Intersect(area).Area == rect.Area &&
            analyzer.SelectForManualArrange([offscreen], false).Count == 0, "off-screen rescue honors the preference");

        // Smaller workspace with two off-screen background windows, as observed on Windows.
        var smallArea = new RectI(0, 0, 1024, 720);
        RectI[] mixedRects = [new(87, 90, 482, 413), new(87, 90, 482, 413), new(36, 104, 1074, 628),
            new(2, 52, 1074, 628), new(318, 319, 406, 185)];
        var mixed = mixedRects.Select((r, i) => Window(i, r) with { WorkArea = smallArea, IsForeground = i == 0 }).ToArray();
        var rescued = TaskLayoutSession.Project(mixed, Manual(mixed));
        Assert(rescued.All(w => w.VisualRect.Intersect(smallArea) == w.VisualRect),
            "one arrange rescues the larger background windows");

        // 有明确并读关系时，被遮住的第二扇窗也需要露出正文。
        var jointReading = new TaskLayoutContext(ExplicitArrange: true, UseWorkingPairs: true,
            Focus: new(mixed[0].Handle, mixed[1].Handle, 3, "recent-switch-pair"),
            PairHints: [new(mixed[0].Handle, mixed[1].Handle, TaskRelation.JointView)]);
        var mixedPlan = TaskLayoutSession.Project(mixed, Manual(mixed, context: jointReading));
        var front = Exposure(mixedPlan.Single(w => w.Handle == mixed[0].Handle), mixedPlan);
        var peer = Exposure(mixedPlan.Single(w => w.Handle == mixed[1].Handle), mixedPlan);
        Assert(mixedPlan.All(w => w.VisualRect.Intersect(smallArea) == w.VisualRect) &&
            front.Visible >= Exposure(mixed[0], mixed).Visible &&
            peer.UsefulWidth > Exposure(mixed[1], mixed).UsefulWidth && peer.AccessWidth > 0,
            "one arrange exposes an explicit reading pair while rescuing the larger background windows");

        // Removing one of the larger background windows used to leave 78 px of overlap.
        var four = new[] { mixed[0], mixed[1], mixed[3], mixed[4] };
        var fourMoves = Manual(four).Moves.ToDictionary(m => m.Window.Handle, m => m.TargetVisualRect);
        var left = fourMoves.GetValueOrDefault(four[0].Handle, four[0].VisualRect);
        var right = fourMoves.GetValueOrDefault(four[1].Handle, four[1].VisualRect);
        Assert(left.Intersect(right).IsEmpty && left.Intersect(smallArea) == left && right.Intersect(smallArea) == right,
            "a fully stacked pair separates on the four-window desktop without pushing either window off screen");
        var smallTopmost = Window(0, new(1600, 820, 260, 200)) with { IsManageable = false, IsTopmost = true };
        var underPair = new[] { smallTopmost, Window(1, new(300, 120, 1200, 760)) with { IsForeground = true },
            Window(2, new(380, 120, 1200, 760)) };
        var fullAssistPlan = LayoutDispatch.Create(LayoutRoute.Smart,
            analyzer.SelectVisibleWorkingSet(underPair, includeStackAccess: true), new(), null, underPair,
            new(UseWorkingPairs: true, Focus: new(2, 3, 3), WindowHints: [new(3, PassiveVisual: true, MediaCompanion: true)]));
        Assert(fullAssistPlan.Moves.Count >= 2 && fullAssistPlan.Groups.Any(g => g.Selected == "working-overlap"),
            "FullAssist applies working-overlap even with a small pinned Topmost widget on screen");
    }

    private static async Task CheckArrangeButtonAsync(MainWindow shell, NeatWin.Windows.WindowManager layout, nint first, nint second)
    {
        var desktop = layout.Capture();
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" &&
            desktop.Any(w => w.IsManageable && w.Handle != first && w.Handle != second))
        {
            Report("SKIP: desktop-wide button test found other applications on the local desktop");
            return;
        }
        var area = desktop.Single(w => w.Handle == first).WorkArea;
        Task OverlapAsync() => Task.Run(() =>
        {
            foreach (var hwnd in new[] { first, second })
                if (!Native.SetWindowPos(hwnd, 0, area.X + 80, area.Y + 90, Math.Min(600, area.Width / 2 - 16),
                    Math.Min(420, area.Height - 100), Native.NoActivate))
                    throw new InvalidOperationException("Could not position the overlapping test windows.");
        });
        await OverlapAsync();
        bool IsFixture(NeatWin.Core.WindowSnapshot w) => w.Handle == first || w.Handle == second;
        bool HasOtherWindows(IEnumerable<NeatWin.Core.WindowSnapshot> windows) =>
            windows.Any(w => !IsFixture(w) && !w.VisualRect.Intersect(area).IsEmpty);
        NeatWin.Core.WindowSnapshot[] Pair() => layout.Capture().Where(IsFixture).ToArray();
        async Task UseBothFixturesAsync()
        {
            // 一次切换只说明交接，允许保留叠放；来回使用同一对窗口才是本用例要覆盖的并看信号。
            foreach (var handle in new[] { second, first, second, first })
            {
                await WaitAsync("fixture owns real foreground", () =>
                {
                    if (Native.GetForegroundWindow() == handle) return true;
                    Native.SetForegroundWindow(handle);
                    return false;
                });
                var window = Pair().Single(w => w.Handle == handle);
                // Model the missing human input at the current monotonic time. Native focus
                // events still drive the ordinary workspace scheduler and submission guards.
                var now = Environment.TickCount64;
                shell.LayoutFocus.Visit(handle, window.ProcessId, now);
                shell.LayoutFocus.Interact(handle, window.ProcessId, now);
                await Task.Delay(180);
            }
        }
        await UseBothFixturesAsync();
        shell.ShowShell();
        await WaitAsync("workbench owns input before manual arrangement", () =>
            Native.GetForegroundWindow() == new WindowInteropHelper(shell).Handle);
        static OcclusionMetrics.Exposure Exposure(NeatWin.Core.WindowSnapshot w, IReadOnlyList<NeatWin.Core.WindowSnapshot> windows) =>
            IntentLayoutPlanner.ScreenExposure(w.VisualRect, windows.Where(c => c.ZOrder < w.ZOrder).Select(c => c.VisualRect),
                w.WorkArea, w.Dpi);
        var initialDesktop = layout.Capture();
        var before = initialDesktop.Where(IsFixture).ToArray();
        Assert(before.Length == 2 && before.All(w => w.IsManageable) &&
            before[0].VisualRect.Intersect(before[1].VisualRect).Area > .90 * before[1].VisualRect.Area,
            "two native windows start almost completely covered");
        var initiallyCovered = Exposure(before[1], initialDesktop);
        var hadOtherWindows = HasOtherWindows(initialDesktop);
        bool Improved()
        {
            var current = layout.Capture();
            var pair = current.Where(IsFixture).ToArray();
            if (pair.Length != 2 || !pair.Any(w => before.Any(old => old.Handle == w.Handle && !WindowStateRules.Near(old.VisualRect, w.VisualRect))))
                return false;
            // A readable reference can share an edge with the foreground window. Check what a
            // person can actually see and click after the native moves have settled.
            bool fixturesOnly = !hadOtherWindows && !HasOtherWindows(current);
            var exposure = pair.Select(w => Exposure(w, current)).ToArray();
            return exposure.Min(e => e.Visible) >= Math.Max(fixturesOnly ? .50 : 0, initiallyCovered.Visible + .15) &&
                exposure.Min(e => e.AccessWidth) >= 80 * pair[1].Dpi / 96.0;
        }
        var arrange = (Button)shell.FindName("ArrangeButton");
        var undo = (Button)shell.FindName("UndoArrangeButton");
        var status = (TextBlock)shell.FindName("StatusText");
        var messages = new HashSet<string>();
        arrange.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        try
        {
            await WaitAsync("manual Smart improves exposure of real windows through the footer", () =>
            {
                if (status.Text.Length != 0) messages.Add(status.Text);
                return undo.IsEnabled && Improved();
            }, 8000);
        }
        catch (TimeoutException ex)
        {
            var observations = layout.Capture().Select(w => $"{w.Handle}: {w.VisualRect} movable={w.IsManageable} z={w.ZOrder} title={Native.Title(w.Handle)}");
            throw new TimeoutException($"{ex.Message}. Work area {area}, targets {first}/{second}, " +
                $"undo={undo.IsEnabled}. {string.Join(" | ", messages)}. {string.Join(" | ", observations)}", ex);
        }
        undo.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await WaitAsync("footer undo restores both overlapping windows", () => !undo.IsEnabled && before.All(w =>
            Pair().Any(a => a.Handle == w.Handle && WindowStateRules.Near(a.VisualRect, w.VisualRect))), 8000);

        await UseBothFixturesAsync();
        shell.ShowShell();
        await WaitAsync("workbench owns input before the second manual arrangement", () =>
            Native.GetForegroundWindow() == new WindowInteropHelper(shell).Handle);
        var beforeHotkey = Pair();
        arrange.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await WaitAsync("a second arrangement creates a real undo operation for the new shortcut", () =>
            undo.IsEnabled && Pair().Any(w => beforeHotkey.Any(old => old.Handle == w.Handle && !WindowStateRules.Near(old.VisualRect, w.VisualRect))), 8000);
        using (var shortcutDesktop = new DesktopIntegration(shell, shell.Manager))
        using (var probe = new HwndSource(new HwndSourceParameters("Shortcut registration probe", 1, 1)
        {
            WindowStyle = unchecked((int)0x80000000)
        }))
        {
            shortcutDesktop.ActionRequested += async action => await shell.OnDesktopActionAsync(action);
            shortcutDesktop.ApplyHotkeys(new() { ["recover"] = "Ctrl+Shift+F22", ["undoLayout"] = "Ctrl+Shift+F24" });
            bool legacyFree = Native.RegisterHotKey(probe.Handle, 1, 6, 0x85); // F22
            if (legacyFree) Native.UnregisterHotKey(probe.Handle, 1);
            Assert(legacyFree, "the previously configured bulk restore hotkey is not registered");
            bool newFree = Native.RegisterHotKey(probe.Handle, 2, 6, 0x87); // F24
            if (newFree) Native.UnregisterHotKey(probe.Handle, 2);
            Assert(!newFree, "Windows actually reserves the configured undo arrangement chord");
            Assert(Native.PostMessage(new WindowInteropHelper(shell).Handle, 0x0312, 1, (nint)((0x87 << 16) | 6)),
                "dispatch a registered undo hotkey through WM_HOTKEY");
            await WaitAsync("the new global hotkey undoes the real arrangement", () => !undo.IsEnabled && beforeHotkey.All(w =>
                Pair().Any(a => a.Handle == w.Handle && WindowStateRules.Near(a.VisualRect, w.VisualRect))), 8000);
        }
        var modes = ((Panel)shell.FindName("FooterModes")).Children.OfType<RadioButton>().ToArray();
        RadioButton Mode(AutomaticLayoutMode mode) => modes.Single(b => Equals(b.Tag, mode.ToString()));
        shell.ShowShell();
        await WaitAsync("workbench owns input before enabling automation", () =>
            Native.GetForegroundWindow() == new WindowInteropHelper(shell).Handle);
        var whileEditingSettings = Pair();
        Mode(AutomaticLayoutMode.AutoFullAssist).IsChecked = true;
        await Task.Delay(1350);
        Assert(Pair().All(w => whileEditingSettings.Any(p => p.Handle == w.Handle && WindowStateRules.Near(p.VisualRect, w.VisualRect))),
            "automatic mode leaves external geometry alone while the workbench owns focus");
        await UseBothFixturesAsync();
        try { await WaitAsync("automatic mode opens up the two covered task windows", Improved, 8000); }
        catch (TimeoutException ex)
        {
            var frames = Pair();
            var focus = shell.LayoutFocus.Resolve(frames, Environment.TickCount64);
            var recent = shell.SnapshotHistory.BeginCapture();
            shell.SnapshotHistory.EndCapture(recent);
            var decisions = recent.PastDecisions.TakeLast(4).Select(e => $"{e.Observation.Trigger}/{e.Observation.Outcome} " +
                $"{e.Observation.Signals?.FocusEvidence} {string.Join(",", e.Observation.Groups.Select(g => g.Selected))} " +
                string.Join(",", e.Observation.ApplyNotes));
            throw new TimeoutException($"{ex.Message}; foreground={Native.GetForegroundWindow()}, task={focus}, " +
                $"frames={string.Join(" | ", frames.Select(w => $"{w.Handle} {w.VisualRect}"))}, status={status.Text}, decisions={string.Join(" | ", decisions)}", ex);
        }
        var stable = Pair();
        await Task.Delay(1250);
        Assert(Pair().All(a => stable.Any(w => a.Handle == w.Handle && WindowStateRules.Near(a.VisualRect, w.VisualRect))),
            "automatic arrangement settles without reacting to its own native moves");
        await UseBothFixturesAsync();
        await OverlapAsync();
        await WaitAsync("automatic mode responds to actual external window moves", Improved, 8000);
        Mode(AutomaticLayoutMode.Off).IsChecked = true;
        Report("PASS: manual and automatic arrangement expose overlapping native windows, and undo restores their positions");
    }

    private static async Task CheckFooterModesAsync(MainWindow shell, StateStore store, string output)
    {
        var group = (Panel)shell.FindName("FooterModes");
        var buttons = group.Children.OfType<RadioButton>().ToArray();
        var footer = (Border)shell.FindName("DesktopFooter");
        var undo = (Button)shell.FindName("UndoArrangeButton");
        Rect Bounds(FrameworkElement element) => element.TransformToAncestor(footer).TransformBounds(new Rect(element.RenderSize));
        var snapshot = (Button)shell.FindName("SnapshotButton");
        Assert(buttons.Length == 3 && buttons.All(b => b.IsVisible) && Bounds(group).Right <= Bounds(snapshot).Left &&
            Bounds(snapshot).Right <= Bounds(undo).Left,
            "all three mode choices fit to the left of the desktop commands at minimum width");
        Assert(buttons[0].IsChecked == true && shell.Icon is not null, "the workbench starts in manual mode with its application icon");
        var settingsPath = Path.Combine(store.DirectoryPath, "Layout", "settings.json");
        foreach (var mode in new[] { AutomaticLayoutMode.Standard, AutomaticLayoutMode.AutoFullAssist, AutomaticLayoutMode.Off })
        {
            var option = buttons.Single(b => (string)b.Tag == mode.ToString());
            var selection = (ISelectionItemProvider)new RadioButtonAutomationPeer(option).GetPattern(PatternInterface.SelectionItem)!;
            selection.Select();
            await WaitAsync("footer applies and saves " + mode, () => option.IsChecked == true &&
                new NeatWin.App.SettingsStore(settingsPath).LoadAutomaticLayoutMode() == mode);
            Assert(buttons.Count(b => b.IsChecked == true) == 1, "only " + mode + " is selected in the footer");
            if (mode == AutomaticLayoutMode.Standard)
            {
                shell.UpdateLayout();
                Capture(shell, Path.Combine(output, "footer-standard.png"));
                var reopened = new MainWindow(new StateStore(store.DirectoryPath), testMode: true);
                try
                {
                    await reopened.InitializeAsync();
                    var savedGroup = (Panel)reopened.FindName("FooterModes");
                    Assert(savedGroup.Children.OfType<RadioButton>().Single(b => b.IsChecked == true).Tag.Equals(mode.ToString()),
                        "a fresh workbench restores the saved mode without visiting settings");
                }
                finally { reopened.Cleanup(); reopened.Close(); }
            }
        }
    }

    private static async Task CheckHotkeyDraftAsync(MainWindow shell, StateStore store)
    {
        var pin = (TextBox)shell.FindName("PinKeyBox");
        var show = (TextBox)shell.FindName("ShowKeyBox");
        var apply = (Button)shell.FindName("ApplyKeysButton");
        var originalPin = pin.Text;
        var originalShow = show.Text;
        var undoKey = (TextBox)shell.FindName("UndoKeyBox");
        Assert(shell.FindName("RecoverKeyBox") is null && undoKey.IsVisible && string.IsNullOrEmpty(undoKey.Text),
            "shortcut page removes bulk recovery and exposes unbound undo arrangement");
        using var desktop = new DesktopIntegration(shell, shell.Manager);
        // Use an isolated chord to exercise the same WM_HOTKEY route as a binding already owned by WinWindow.
        const string probe = "Ctrl+Shift+F23";
        desktop.ApplyHotkeys(new() { ["pin"] = probe });
        pin.Focus();
        Assert(Native.PostMessage(new WindowInteropHelper(shell).Handle, 0x0312, 1, (nint)((0x86 << 16) | 6)), "registered chord reaches the window");
        await WaitAsync("an already registered chord can be recorded in a focused editor", () => pin.Text == probe);
        pin.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(pin)!, Environment.TickCount, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Assert(pin.Text == originalPin, "Escape restores the applied shortcut");
        show.Focus(); shell.CaptureRegisteredHotkey(originalPin);
        apply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert(store.Preferences.Hotkeys["show"] == originalShow, "a duplicate does not replace the working shortcut map");
        pin.Focus(); shell.CaptureRegisteredHotkey(originalShow);
        apply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var saved = new StateStore(store.DirectoryPath).Preferences.Hotkeys;
        Assert(saved["show"] == originalPin && saved["pin"] == originalShow, "two shortcuts can be swapped and saved together");
        show.Text = originalShow; pin.Text = originalPin;
        apply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        undoKey.Focus(); shell.CaptureRegisteredHotkey(originalShow);
        apply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert(string.IsNullOrEmpty(store.Preferences.Hotkeys["undoLayout"]), "undo shortcut participates in existing duplicate validation");
        undoKey.Focus(); shell.CaptureRegisteredHotkey("Ctrl+Shift+F24");
        apply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert(new StateStore(store.DirectoryPath).Preferences.Hotkeys["undoLayout"] == "Ctrl+Shift+F24",
            "new undo shortcut can be recorded and persisted");
        ((Button)shell.FindName("ResetKeysButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert(undoKey.Text == "" && store.Preferences.Hotkeys["undoLayout"] == "Ctrl+Shift+F24",
            "filling defaults clears the undo draft without changing the applied map");
        apply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var defaults = new StateStore(store.DirectoryPath).Preferences.Hotkeys;
        Assert(!defaults.ContainsKey("recover") && defaults["undoLayout"] == "",
            "applying defaults removes the new undo binding and never restores the bulk recovery binding");
    }

    private static async Task CheckHoverPreviewAsync(MainWindow shell, WindowItem item)
    {
        shell.ShowShell();
        nint own = new WindowInteropHelper(shell).Handle;
        await WaitAsync("workbench has focus before hover preview", () => Native.GetForegroundWindow() == own);
        var row = await FindRowAsync(shell, item);
        long originalStyle = Native.Style(item.Hwnd);
        bool originalTopmost = Native.IsTopmost(item.Hwnd);

        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseEnterEvent });
        await Task.Delay(120);
        Assert(!shell.IsHoverPreviewVisible, "hover preview waits for the 350 ms dwell");
        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseLeaveEvent });
        await Task.Delay(400);
        Assert(!shell.IsHoverPreviewVisible, "leaving before the dwell cancels the preview");

        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseEnterEvent });
        await WaitAsync("hover preview appears after the dwell", () => shell.IsHoverPreviewVisible, 2000);
        nint outlineHwnd = shell.HoverPreviewHandle;
        bool Aligned() => Native.TryGetFrameBounds(item.Hwnd, out var targetRect) &&
            Native.GetWindowRect(outlineHwnd, out var outline) &&
            outline.Left == targetRect.Left - 5 && outline.Top == targetRect.Top - 5 &&
            outline.Right == targetRect.Right + 5 && outline.Bottom == targetRect.Bottom + 5;
        await WaitAsync("hover outline matches the target's screen pixels", Aligned);
        Assert(Native.GetForegroundWindow() == own &&
            (Native.Style(outlineHwnd) & (Native.Transparent | Native.NoActivateStyle)) ==
                (Native.Transparent | Native.NoActivateStyle),
            "hover outline does not take focus or intercept mouse input");
        Assert(Native.Style(item.Hwnd) == originalStyle && Native.IsTopmost(item.Hwnd) == originalTopmost,
            "hover preview does not modify the target window");

        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseLeaveEvent });
        await WaitAsync("leaving the row hides its hover outline", () => !shell.IsHoverPreviewVisible);

        Assert(Native.SetForegroundWindow(item.Hwnd), "fixture can take foreground before inactive-workbench hover");
        await WaitAsync("fixture is foreground while workbench remains visible", () => Native.GetForegroundWindow() == item.Hwnd);
        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseEnterEvent });
        await WaitAsync("hover preview also works over an inactive workbench", () => shell.IsHoverPreviewVisible, 2000);
        Assert(Native.GetForegroundWindow() == item.Hwnd,
            "hover preview never activates the workbench or the outlined window");
        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseLeaveEvent });
        await WaitAsync("inactive-workbench hover outline is dismissed on leave", () => !shell.IsHoverPreviewVisible);
        shell.ShowShell();

        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseEnterEvent });
        await WaitAsync("hover preview is visible before minimizing", () => shell.IsHoverPreviewVisible, 2000);
        shell.WindowState = WindowState.Minimized;
        await WaitAsync("minimizing the workbench immediately hides hover preview", () => !shell.IsHoverPreviewVisible);
        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseLeaveEvent });
        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseEnterEvent });
        await Task.Delay(400);
        Assert(!shell.IsHoverPreviewVisible, "a pending hover callback cannot reopen the preview while minimized");
        shell.ShowShell();
        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseLeaveEvent });
        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseEnterEvent });
        await WaitAsync("hover preview works again after restoring the workbench", () => shell.IsHoverPreviewVisible, 2000);
        row.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = Mouse.MouseLeaveEvent });
        await WaitAsync("restored hover preview closes on leave", () => !shell.IsHoverPreviewVisible);
    }

    private static async Task CheckLaunchButtonAsync(MainWindow shell, StateStore store, string output)
    {
        string name = "wwl" + Guid.NewGuid().ToString("N")[..8];
        string path = Path.Combine(output, name + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), path);
        var rule = new WindowRule { Title = "Launch button fixture", ProcessPath = path };
        store.Preferences.Rules.Add(rule);
        try
        {
            await shell.Manager.RefreshAsync();
            var pending = shell.Manager.Items.Single(item => item.RuleId == rule.Id);
            await WaitAsync("the saved executable has a launch button", () => pending.CanLaunch);
            var row = await FindRowAsync(shell, pending);
            var launch = (Button)row.FindName("LaunchButton");
            Assert(launch.IsVisible, "the play button occupies the waiting card's avatar slot");
            launch.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("the play button actually starts the saved executable", () => !Native.CanLaunchApplication(path), 5000);
            Assert(!pending.CanLaunch && !launch.IsVisible, "a running executable cannot be launched again from the same card");
        }
        finally
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    Stop(process);
                    await process.WaitForExitAsync();
                }
            }
            store.Preferences.Rules.Remove(rule);
            await shell.Manager.RefreshAsync();
            File.Delete(path);
        }
    }

    private static async Task CheckUnpinInputAsync(MainWindow shell, WindowItem source, nint toolbar, Native.Rect work,
        string output, List<Process> processes)
    {
        var clicked = await FixtureAsync(output, false);
        processes.Add(clicked.Process);
        var other = await FixtureAsync(output, false);
        processes.Add(other.Process);
        WindowItem? otherItem = null;
        try
        {
            if (!Native.GetWindowRect(source.Hwnd, out var sourceBounds))
                throw new InvalidOperationException("Cannot read the unpin fixture bounds.");
            int left = sourceBounds.Right - 96;
            int width = Math.Min(240, work.Right - left - 8);
            int top = sourceBounds.Top + 50;
            Assert(width >= 150 && await Task.Run(() =>
                Native.SetWindowPos(clicked.Hwnd, 0, left, top, width, 160, Native.NoActivate) &&
                Native.SetWindowPos(other.Hwnd, 0, work.Left + 12, work.Top + 12, 180, 160, Native.NoActivate)),
                "place the clicked fixture across the old window edge with an exposed client area");
            otherItem = shell.Manager.SelectTarget(other.Hwnd);
            Native.SetForegroundWindow(other.Hwnd);
            await WaitAsync("the other fixture is foreground before its initial pin", () => Native.GetForegroundWindow() == other.Hwnd);
            await shell.Manager.SetPinAsync(otherItem, true);
            Native.SetForegroundWindow(source.Hwnd);
            await WaitAsync("the overlapping fixture is foreground before its initial pin", () => Native.GetForegroundWindow() == source.Hwnd);
            await shell.Manager.SetPinAsync(source, true);
            Native.SetForegroundWindow(clicked.Hwnd);
            await WaitAsync("the exposed fixture is already in the foreground", () => Native.GetForegroundWindow() == clicked.Hwnd);

            bool nativeInput = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";
            if (nativeInput) shell.EnableNativeUnpinInputForTest();
            await shell.ExecuteRowAsync(source, "pin");
            await shell.ExecuteRowAsync(otherItem, "pin");
            Assert(!Native.IsTopmost(other.Hwnd) && !Native.IsTopmost(source.Hwnd) &&
                Native.GetForegroundWindow() == clicked.Hwnd &&
                Native.CoversForegroundAfterUnpin(source.Identity!, clicked.Hwnd) &&
                !Native.CoversForegroundAfterUnpin(otherItem.Identity!, clicked.Hwnd),
                "two consecutive pin changes leave the first unpinned window overlapping the same foreground");

            if (!nativeInput)
            {
                shell.ObserveUnpinClickForTest(clicked.Hwnd);
                await WaitAsync("consecutive toggles preserve the first window's click correction", ClickRevealedTarget);
                return;
            }

            // CI 使用专用桌面，走 SendInput 和产品鼠标钩子。普通本地自测不挪真实鼠标。
            Assert(Native.GetCursorPos(out var previous), "save the desktop cursor before sending input");
            try
            {
                var point = new Native.Point { X = left + width - 28, Y = top + 90 };
                Assert(Native.SendClickForTest(point, clicked.Hwnd), "send a Win32 left click to the exposed client area");
                await WaitAsync("the production mouse hook observes the sent click and the foreground rises without reactivation",
                    () => shell.LastUnpinClickForTest == clicked.Hwnd && ClickRevealedTarget());
                Report("PASS: end-to-end Win32 mouse input after consecutive pin toggles");
            }
            finally { Native.SetCursorPos(previous.X, previous.Y); }

            bool ClickRevealedTarget() => Native.GetForegroundWindow() == clicked.Hwnd &&
                Native.IsAbove(clicked.Hwnd, toolbar) && Native.IsAbove(toolbar, source.Hwnd) &&
                !Native.IsTopmost(clicked.Hwnd);
        }
        finally
        {
            if (otherItem is not null && shell.Manager.Items.Contains(otherItem)) await shell.Manager.RemoveAsync(otherItem);
            Stop(other.Process);
            Stop(clicked.Process);
            await Task.WhenAll(other.Process.WaitForExitAsync(), clicked.Process.WaitForExitAsync());
        }
    }


    private static async Task CheckTitleToolbarVisibilityAsync(MainWindow shell, WindowItem chosen, nint secondHwnd, StateStore store)
    {
        var box = (CheckBox)shell.FindName("ShowTitleToolbarsBox");
        var settings = (ToggleButton)shell.FindName("SettingsButton");
        var nav = (ListBox)shell.FindName("SettingsNav");
        bool nativeInput = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

        async Task<ContextMenu> OpenToolbarMenu(WindowItem item)
        {
            Native.SetForegroundWindow(item.Hwnd);
            await WaitAsync("target is foreground for toolbar context menu", () =>
                Native.GetForegroundWindow() == item.Hwnd && shell.HasTitleOverlay(item));
            shell.OnDesktopWindowsChanged(foreground: true);
            nint handle = shell.GetTitleOverlayHandle(item);
            var toolbar = (Border)Application.Current.Windows.Cast<Window>()
                .Single(w => new WindowInteropHelper(w).Handle == handle).Content;
            var menu = toolbar.ContextMenu;
            Assert(menu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).SequenceEqual(
                new[] { UiText.Get("Close"), UiText.Get("CloseTitleToolbarPermanently"), UiText.Get("RemoveWindow") }),
                "toolbar right-click menu exposes distinct local close, global close, and removal actions");
            if (nativeInput)
            {
                // 专用 CI 桌面验证真实右键；普通本地自测只打开 WPF 菜单，不移动用户鼠标。
                Assert(Native.GetCursorPos(out var previous) && Native.GetWindowRect(handle, out _), "read toolbar bounds and cursor");
                try
                {
                    if (!Native.GetWindowRect(handle, out var bounds)) throw new InvalidOperationException("Toolbar disappeared.");
                    var point = new Native.Point { X = bounds.Left + (bounds.Right - bounds.Left) / 2, Y = bounds.Top + (bounds.Bottom - bounds.Top) / 2 };
                    // 模拟真实用户先移到另一扇浮条、再按鼠标的时序，让 WPF/HWND 完成鼠标进入与命中更新。
                    Assert(Native.SetCursorPos(point.X, point.Y), "move the pointer onto the target toolbar");
                    await Task.Delay(180);
                    await shell.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    bool rightReleased = false;
                    int downs = 0, ups = 0, contexts = 0;
                    var source = HwndSource.FromHwnd(handle)!;
                    HwndSourceHook raw = (nint hwnd, int message, nint wp, nint lp, ref bool handled) =>
                    {
                        if (message is 0x0204 or 0x00A4) downs++;
                        if (message is 0x0205 or 0x00A5) ups++;
                        if (message == 0x007B) contexts++;
                        return 0;
                    };
                    MouseButtonEventHandler observed = (_, e) => rightReleased |= e.ChangedButton == MouseButton.Right;
                    source.AddHook(raw);
                    toolbar.AddHandler(Mouse.PreviewMouseUpEvent, observed, handledEventsToo: true);
                    try
                    {
                        Assert(Native.SendClickForTest(point, handle, right: true), "send a real Win32 right click to the quick toolbar");
                        await WaitAsync("right click opens the actual context menu", () => (rightReleased || ups > 0) && menu.IsOpen);
                        if (!rightReleased)
                            Report("PASS: the native context-menu path opens the toolbar menu when WPF does not route the right release");
                    }
                    catch (TimeoutException ex)
                    {
                        throw new TimeoutException($"{ex.Message}; native down/up/context={downs}/{ups}/{contexts}, right release={rightReleased}, menu open={menu.IsOpen}, capture={Mouse.Captured}, directly over={Mouse.DirectlyOver}, bar={handle}, target={item.Hwnd}, foreground={Native.GetForegroundWindow()}", ex);
                    }
                    finally { source.RemoveHook(raw); toolbar.RemoveHandler(Mouse.PreviewMouseUpEvent, observed); }
                }
                finally { Native.SetCursorPos(previous.X, previous.Y); }
            }
            else
            {
                menu.PlacementTarget = toolbar;
                menu.IsOpen = true;
            }
            return menu;
        }

        async Task ChooseToolbarAction(WindowItem item, int actionIndex)
        {
            var menu = await OpenToolbarMenu(item);
            menu.Items.OfType<MenuItem>().ElementAt(actionIndex).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            // 等上一菜单关闭和释放捕获后再进行下一次原生右键，不把弹层的正常退场时间算成新点击。
            await shell.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await WaitAsync("the previous toolbar menu releases input", () => !menu.IsOpen && Mouse.Captured is null);
        }

        async Task RestoreFromRow(WindowItem item)
        {
            shell.ShowShell();
            var row = await FindRowAsync(shell, item);
            var card = (Border)row.FindName("CardFrame");
            var menu = card.ContextMenu;
            menu.PlacementTarget = card;
            menu.IsOpen = true;
            var restore = (MenuItem)row.FindName("RestoreToolbarItem");
            await WaitAsync("management list context menu offers local toolbar recovery", () => menu.IsOpen && restore.Visibility == Visibility.Visible);
            restore.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            await WaitAsync("restoring from the managed row shows the toolbar again", () => shell.HasTitleOverlay(item));
        }

        async Task SetGlobal(bool enabled)
        {
            shell.ShowShell();
            if (settings.IsChecked != true) settings.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            nav.SelectedItem = nav.Items.OfType<ListBoxItem>().Single(i => Equals(i.Tag, "WindowManagementSection"));
            shell.UpdateLayout();
            Assert(box.IsVisible, "global toolbar toggle is on the window management page");
            box.IsChecked = enabled;
            box.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitAsync("global toolbar setting persists on disk", () =>
                store.Preferences.ShowTitleToolbars == enabled &&
                new StateStore(store.DirectoryPath).Preferences.ShowTitleToolbars == enabled);
            settings.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }

        await ChooseToolbarAction(chosen, 0);
        shell.OnDesktopWindowsChanged(foreground: true);
        await shell.Manager.RefreshAsync();
        Native.ShowWindowAsync(chosen.Hwnd, Native.Minimized);
        await WaitAsync("temporarily dismissed target minimizes", () => Native.IsIconic(chosen.Hwnd));
        Native.ShowWindowAsync(chosen.Hwnd, Native.Restore);
        await WaitAsync("temporarily dismissed target restores", () => Native.IsRestoredWindow(chosen.Hwnd, false));
        await shell.Manager.RefreshAsync();
        await Task.Delay(500);
        Assert(!shell.HasTitleOverlay(chosen) && shell.GetTitleOverlayHandle(chosen) == 0 &&
            store.Preferences.ShowTitleToolbars && chosen.IsManaged && Native.IsWindow(chosen.Hwnd),
            "local close survives repeated refreshes, does not disable the global setting, and keeps the target managed");
        await RestoreFromRow(chosen);

        await SetGlobal(false);
        Assert(!shell.HasTitleOverlay(chosen) && shell.GetTitleOverlayHandle(chosen) == 0,
            "turning off the global setting immediately removes an existing title toolbar");
        await shell.AddTargetAsync(secondHwnd, pin: false);
        var peer = shell.Manager.Items.Single(w => w.Hwnd == secondHwnd);
        Native.ShowWindowAsync(peer.Hwnd, Native.Restore);
        await WaitAsync("new target becomes a normal window", () => Native.IsRestoredWindow(peer.Hwnd, false));
        var work = new Native.MonitorInfo();
        Assert(Native.GetMonitorInfo(Native.MonitorFromWindow(peer.Hwnd, 2), ref work), "read the second target work area");
        Assert(Native.SetWindowPos(peer.Hwnd, 0, work.Work.Right - 310, work.Work.Bottom - 230, 300, 200, Native.NoActivate | 4),
            "place the peer away from the chosen target title bar");
        await shell.Manager.SetOpacityAsync(peer, 62);
        await shell.Manager.SetPinAsync(peer, true, updateRule: false);
        await Task.Delay(500);
        Assert(!shell.HasTitleOverlay(peer) && shell.GetTitleOverlayHandle(peer) == 0 &&
            peer.IsManaged && Native.IsTopmost(peer.Hwnd) && peer.Opacity == 62,
            "new windows have no toolbar while disabled but ordinary window management still works");
        await shell.ExecuteRowAsync(chosen, "collapseIcon");
        await WaitAsync("recovery icon still works with global title toolbars disabled", () =>
            chosen.IsIconCollapsed && shell.HasCollapsedIconOverlay(chosen) && !shell.HasTitleOverlay(chosen));
        await shell.ExecuteRowAsync(chosen, "expandIcon");
        await WaitAsync("recovery still opens the target without recreating the disabled toolbar", () =>
            !chosen.IsIconCollapsed && Native.IsWindowVisible(chosen.Hwnd) &&
            !shell.HasCollapsedIconOverlay(chosen) && !shell.HasTitleOverlay(chosen));

        await SetGlobal(true);
        await WaitAsync("re-enabling shows both existing and newly managed window toolbars", () =>
            shell.HasTitleOverlay(chosen) && shell.HasTitleOverlay(peer));
        await ChooseToolbarAction(chosen, 0);
        // 全局开关不覆盖单窗口主动关闭；只有恢复、移出重挂或进程退出才解除这项临时决定。
        await ChooseToolbarAction(peer, 1);
        await WaitAsync("permanent toolbar close saves the same global switch and hides all title toolbars", () =>
            box.IsChecked == false && !new StateStore(store.DirectoryPath).Preferences.ShowTitleToolbars &&
            shell.GetTitleOverlayHandle(chosen) == 0 && shell.GetTitleOverlayHandle(peer) == 0);
        Assert(chosen.IsManaged && peer.IsManaged && Native.IsTopmost(peer.Hwnd),
            "permanent close does not unpin or unmanage any target");
        await SetGlobal(true);
        await WaitAsync("re-enabling respects the previously dismissed window", () =>
            shell.HasTitleOverlay(peer) && !shell.HasTitleOverlay(chosen));
        await RestoreFromRow(chosen);

        await ChooseToolbarAction(peer, 2);
        await WaitAsync("toolbar removal restores ordinary managed state without closing the app", () =>
            !peer.IsManaged && !Native.IsTopmost(peer.Hwnd) && Native.IsWindowVisible(peer.Hwnd) &&
            Native.IsWindow(peer.Hwnd) && shell.GetTitleOverlayHandle(peer) == 0 &&
            ((Native.Style(peer.Hwnd) & Native.Layered) == 0 ||
                Native.GetLayeredWindowAttributes(peer.Hwnd, out _, out byte alpha, out _) && alpha == 255));
        Assert(shell.HasTitleOverlay(chosen) && store.Preferences.ShowTitleToolbars,
            "removing one target leaves the other toolbar and global setting enabled");
    }

    private static async Task CheckTitleBarOverlayAndLaunchAsync(MainWindow shell, WindowItem chosen, StateStore store, string output, List<Process> processes)
    {
        if (Native.IsTopmost(chosen.Hwnd)) await shell.Manager.SetPinAsync(chosen, false, updateRule: false);
        shell.Manager.SetRemembered(chosen, true);
        await shell.Manager.SetOpacityAsync(chosen, 80);
        var opacityRule = store.Preferences.Rules.Single(rule => rule.Id == chosen.RuleId);
        Native.ShowWindowAsync(chosen.Hwnd, Native.Maximized);
        await WaitAsync("fixture is maximized before collapsing", () => Native.GetPlacement(chosen.Hwnd).ShowCmd == Native.Maximized);
        Native.SetForegroundWindow(chosen.Hwnd);
        await WaitAsync("managed window shows its top-left 3-button overlay", () => shell.HasTitleOverlay(chosen), 2500);
        nint barHwnd = shell.GetTitleOverlayHandle(chosen);
        Assert(barHwnd != 0 && Native.IsWindowVisible(barHwnd) &&
            (Native.Style(barHwnd) & (Native.ToolWindow | Native.NoActivateStyle | Native.Transparent)) == (Native.ToolWindow | Native.NoActivateStyle) &&
            Native.IsTopmost(barHwnd) == Native.IsTopmost(chosen.Hwnd),
            "title-bar overlay is interactive, tool-window scoped, and non-activating");

        var toolbar = (Border)Application.Current.Windows.Cast<Window>()
            .Single(window => new WindowInteropHelper(window).Handle == barHwnd).Content;
        var toolbarButtons = ((Panel)toolbar.Child).Children;
        var collapseButton = toolbarButtons.OfType<Button>().Single();
        var pinButton = (ToggleButton)toolbarButtons[1];
        var opacityButton = (ToggleButton)toolbarButtons[2];
        var pinPath = (System.Windows.Shapes.Path)((Viewbox)pinButton.Content).Child;
        var pinGlyph = pinPath.Data;
        chosen.Changed(nameof(chosen.Opacity));
        Assert(pinGlyph.IsFrozen && ReferenceEquals(pinGlyph, pinPath.Data),
            "a refresh with unchanged button state reuses the frozen pin geometry");
        Assert(opacityButton.Content is Viewbox { Child: System.Windows.Shapes.Path } &&
            opacityButton.ToolTip is string tip && !tip.Contains('%'), "the toolbar opacity button displays only its icon");
        bool ToolbarConsumesRelease(int horizontalDelta, bool shouldDrag)
        {
            int timestamp = Environment.TickCount;
            collapseButton.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, timestamp, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent });
            Assert(shell.MovePressedTitleOverlayForTest(chosen, horizontalDelta) == shouldDrag && toolbar.Cursor == Cursors.Arrow,
                "the toolbar applies a horizontal threshold and keeps the normal pointer");
            var released = new MouseButtonEventArgs(Mouse.PrimaryDevice, timestamp + 15, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseUpEvent };
            collapseButton.RaiseEvent(released);
            return released.Handled;
        }
        Assert(!ToolbarConsumesRelease(1, false) && ToolbarConsumesRelease(18, true),
            "a click with slight movement reaches the button and a quick horizontal drag consumes its release");
        shell.MoveTitleOverlayForTest(chosen, int.MinValue);

        if (!Native.GetWindowRect(barHwnd, out var originalBar))
            throw new InvalidOperationException("Cannot read the title toolbar bounds.");
        nint foreground = Native.GetForegroundWindow();
        Assert(shell.MoveTitleOverlayForTest(chosen, 72) &&
            Native.GetWindowRect(barHwnd, out var movedBar) && movedBar.Left == originalBar.Left + 72 &&
            movedBar.Top == originalBar.Top && Native.GetForegroundWindow() == foreground,
            "dragging the toolbar moves only X and keeps foreground focus");
        await Task.Delay(135);
        Assert(Native.GetWindowRect(barHwnd, out var settledBar) &&
            settledBar.Left == originalBar.Left + 72 && settledBar.Top == originalBar.Top,
            "the toolbar keeps its horizontal offset when following the target");
        Assert(shell.MoveTitleOverlayForTest(chosen, int.MaxValue) &&
            Native.GetWindowRect(barHwnd, out var rightBar) && rightBar.Left > settledBar.Left &&
            Native.TryGetFrameBounds(chosen.Hwnd, out var targetFrame) &&
            rightBar.Right <= targetFrame.Right - (int)Math.Round(72 * Native.WindowDpi(chosen.Hwnd) / 96.0) &&
            shell.MoveTitleOverlayForTest(chosen, int.MinValue) &&
            Native.GetWindowRect(barHwnd, out var leftBar) && leftBar.Left == originalBar.Left && leftBar.Top == originalBar.Top,
            "toolbar dragging clamps both ends and leaves room for the window buttons");

        // 制造一次前台窗口已切换但浮条还停在旧层级的状态，直接走桌面事件的处理入口。
        var cover = new Window { Width = 250, Height = 120, ShowInTaskbar = false };
        try
        {
            cover.Show();
            nint coverHwnd = new WindowInteropHelper(cover).Handle;
            Assert(Native.SetWindowPos(coverHwnd, 0, originalBar.Left, originalBar.Top, 240, 100, Native.NoActivate),
                "place a normal foreground window over the toolbar");
            cover.Activate();
            await WaitAsync("cover window takes foreground", () => Native.GetForegroundWindow() == coverHwnd);
            shell.PauseOverlayPollingForTest();
            Assert(Native.SetWindowPos(barHwnd, 0, 0, 0, 0, 0, Native.NoMove | Native.NoSize | Native.NoActivate) &&
                Native.IsAbove(barHwnd, coverHwnd), "leave the toolbar temporarily above the covering window");
            shell.OnDesktopWindowsChanged(foreground: true);
            Assert(Native.IsAbove(coverHwnd, barHwnd) && Native.IsAbove(barHwnd, chosen.Hwnd) &&
                Native.GetForegroundWindow() == coverHwnd &&
                Native.GetWindowRect(barHwnd, out var synced) && Native.NearFrame(synced, originalBar),
                "foreground changes correct only the toolbar Z order before overlay polling resumes");

            await shell.Manager.SetPinAsync(chosen, false);
            Native.SetForegroundWindow(chosen.Hwnd);
            await WaitAsync("target starts in the foreground before the pin click", () => Native.GetForegroundWindow() == chosen.Hwnd);
            Native.SetTopmost(chosen.Hwnd, true);
            Assert(!chosen.Pinned && Native.IsTopmost(chosen.Hwnd), "the target can change topmost before the toolbar refreshes");
            Task opacity = shell.Manager.SetOpacityAsync(chosen, 80);
            chosen.Changed(nameof(chosen.Opacity));
            Assert(chosen.IsBusy && pinButton.IsEnabled, "an opacity operation leaves the toolbar pin click available");
            pinButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            cover.Activate();
            await WaitAsync("another window takes foreground after the queued click", () => Native.GetForegroundWindow() == coverHwnd);
            await opacity;
            await WaitAsync("queued pin click unpins the live target without changing the foreground", () =>
                !chosen.IsBusy && !Native.IsTopmost(chosen.Hwnd) && Native.GetForegroundWindow() == coverHwnd);
            shell.OnDesktopWindowsChanged(foreground: true);
            Assert(Native.IsAbove(chosen.Hwnd, coverHwnd),
                "unpin alone does not move the old target behind the active overlapping window");
            await shell.Manager.SetOpacityAsync(chosen, 0);
            Assert(!Native.CoversForegroundAfterUnpin(chosen.Identity!, coverHwnd),
                "a fully transparent window cannot justify raising the clicked foreground");
            await shell.Manager.SetOpacityAsync(chosen, 80);
            shell.RefreshUnpinDuringForegroundTransitionForTest();
            shell.ObserveUnpinClickForTest(chosen.Hwnd);
            Assert(Native.IsAbove(chosen.Hwnd, coverHwnd), "a click on a different window cannot raise the current foreground");
            shell.ObserveUnpinClickForTest(coverHwnd);
            await WaitAsync("click on the already-focused window brings it in front of the old target and toolbar", () =>
                !chosen.IsBusy && !Native.IsTopmost(chosen.Hwnd) && Native.IsAbove(coverHwnd, barHwnd) &&
                Native.IsAbove(barHwnd, chosen.Hwnd) && Native.GetForegroundWindow() == coverHwnd);
            await shell.Manager.ReinforcePinnedAsync();
            Assert(!chosen.WantsPin && !Native.IsTopmost(chosen.Hwnd), "a completed unpin clears the reinforcement request");
        }
        finally { cover.Close(); }

        Native.ShowWindowAsync(chosen.Hwnd, Native.Restore);
        await WaitAsync("fixture returns to a movable window",
            () => Native.GetPlacement(chosen.Hwnd).ShowCmd == Native.Normal);
        var screen = new Native.MonitorInfo();
        Assert(Native.GetMonitorInfo(Native.MonitorFromWindow(chosen.Hwnd, 2), ref screen), "read the fixture work area");
        const uint noZOrder = 4;
        int x = screen.Work.Left + 40, y = screen.Work.Top + 60;
        int width = (screen.Work.Right - screen.Work.Left) * 2 / 3;
        int height = (screen.Work.Bottom - screen.Work.Top) / 2;
        Assert(await Task.Run(() => Native.SetWindowPos(chosen.Hwnd, 0, x, y, width, height, Native.NoActivate | noZOrder)),
            "position the restored fixture within the work area");
        await CheckUnpinInputAsync(shell, chosen, barHwnd, screen.Work, output, processes);
        bool ToolbarMatchesTrack(int offset) => Native.GetWindowRect(barHwnd, out var bar) &&
            Native.TryGetTitleBarOverlayTrack(chosen.Hwnd, barHwnd, 78, 26, out var track, out _) &&
            bar.Left == track.Left + offset && bar.Top == track.Top;
        await WaitAsync("toolbar reaches the restored fixture before dragging", () => ToolbarMatchesTrack(0));
        Assert(shell.MoveTitleOverlayForTest(chosen, 72), "set a horizontal offset on the restored fixture");
        Assert(Native.GetWindowRect(barHwnd, out var beforeFollow), "read the toolbar position before moving the fixture");
        shell.PauseOverlayPollingForTest();
        Assert(await Task.Run(() => Native.SetWindowPos(chosen.Hwnd, 0, x + 28, y + 16, width, height, Native.NoActivate | noZOrder)),
            "move the real target window without activating it");
        await WaitAsync("a real window location event moves its toolbar with the saved offset while polling is paused", () =>
            Native.GetWindowRect(barHwnd, out var bar) &&
            bar.Left != beforeFollow.Left && bar.Top != beforeFollow.Top && ToolbarMatchesTrack(72));
        if (!Native.GetWindowRect(barHwnd, out var settledBounds))
            throw new InvalidOperationException("Cannot read the settled toolbar bounds.");
        const uint stackOnly = Native.NoMove | Native.NoSize | Native.NoActivate;
        Assert(Native.PositionWindowControl(barHwnd, chosen.Hwnd, settledBounds), "settle the toolbar layer before inserting a helper");
        using (var helper = new HwndSource(new HwndSourceParameters("Hidden toolbar fixture", 1, 1)
        {
            WindowStyle = unchecked((int)0x80000000)
        }))
        {
            Assert(!Native.IsWindowVisible(helper.Handle) &&
                Native.SetWindowPos(helper.Handle, barHwnd, 0, 0, 0, 0, stackOnly) &&
                NeatWin.Windows.NativeMethods.GetWindow(barHwnd, 2) == helper.Handle && Native.IsAbove(helper.Handle, chosen.Hwnd),
                "an invisible helper sits between the toolbar and the target");
            Assert(Native.PositionWindowControl(barHwnd, chosen.Hwnd, settledBounds) &&
                NeatWin.Windows.NativeMethods.GetWindow(barHwnd, 2) == helper.Handle,
                "the invisible helper does not cause an unnecessary toolbar restack");
        }
        Assert(Native.SetWindowPos(barHwnd, chosen.Hwnd, 0, 0, 0, 0, stackOnly) && Native.IsAbove(chosen.Hwnd, barHwnd),
            "the target is temporarily above the toolbar at the end of a move");
        var settledGlyph = pinPath.Data;
        shell.FinishTitleOverlayMoveForTest(chosen);
        Assert(Native.IsAbove(barHwnd, chosen.Hwnd) && Native.GetWindowRect(barHwnd, out var endBounds) &&
            endBounds.Equals(settledBounds) && ReferenceEquals(settledGlyph, pinPath.Data),
            "move end repairs the toolbar layer without polling, changing geometry or redrawing its pin");
        Native.ShowWindowAsync(chosen.Hwnd, Native.Maximized);
        await WaitAsync("fixture returns to maximized before collapse",
            () => Native.GetPlacement(chosen.Hwnd).ShowCmd == Native.Maximized);

        int beforeQuick = shell.DesiredOpacity(chosen);
        shell.ToggleQuickOpacity(chosen);
        await WaitAsync("title-bar opacity button applies 50% preset", () =>
            !chosen.IsBusy && chosen.Opacity == 50 &&
            Native.GetLayeredWindowAttributes(chosen.Hwnd, out _, out byte a, out _) && a == Native.ToAlpha(50));
        await shell.Manager.SetPinAsync(chosen, true);
        Assert(opacityRule.Opacity == beforeQuick, "saving a pin preserves the opacity rule during a quick toggle");
        await shell.Manager.SetPinAsync(chosen, false);
        shell.ToggleQuickOpacity(chosen);
        // 原生透明度先于 UI 操作结束生效。等按钮恢复可操作后再点击收起。
        await WaitAsync("title-bar opacity button restores previous opacity", () =>
            !chosen.IsBusy && chosen.Opacity == beforeQuick &&
            Native.GetLayeredWindowAttributes(chosen.Hwnd, out _, out byte a, out _) && a == Native.ToAlpha(beforeQuick));

        shell.ToggleQuickOpacity(chosen);
        await WaitAsync("the temporary opacity is active before editing", () => !chosen.IsBusy && chosen.Opacity == 50);
        shell.ShowShell();
        var opacityRow = await FindRowAsync(shell, chosen);
        var opacitySlider = (Slider)opacityRow.FindName("OpacitySlider");
        Assert(opacitySlider.Focus(), "focus the slider before changing temporary opacity");
        opacitySlider.Value = 65;
        Assert(shell.DesiredOpacity(chosen) == 65 && chosen.Opacity == 50 &&
            chosen.OpacityBeforeQuickToggle == beforeQuick, "queued manual opacity keeps the baseline until the HWND changes");
        shell.Manager.SetRemembered(chosen, false);
        shell.Manager.SetRemembered(chosen, true);
        opacityRule = store.Preferences.Rules.Single(rule => rule.Id == chosen.RuleId);
        Assert(opacityRule.Opacity == beforeQuick, "saving during a queued manual edit preserves the original opacity");
        await WaitAsync("manual opacity replaces the saved baseline", () =>
            !chosen.IsBusy && chosen.Opacity == 65 && opacityRule.Opacity == 65 && chosen.OpacityBeforeQuickToggle is null);

        await shell.ExecuteRowAsync(chosen, "collapseIcon");
        if (!chosen.IsIconCollapsed)
            Report("Collapse did not settle after the command. Workbench status: " + ((TextBlock)shell.FindName("StatusText")).Text);
        await WaitAsync("ico button parks target and raises enlarged pinned icon overlay", () =>
            chosen.IsIconCollapsed && !Native.IsWindowVisible(chosen.Hwnd) &&
            !shell.HasTitleOverlay(chosen) && shell.HasCollapsedIconOverlay(chosen), 3000);
        nint iconHwnd = shell.GetCollapsedIconOverlayHandle(chosen);
        Assert(iconHwnd != 0 && Native.IsTopmost(iconHwnd) && (Native.Style(iconHwnd) & Native.Layered) == 0,
            "collapsed icon overlay stays topmost as a non-layered window");
        Assert(Native.GetWindowRect(iconHwnd, out var borderBounds), "read the rounded recovery icon bounds");
        int iconWidth = borderBounds.Right - borderBounds.Left, iconHeight = borderBounds.Bottom - borderBounds.Top;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            Assert(Native.UsesSystemOverlayCorners(iconHwnd), "Windows 11 recovery icon requests DWM rounded corners");
        // 独立 HWND 验证旧系统的区域回退。应用区域会禁用 DWM 圆角，因此在单独窗口上测试。
        var fallbackIcon = new Window { WindowStyle = WindowStyle.None, Width = 50, Height = 50, ShowInTaskbar = false };
        try
        {
            nint fallbackHandle = new WindowInteropHelper(fallbackIcon).EnsureHandle();
            int diameter = (int)Math.Round(16 * Native.WindowDpi(iconHwnd) / 96.0);
            Assert(Native.RoundOverlayRegion(fallbackHandle, iconWidth, iconHeight, diameter) &&
                Native.GetOverlayRegionEdgesForTest(fallbackHandle, iconWidth, iconHeight) == (true, true),
                "GDI fallback keeps the rightmost and bottommost straight-edge pixels");
        }
        finally { fallbackIcon.Close(); }

        var second = await FixtureAsync(output, false);
        processes.Add(second.Process);
        await shell.AddTargetAsync(second.Hwnd, pin: false);
        var peer = shell.Manager.Items.Single(row => row.Hwnd == second.Hwnd);
        Native.ShowWindowAsync(peer.Hwnd, Native.Maximized);
        await WaitAsync("second fixture is maximized on the same screen", () => Native.GetPlacement(peer.Hwnd).ShowCmd == Native.Maximized);
        await shell.ExecuteRowAsync(peer, "collapseIcon");
        Assert(shell.HasCollapsedIconOverlay(peer) &&
            Native.GetWindowRect(iconHwnd, out var firstBadge) &&
            Native.GetWindowRect(shell.GetCollapsedIconOverlayHandle(peer), out var secondBadge) &&
            !Native.Overlaps(firstBadge, secondBadge), "two maximized windows get separate visible recovery icons");
        await shell.Manager.RemoveAsync(peer);

        await shell.ExecuteRowAsync(chosen, "expandIcon");
        await WaitAsync("clicking collapsed icon restores the maximized target window", () =>
            !chosen.IsIconCollapsed && !shell.HasCollapsedIconOverlay(chosen) &&
            Native.IsWindowVisible(chosen.Hwnd) && Native.GetPlacement(chosen.Hwnd).ShowCmd == Native.Maximized, 3000);

        Native.ShowWindowAsync(chosen.Hwnd, Native.Restore);
        await WaitAsync("the fixture returns to its normal state", () => Native.IsRestoredWindow(chosen.Hwnd, false));
        // 显示状态和 DWM 边界可能先后更新。先放到已知位置，再等可见边框离开最大化区域。
        Assert(await Task.Run(() => Native.SetWindowPos(chosen.Hwnd, 0, x, y, width, height, Native.NoActivate | noZOrder)),
            "place the restored fixture at the baseline position");
        Native.Rect originalFrame = default;
        await WaitAsync("the normal fixture has settled at the baseline before collapse", () =>
            Native.TryGetFrameBounds(chosen.Hwnd, out originalFrame) &&
            Math.Abs(originalFrame.Left - x) < 24 && Math.Abs(originalFrame.Top - y) < 24 &&
            Math.Abs(originalFrame.Right - (x + width)) < 24 && Math.Abs(originalFrame.Bottom - (y + height)) < 24);
        await shell.ExecuteRowAsync(chosen, "collapseIcon");
        await WaitAsync("the normal fixture collapses", () => chosen.IsIconCollapsed && shell.HasCollapsedIconOverlay(chosen));
        await shell.ExecuteRowAsync(chosen, "expandIcon");
        await WaitAsync("an unmoved icon restores the original normal window geometry", () => !chosen.IsIconCollapsed &&
            Native.TryGetFrameBounds(chosen.Hwnd, out var restored) && Native.NearFrame(restored, originalFrame));

        // 用虚拟桌面的最左边界给半离屏用例留出确定没有显示器的区域。
        int desktopLeft = Native.VirtualDesktopLeft();
        int clippedX = desktopLeft - width / 3;
        Assert(await Task.Run(() => Native.SetWindowPos(chosen.Hwnd, 0, clippedX, y, width, height, Native.NoActivate | noZOrder)),
            "place the fixture partly outside the desktop before collapse");
        await WaitAsync("part of the original frame is outside all displays", () =>
            Native.TryGetFrameBounds(chosen.Hwnd, out var clipped) && clipped.Left < desktopLeft);
        await shell.ExecuteRowAsync(chosen, "collapseIcon");
        await WaitAsync("the partly off-screen fixture collapses", () => chosen.IsIconCollapsed);
        await shell.ExecuteRowAsync(chosen, "expandIcon");
        await WaitAsync("an unmoved icon brings an off-screen window fully back onto the desktop", () =>
            !chosen.IsIconCollapsed && Native.TryGetFrameBounds(chosen.Hwnd, out var recovered) && Native.IsOnDesktop(recovered));

        Assert(await Task.Run(() => Native.SetWindowPos(chosen.Hwnd, 0, x, y, width, height, Native.NoActivate | noZOrder)),
            "return the fixture to the original display before dragging its icon");
        await WaitAsync("the fixture has returned to the original display position", () =>
            Native.TryGetFrameBounds(chosen.Hwnd, out var positioned) && Native.NearFrame(positioned, originalFrame));
        await shell.ExecuteRowAsync(chosen, "collapseIcon");
        await WaitAsync("the normal fixture collapses again", () => chosen.IsIconCollapsed && shell.HasCollapsedIconOverlay(chosen));
        Assert(shell.MoveCollapsedIconForTest(chosen, screen.Work.Right - 44, screen.Work.Bottom - 44) &&
            Native.GetWindowRect(shell.GetCollapsedIconOverlayHandle(chosen), out _), "the recovery icon can be dropped at the far edge");
        if (!Native.GetWindowRect(shell.GetCollapsedIconOverlayHandle(chosen), out var badge))
            throw new InvalidOperationException("Cannot read the dragged recovery icon bounds.");
        var firstShownBounds = new TaskCompletionSource<Native.Rect>(TaskCreationOptions.RunContinuationsAsynchronously);
        Native.EventProc onShow = (_, _, hwnd, objectId, childId, _, _) =>
        {
            if (hwnd == chosen.Hwnd && objectId == 0 && childId == 0 && Native.GetWindowRect(hwnd, out var bounds))
                firstShownBounds.TrySetResult(bounds);
        };
        nint showHook = Native.SetWinEventHook(0x8002, 0x8002, 0, onShow, (uint)chosen.Identity!.ProcessId, 0, 0);
        Assert(showHook != 0, "register the target window show hook");
        try
        {
            await shell.ExecuteRowAsync(chosen, "expandIcon");
            await WaitAsync("the normal window opens within the work area beside the dragged icon", () =>
                !chosen.IsIconCollapsed && Native.IsAtBadge(chosen.Hwnd, badge, screen.Work));
            var firstShown = await firstShownBounds.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert(Native.GetWindowRect(chosen.Hwnd, out var finalBounds) && Native.NearFrame(firstShown, finalBounds),
                "the expanded window is already at its destination on the first show event");
        }
        finally
        {
            Native.UnhookWinEvent(showHook);
            GC.KeepAlive(onShow);
        }

        Assert(await Task.Run(() => Native.SetWindowPos(chosen.Hwnd, 0, x, y, width, height, Native.NoActivate | noZOrder)),
            "move the expanded window back to the original side");
        await shell.ExecuteRowAsync(chosen, "collapseIcon");
        await WaitAsync("a fresh collapse places a new icon near the current window", () => chosen.IsIconCollapsed &&
            Native.GetWindowRect(shell.GetCollapsedIconOverlayHandle(chosen), out var newBadge) &&
            newBadge.Left < x + 80 && newBadge.Top < y + 80);
        await shell.ExecuteRowAsync(chosen, "activate");
        await WaitAsync("the row opens the collapsed window", () => !chosen.IsIconCollapsed && Native.IsWindowVisible(chosen.Hwnd));

        await CheckTitleToolbarVisibilityAsync(shell, chosen, second.Hwnd, store);

        string launchData = Path.Combine(output, "launch-check-" + Guid.NewGuid().ToString("N"));
        var launchStore = new StateStore(launchData);
        string exePath = Path.Combine(launchData, "launch-fixture-" + Guid.NewGuid().ToString("N")[..8] + ".exe");
        File.Copy(Environment.ProcessPath!, exePath);
        string originalTitle = "上次保存的文档标题";
        var rule = new WindowRule
        {
            ProcessPath = exePath,
            ClassName = chosen.Identity!.ClassName,
            Title = originalTitle,
            Pinned = true
        };
        launchStore.Preferences.Rules.Add(rule);
        launchStore.SavePreferences();

        // 异步绑定可能从后台触发首次加载，图标变更仍要由 UI 线程发布给行和浮窗。
        var iconProbe = new WindowItem { SavedProcessPath = exePath };
        var iconNotifiedOnUi = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        iconProbe.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WindowItem.Icon))
                iconNotifiedOnUi.TrySetResult(shell.Dispatcher.CheckAccess());
        };
        await Task.Run(() => _ = iconProbe.Icon);
        Assert(await iconNotifiedOnUi.Task.WaitAsync(TimeSpan.FromSeconds(5)) &&
            iconProbe.Icon is System.Windows.Media.Imaging.BitmapSource { PixelWidth: 64, PixelHeight: 64, IsFrozen: true },
            "the 64px executable icon requested by a worker is published on the UI thread");

        int launchedPid = 0;
        var launchShell = new MainWindow(launchStore, testMode: true);
        try
        {
            await launchShell.InitializeAsync();
            var pending = launchShell.Manager.Items.Single(x => !x.IsAvailable);
            Assert(pending.CanLaunch && pending.ProcessPath == exePath, "unstarted rule exposes its executable launch path");
            launchShell.Show();
            var pendingRow = await FindRowAsync(launchShell, pending);
            var launchBtn = (Button)pendingRow.FindName("LaunchButton");
            Assert(launchBtn.Visibility == Visibility.Visible && launchBtn.IsEnabled, "unstarted row displays the play launch button in the avatar slot");
            var launchIcon = ((Panel)launchBtn.Content).Children.OfType<Image>().Single();
            await WaitAsync("the play button shows the waiting executable icon behind its triangle", () => launchIcon.Source is not null);

            var customManager = new WindowManager(launchStore, Native.GetProcessMutes, Native.SetProcessMutes, async _ =>
            {
                var started = await FixtureAsync(output, false, executable: exePath);
                processes.Add(started.Process);
                launchedPid = started.Process.Id;
                return true;
            });
            await customManager.RefreshAsync();
            var pendingItem = customManager.Items.Single(x => !x.IsAvailable);
            await customManager.LaunchAsync(pendingItem);
            await WaitAsync("play launch binds newly started process window and applies rule", () =>
                launchedPid > 0 && customManager.Items.Any(x => x.IsAvailable && x.Identity?.ProcessId == launchedPid && x.Pinned && x.RuleId is not null), 4000);
            Assert(rule.Title == originalTitle && rule.ClassName == chosen.Identity.ClassName,
                "matching a new title does not rewrite the saved window rule");
            await customManager.ShutdownAsync();
        }
        finally
        {
            launchShell.Cleanup();
            launchShell.Close();
        }
        var wpfStore = new StateStore(Path.Combine(launchData, "wpf"));
        string wpfExe = Path.GetFullPath(Path.Combine(wpfStore.DirectoryPath, $"wpf-{Guid.NewGuid():N}.exe"));
        File.Copy(exePath, wpfExe);
        nint launchedWpfHwnd = 0;
        var wpfManager = new WindowManager(wpfStore, Native.GetProcessMutes, Native.SetProcessMutes, async _ =>
        {
            var started = await FixtureAsync(output, true, executable: wpfExe);
            processes.Add(started.Process);
            launchedWpfHwnd = started.Hwnd;
            return true;
        });

        var previousWpf = await FixtureAsync(output, true, executable: wpfExe);
        var wpfRule = Rule(previousWpf.Hwnd);
        using (previousWpf.Process)
        {
            Stop(previousWpf.Process);
            await previousWpf.Process.WaitForExitAsync();
        }
        await WaitAsync("the stopped WPF fixture becomes launchable", () => Native.CanLaunchApplication(wpfExe));
        wpfRule.Title = originalTitle;
        wpfStore.Preferences.Rules.Add(wpfRule);
        await wpfManager.RefreshAsync();
        var pendingWpf = wpfManager.Items.Single(x => x.RuleId == wpfRule.Id);
        Assert(pendingWpf.CanLaunch, "the stopped WPF fixture has a launch button");
        await wpfManager.LaunchAsync(pendingWpf);
        Assert(launchedWpfHwnd != 0, "the WPF fixture started through the launch path");
        string launchedClass = Native.ClassName(launchedWpfHwnd);
        Assert(launchedClass != wpfRule.ClassName && WindowRule.MatchesClass(wpfRule.ClassName, launchedClass),
            $"fresh WPF HWND uses a different instance GUID ({wpfRule.ClassName} / {launchedClass})");
        await WaitAsync("a freshly launched WPF HWND receives its saved rule", () =>
            wpfManager.Items.Any(x => x.Hwnd == launchedWpfHwnd && x.RuleId == wpfRule.Id && x.Pinned), 4000);
        var liveWpf = wpfManager.Items.Single(x => x.Hwnd == launchedWpfHwnd && x.RuleId == wpfRule.Id);
        await wpfManager.ShutdownAsync();

        wpfRule.Title = Native.Title(liveWpf.Hwnd);
        var regularWpfManager = new WindowManager(wpfStore);
        await regularWpfManager.RefreshAsync();
        await WaitAsync("ordinary WPF startup also restores the saved rule", () =>
            regularWpfManager.Items.Any(x => x.Hwnd == liveWpf.Hwnd && x.Pinned && x.RuleId == wpfRule.Id));
        await regularWpfManager.ShutdownAsync();
        var activeWpf = processes[^1];
        Stop(activeWpf);
        await activeWpf.WaitForExitAsync();
        shell.ShowShell();
    }

    private static async Task CheckPickerOutlineAsync(MainWindow shell, nint target)
    {
        shell.ShowShell();
        nint own = new WindowInteropHelper(shell).Handle;
        await WaitAsync("workbench has focus before preview", () => Native.GetForegroundWindow() == own);
        shell.PreviewPickerTarget(target);
        var overlay = Application.Current.Windows.Cast<Window>().Single(w => w != shell && w.IsVisible && w.AllowsTransparency && !w.IsHitTestVisible);
        nint hwnd = new WindowInteropHelper(overlay).Handle;
        bool Aligned() => Native.TryGetFrameBounds(target, out var targetRect) && Native.GetWindowRect(hwnd, out var outline)
            && outline.Left == targetRect.Left - 5 && outline.Top == targetRect.Top - 5
            && outline.Right == targetRect.Right + 5 && outline.Bottom == targetRect.Bottom + 5;
        await WaitAsync("outline matches the target's screen pixels", Aligned);
        Assert(Native.GetForegroundWindow() == own && (Native.Style(hwnd) & (Native.Transparent | Native.NoActivateStyle)) == (Native.Transparent | Native.NoActivateStyle),
            "the outline leaves keyboard focus and mouse input with the application");
        if (!Native.GetWindowRect(target, out var original)) throw new InvalidOperationException("Fixture has no window bounds.");
        try
        {
            await Task.Run(() => Native.SetWindowPos(target, 0, original.Left + 34, original.Top + 18, 0, 0, Native.NoSize | Native.NoActivate | 4));
            await WaitAsync("target moves away from the old outline", () => !Aligned());
            shell.PreviewPickerTarget(target);
            await WaitAsync("preview follows the same window at its new position", Aligned);
            shell.PreviewPickerTarget(0);
            Assert(!Native.IsWindowVisible(hwnd), "leaving a target hides the outline");
        }
        finally
        {
            shell.PreviewPickerTarget(0);
            await Task.Run(() => Native.SetWindowPos(target, 0, original.Left, original.Top, 0, 0, Native.NoSize | Native.NoActivate | 4));
        }
    }

    private static async Task CheckHeadlessReplayAsync(string output)
    {
        var rules = Path.Combine(output, $"replay-rules-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(rules, JsonSerializer.Serialize(CompiledLayoutRules.Default));
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var arg in new[] { "--replay", "--validate", rules }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start replay.");
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await process.WaitForExitAsync(timeout.Token);
                Assert(process.ExitCode == 0, "the application replay entry point exits successfully: " + await stderr);
                using var result = JsonDocument.Parse(await stdout);
                Assert(result.RootElement.GetProperty("Version").GetInt32() == CompiledLayoutRules.Default.Version,
                    "the application replay entry point writes the expected JSON to a redirected stream");
            }
            finally { Stop(process); }
        }
        finally { File.Delete(rules); }
    }

    private static async Task CheckMixedSessionRestoreAsync(nint hwnd, string output)
    {
        // Hosted Windows runners may have no render endpoint. Drive the same
        // manager operations with observable per-session values in that case too.
        var sessions = new Dictionary<string, bool> { ["music"] = true, ["voice"] = false };
        var store = ChildStore(output, false);
        WindowManager NewManager() => new WindowManager(store,
            identity => Native.MatchesProcess(identity) ? new Dictionary<string, bool>(sessions) : new(),
            (_, saved, mute) =>
            {
                foreach (var (id, original) in saved)
                    if (sessions.ContainsKey(id)) sessions[id] = mute ?? original;
            });
        var manager = NewManager();
        var item = manager.SelectTarget(hwnd);
        await manager.SetMuteAsync(item, true, updateRule: false);
        Assert(sessions.Values.All(muted => muted), "modeled sessions both muted through the manager");
        await manager.OnAudioEndpointChangedAsync();
        // 到这里设备切换的补扫已经全部结束。之后创建的会话只靠原生会话通知的入口。
        sessions["late"] = false;
        await manager.OnAudioSessionCreatedAsync();
        Assert(sessions["late"], "a session created after endpoint retries is muted without a window refresh");
        await manager.SetMuteAsync(item, false, updateRule: false);
        Assert(sessions["music"] && !sessions["voice"] && !sessions["late"],
            "mute off restores the independent baseline of each modeled session");
        sessions["music"] = false;
        sessions["voice"] = true;
        await manager.SetMuteAsync(item, true, updateRule: false);
        sessions["voice"] = false; // Already muted before the workbench took control.
        sessions["music"] = false; // Changed by the workbench, then by the player.
        await manager.RefreshAsync();
        Assert(!item.Muted && !sessions["music"] && !sessions["voice"] && sessions["late"],
            "refresh respects mixer changes and leaves other sessions alone");
        sessions["music"] = true;
        await manager.ShutdownAsync();
        Assert(sessions["music"] && !sessions["voice"] && !sessions["late"],
            "exit preserves subsequent mixer choices and restores only the remaining owned session");

        var launcher = await FixtureAsync(output, false);
        using var launcherProcess = launcher.Process;
        try
        {
            manager = NewManager();
            var target = manager.SelectTarget(launcher.Hwnd);
            await manager.SetMuteAsync(target, true, updateRule: false);
            var journal = store.ReadRecovery();
            Stop(launcherProcess);
            await launcherProcess.WaitForExitAsync();
            await manager.RefreshAsync();
            await WaitAsync("launcher exit restores surviving modeled sessions", () => store.ReadRecovery().Count == 0);
            Assert(sessions["music"] && !sessions["voice"] && !sessions["late"],
                "closing a launcher restores only its captured session instances");

            sessions["voice"] = sessions["late"] = true;
            sessions["unrelated"] = true;
            store.WriteRecovery(journal);
            var restarted = NewManager();
            await restarted.RecoverPreviousSessionAsync();
            await WaitAsync("restart restores sessions after their launcher has exited", () => store.ReadRecovery().Count == 0);
            Assert(!sessions["voice"] && !sessions["late"] && sessions["unrelated"], "unrelated audio remains untouched");
        }
        finally { Stop(launcherProcess); }
    }

    private static async Task CheckGameRecoveryAsync(string output, List<Process> processes)
    {
        string? fixturePath = Environment.GetEnvironmentVariable("WINWINDOW_RECOVERY_FIXTURE");
        if (fixturePath is null)
        {
            fixturePath = Path.GetFullPath("artifacts/native-x64/Release/AudioFixture.exe");
            if (!File.Exists(fixturePath)) { Report("SKIP: build the native recovery fixture for the exit and audio checks"); return; }
        }
        var game = Process.Start(new ProcessStartInfo(fixturePath) { UseShellExecute = false })!;
        processes.Add(game);
        nint hwnd = 0;
        await WaitAsync("recovery fixture publishes its real window", () =>
        {
            if (game.HasExited) throw new InvalidOperationException($"Recovery fixture exited with {game.ExitCode}");
            game.Refresh();
            hwnd = game.MainWindowHandle;
            return hwnd != 0 && (Native.GetProp(hwnd, "WinWindow.Test.Mix") == 2 ||
                Native.GetProp(hwnd, "WinWindow.Test.NoEndpoint") != 0);
        }, 6000);
        await CheckMixedSessionRestoreAsync(hwnd, output);
        bool audio = Native.GetProp(hwnd, "WinWindow.Test.Mix") == 2;
        if (!audio) Report("SKIP: no Windows render endpoint for the two real WASAPI sessions");

        var store = ChildStore(output, false);
        var manager = new WindowManager(store);
        var item = manager.SelectTarget(hwnd);
        manager.AddToList(item);
        await manager.SetMuteAsync(item, true, updateRule: false);
        if (audio) await WaitAsync("both audio sessions muted", () => Native.GetProp(hwnd, "WinWindow.Test.Mix") == 4);
        await manager.SetMuteAsync(item, false, updateRule: false);
        if (audio) await WaitAsync("unmute restores silent music and audible voice", () => Native.GetProp(hwnd, "WinWindow.Test.Mix") == 2);
        Assert(item.Original?.OriginalAudioMutes is null, "unmute releases the saved audio baseline");
        if (audio)
        {
            var identity = item.Identity!;
            var voice = Native.GetProcessMutes(identity).Where(pair => !pair.Value).ToDictionary();
            Native.SetProcessMutes(identity, voice, true);
            await WaitAsync("recorded voice session muted", () => Native.GetProp(hwnd, "WinWindow.Test.Mix") == 4);
            // The original identity can no longer be used to enumerate a process tree.
            Native.SetProcessMutes(identity with { ProcessStarted = 0 }, voice);
            await WaitAsync("WASAPI undo by session instance no longer needs the launcher", () =>
                Native.GetProp(hwnd, "WinWindow.Test.Mix") == 2);
        }

        bool nativeKeep = Native.HasNoFocusLossSupport();
        store.Preferences.EnhancedBackgroundKeep = true;
        if (nativeKeep)
        {
            string nativeDirectory = Path.Combine(store.DirectoryPath, "Native");
            File.WriteAllText(nativeDirectory, "fixture blocks component extraction");
            try
            {
                await manager.SetBackgroundEnabledAsync(item, true, updateRule: false);
                throw new InvalidOperationException("Expected component preparation to fail");
            }
            catch (IOException) { }
            File.Delete(nativeDirectory);
            Assert(!item.BackgroundEnabled && item.Original?.RestoreActivation == false &&
                !Native.HasLoadedNoFocusLossModule(game.Id), "preparation failure leaves no new cleanup obligation");
        }
        await manager.RemoveAsync(item);
        Assert(!manager.Items.Contains(item) && store.ReadRecovery().Count == 0, "failed target can be removed normally");

        var rule = Rule(hwnd);
        rule.KeepRunning = true;
        rule.Muted = true;
        store.Preferences.Rules.Add(rule);
        store.SavePreferences();
        var app = await StartMainAsync(store, processes);
        string journalPath = Path.Combine(store.DirectoryPath, "recovery.json");
        string observed = "";
        try
        {
            await WaitAsync("running workbench enabled background keep, pin and mute", () =>
            {
                // The child publishes each complete journal with an atomic replacement.
                // Our polling handle must leave that replacement available on Windows.
                WindowSnapshot[] journal = [];
                if (File.Exists(journalPath))
                {
                    using var file = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    journal = JsonSerializer.Deserialize<WindowSnapshot[]>(file) ?? [];
                }
                var target = journal.Where(s => s.Identity.Hwnd == hwnd).ToArray();
                bool pinned = Native.IsTopmost(hwnd), background = !nativeKeep || Native.IsNoFocusLossInjected(hwnd);
                nint mix = audio ? Native.GetProp(hwnd, "WinWindow.Test.Mix") : 0;
                observed = $"records={target.Length}, audioBaseline={target.Any(s => s.OriginalAudioMutes != null)}, " +
                    $"restoreActivation={target.Any(s => s.RestoreActivation)}, pinned={pinned}, " +
                    $"backgroundReady={background} (required={nativeKeep}), audioMix={mix} (required={audio})";
                return target.Any(s => s.OriginalAudioMutes != null && s.RestoreActivation) && pinned && background && (!audio || mix == 4);
            }, 6000);
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException($"{error.Message}. {observed}, workbenchExited={app.Process.HasExited}, fixtureExited={game.HasExited}.", error);
        }
        // A real Quit, without first disabling the options or removing the game.
        Native.PostMessage(app.Hwnd, 0x10, 0, 0);
        await WaitAsync("workbench exited with the game still managed", () => app.Process.HasExited);
        Assert(app.Process.ExitCode == 0 && !game.HasExited && !Native.IsTopmost(hwnd) &&
            !Native.HasLoadedNoFocusLossModule(game.Id) && store.ReadRecovery().Count == 0,
            "clean exit releases the live game and finishes its recovery journal");
        if (audio) await WaitAsync("game independently observes original mix after exit", () => Native.GetProp(hwnd, "WinWindow.Test.Mix") == 2);

        if (!nativeKeep) return;
        item = manager.SelectTarget(hwnd);
        await manager.SetBackgroundEnabledAsync(item, true, updateRule: false);
        await manager.SetMuteAsync(item, true, updateRule: false);
        Native.PostMessage(hwnd, 0x8000 + 91, 0, 0);
        await WaitAsync("game is temporarily unresponsive", () => Native.GetProp(hwnd, "WinWindow.Test.Stalled") != 0);
        await manager.RemoveAsync(item);
        var pending = store.ReadRecovery().Single(s => s.Identity.Hwnd == hwnd);
        Assert(!item.IsManaged && pending.RemovedPendingBackground && pending.RestoreActivation &&
            pending.OriginalAudioMutes is null && !pending.EditedTopmost, "removal keeps only unresolved background cleanup");
        if (audio) await WaitAsync("other settings recover despite background timeout", () => Native.GetProp(hwnd, "WinWindow.Test.Mix") == 2, 6000);
        Stop(game);
        await game.WaitForExitAsync();
        await manager.RefreshAsync();
        Assert(!store.ReadRecovery().Any(s => s.Identity.Hwnd == hwnd), "pending cleanup expires when the original game exits");
    }

    private static async Task CheckLateCollapseRecoveryAsync(string output, List<Process> processes)
    {
        var target = await FixtureAsync(output, false);
        processes.Add(target.Process);
        var store = ChildStore(output, false);
        var manager = new WindowManager(store);
        var item = manager.SelectTarget(target.Hwnd);
        try
        {
            // 延迟投递时机，避免把 Windows 处理挂起窗口的速度当成测试前提。
            nint pendingHide = 0;
            bool timedOut = false;
            try
            {
                await manager.CollapseToIconAsync(item, hwnd =>
                {
                    pendingHide = hwnd;
                    return true;
                });
            }
            catch (InvalidOperationException e) when (e.Message == UiText.Get("CollapseRejected"))
            {
                timedOut = true;
            }
            Assert(timedOut && pendingHide == target.Hwnd && Native.IsShown(target.Hwnd),
                "the pending hide times out before reaching the HWND");
            Assert(await manager.ShutdownAsync() == 1 &&
                store.ReadRecovery().Single() is { Parked: true, ParkingPending: true },
                "exit keeps the recovery record for a hide that has not been observed");

            Assert(Native.ShowWindowAsync(pendingHide, Native.Hide), "deliver the delayed hide to the real HWND");
            await WaitAsync("the delayed request hides the target after shutdown", () => !Native.IsWindowVisible(target.Hwnd));
            var recovered = new WindowManager(store);
            await recovered.RecoverPreviousSessionAsync();
            await WaitAsync("the saved recovery record brings back the late-hidden window", () =>
                Native.IsShown(target.Hwnd) && store.ReadRecovery().Count == 0);
        }
        finally
        {
            Stop(target.Process);
            await target.Process.WaitForExitAsync();
        }
    }

    private static async Task DesktopRegressionAsync(string output, List<Process> processes)
    {
        var trayStore = ChildStore(output, true);
        var tray = await StartMainAsync(trayStore, processes);
        await WakeAsync(trayStore, tray.Hwnd);
        Native.PostMessage(tray.Hwnd, 0x10, 0, 0);
        await WaitAsync("close to tray", () => !Native.IsWindowVisible(tray.Hwnd));
        await WakeAsync(trayStore, tray.Hwnd);
        Assert(Native.IsWindowVisible(tray.Hwnd), "real close-to-tray and second-launch wake");
        Native.PostMessage(tray.Hwnd, 0x112, 0xF020, 0);
        await WaitAsync("native minimize", () => Native.IsIconic(tray.Hwnd));
        await WakeAsync(trayStore, tray.Hwnd);
        Assert(!Native.IsIconic(tray.Hwnd), "real desktop entry wakes a minimized workbench");
        Stop(tray.Process); await tray.Process.WaitForExitAsync();
        string name = @"Local\WinWindow.Stall." + Guid.NewGuid().ToString("N");
        using var entered = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".entered");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".release");
        try
        {
            var stuck = await FixtureAsync(output, false, name); processes.Add(stuck.Process);
            var healthy = await FixtureAsync(output, true); processes.Add(healthy.Process);
            var store = ChildStore(output, false);
            store.Preferences.Rules.Add(Rule(stuck.Hwnd)); store.Preferences.Rules.Add(Rule(healthy.Hwnd)); store.SavePreferences();
            Native.PostMessage(stuck.Hwnd, 0x8014, 0, 0); await Task.Delay(100);
            var app = await StartMainAsync(store, processes);
            await WaitAsync("worker entered blocked foreign WndProc", () => entered.WaitOne(0));
            await WaitAsync("independent healthy target still operates", () => Native.IsTopmost(healthy.Hwnd));
            Assert(!release.WaitOne(0), "foreign WndProc remains blocked during responsiveness checks");
            await WakeAsync(store, app.Hwnd);
            Native.PostMessage(app.Hwnd, 0x112, 0xF020, 0);
            await WaitAsync("minimize while target blocked", () => Native.IsIconic(app.Hwnd));
            await WakeAsync(store, app.Hwnd);
            var clock = Stopwatch.StartNew(); Native.PostMessage(app.Hwnd, 0x10, 0, 0);
            await WaitAsync("quit cannot wait indefinitely for another process", () => app.Process.HasExited);
            Assert(app.Process.ExitCode == 0 && clock.ElapsedMilliseconds < 3000, "actual application exits with a blocked foreign operation");
            Assert(!Native.IsTopmost(healthy.Hwnd), "exit restores healthy windows despite a blocked target");
            Assert(store.ReadRecovery().Any(s => s.Identity.Hwnd == stuck.Hwnd), "unfinished operation remains durably recoverable after exit");
            Assert(store.ReadRecovery().All(s => s.Identity.Hwnd != healthy.Hwnd), "successful exit recovery is removed from journal");
            Assert(!release.WaitOne(0), "quit did not require releasing the hung target");
            release.Set(); await Task.Delay(150);
            var recovered = await StartMainAsync(store, processes);
            // The previous session must restore the original, then the saved pin applies again.
            // An unpinned window between these operations is transient and may never reach the test thread.
            await WaitAsync("saved pins reapplied after recovery", () =>
                Native.IsTopmost(stuck.Hwnd) && Native.IsTopmost(healthy.Hwnd) &&
                store.ReadRecovery().Any(s => s.Identity.Hwnd == stuck.Hwnd && !s.Topmost && s.EditedTopmost));
            Native.PostMessage(recovered.Hwnd, 0x10, 0, 0);
            await WaitAsync("recovered app exits", () => recovered.Process.HasExited);
            Assert(!Native.IsTopmost(stuck.Hwnd) && !Native.IsTopmost(healthy.Hwnd) && store.ReadRecovery().Count == 0,
                "recovering a blocked target preserves its original state through the next pin and clean exit");
        }
        finally { release.Set(); }
    }
    private static async Task<WindowRow> FindRowAsync(MainWindow shell, WindowItem item)
    {
        shell.SelectForTest(item); shell.UpdateLayout();
        // UpdateLayout realizes the template before WPF dispatches Loaded.
        // Let the row attach its model before sending synthetic button input.
        await shell.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        static WindowRow? Walk(DependencyObject node, WindowItem target)
        {
            if (node is WindowRow row && ReferenceEquals(row.DataContext, target)) return row;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (Walk(VisualTreeHelper.GetChild(node, i), target) is { } found) return found;
            return null;
        }
        var row = Walk(shell, item) ?? throw new InvalidOperationException("Managed row not realized.");
        if (!row.IsLoaded) throw new InvalidOperationException("Managed row has not completed Loaded.");
        return row;
    }
    private static void Capture(Window window, string path)
    {
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path); encoder.Save(file);
    }
}
