using NeatWin.App;
using NeatWin.Core;

namespace NeatWin.Tests;

public sealed class ReviewFixTests
{
    private static readonly RectI Area = new(0, 0, 2560, 1380);
    private static WindowSnapshot W(int id, RectI rect) => new((nint)id, rect, rect, Area,
        (nint)1, default, true, id == 1, true, id, 120, (uint)id);
    private static VisibleWindow V(WindowSnapshot w) => new(w, w.VisualRect.Area, w.VisualRect.Area, 1);
    private static RectI Target(WindowSnapshot w, IntentLayoutPlan plan) =>
        plan.Moves.FirstOrDefault(m => m.Window.Handle == w.Handle)?.TargetVisualRect ?? w.VisualRect;
    private static IntentLayoutPlan Plan(TaskLayoutContext context, params WindowSnapshot[] windows) =>
        IntentLayoutPlanner.CreateDetailedPlan(windows.Select(V).ToArray(), new(), desktop: windows, taskContext: context);

    [Fact]
    public void RayAngleAgreesWithHorizontalProjectionOnTheHorizontalMidline()
    {
        var calibration = new ViewingCalibration(Area, 120, 600, 700);
        var expected = Math.Abs(calibration.HorizontalAngle(800, Area) - calibration.HorizontalAngle(1700, Area));
        Assert.Equal(expected, calibration.AngularSeparation(800, 690, 1700, 690), 9);
    }

    [Fact]
    public void ViewingAngleHasVerticalSymmetryAndFiniteZeroAtTheSamePoint()
    {
        var calibration = new ViewingCalibration(Area, 120, 600, 700);
        var horizontal = calibration.AngularSeparation(1080, 690, 1480, 690);
        var vertical = calibration.AngularSeparation(1280, 490, 1280, 890);
        Assert.True(vertical > 0); Assert.Equal(horizontal, vertical, 9);
        Assert.Equal(vertical, calibration.AngularSeparation(1280, 890, 1280, 490), 9);
        Assert.Equal(0, calibration.AngularSeparation(900, 400, 900, 400), 9);
    }

    [Fact]
    public void PhysicalAngleIsIndependentOfDesktopCoordinateOrigin()
    {
        var first = new ViewingCalibration(Area, 120, 600, 700);
        var shifted = first with { WorkArea = Area with { X = -2560, Y = -200 } };
        Assert.Equal(first.AngularSeparation(900, 200, 1500, 900),
            shifted.AngularSeparation(900 - 2560, 200 - 200, 1500 - 2560, 900 - 200), 9);
    }

    [Fact]
    public void VerticalFillPreferenceActuallyOffersAndSelectsASingleWindowCandidate()
    {
        var w = W(1, new(450, 20, 1000, 1340));
        var plan = Plan(new(PreferReversibleVerticalFill: true), w);
        Assert.Equal(new RectI(450, 0, 1000, 1380), Target(w, plan));
        Assert.Contains(plan.Groups.SelectMany(g => g.Candidates), c => c.Kind == "task-vertical-fill" && c.Rejection is null);
    }

    [Fact]
    public void InterventionsKeepIndependentOriginsAndRespectManualTakeover()
    {
        var home = new RectI(360,180,1040,870);
        var joint = new RectI(170,130,950,1020);
        var full = new RectI(170,0,950,1380);
        var axes = default(WindowIntervention).Follow(home, joint).Follow(joint, full);
        Assert.Equal(new InterventionAxis(home.Height, full.Height), axes.Height);
        Assert.Equal(new InterventionAxis(home.Y, 0), axes.Y);
        var manual = full with { X = -80, Width = 1080 };
        axes = axes.Follow(full, manual, manual:true);
        Assert.Null(axes.X);
        Assert.Null(axes.Width);
        Assert.True(axes.CanDetach(manual, Area, 120));
        var drifted = manual with { Y = 5 };
        var afterMove = axes.Follow(manual, drifted, manual:true);
        Assert.True(afterMove.CanDetach(drifted, Area, 120));
        Assert.False(afterMove.CanDetach(drifted with { Y = 200 }, Area, 120));
        var resized = manual with { Height = 1330 };
        Assert.Null(axes.Follow(manual, resized, manual:true).Height);
        Assert.Null(axes.Follow(resized, resized).Height);
        Assert.Null(axes.Follow(manual, home).Height);
        Assert.False(default(WindowIntervention).Follow(full, manual).CanDetach(manual, Area, 120));
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(2)]
    public void NearFullNativeHeightKeepsTheOriginalIntervention(int delta)
    {
        var home = new RectI(200, 30, 900, Area.Height - 56);
        var requested = home with { Y = Area.Top, Height = Area.Height };
        var actual = requested with { Height = requested.Height + delta };
        var axes = default(WindowIntervention).Follow(home, requested, cause: "fill");
        Assert.True(axes.CanDetach(actual, Area, 96));
        var observed = axes.ObserveFullHeight(actual, Area, 96);
        var side = actual with { X = actual.X + 35 };
        var moved = observed.Follow(actual, side, manual: true);
        Assert.Equal(new InterventionAxis(home.Height, actual.Height, "fill"), moved.Height);
        var down = side with { Y = side.Y + 28 };
        Assert.NotNull(moved.Detach(side, down, Area, 96, new(500, 15), new(500, 43)));
        var manuallyResized = actual with { Height = actual.Height - 12 };
        Assert.Null(observed.Follow(actual, manuallyResized, manual: true).Height);
        Assert.False(axes.CanDetach(requested with { Height = Area.Height - 5 }, Area, 96));
    }

    [Theory]
    [InlineData(0, 0, 96, false)]
    [InlineData(500, 17, 96, false)]
    [InlineData(0, 15, 144, false)]
    [InlineData(0, 32, 144, true)]
    [InlineData(85, 52, 96, true)]
    [InlineData(680, 92, 192, true)]
    public void OnlyDeliberateDownwardDetachmentChangesHeight(int dx, int dy, int dpi, bool detach)
    {
        var home = new RectI(-60,90,1160,830);
        var full = new RectI(-120,0,970,Area.Height);
        var current = full with { X = full.X + dx, Y = dy };
        var axes = default(WindowIntervention).Follow(home, full);
        var grip = new PointI(425,20);
        var pointer = new PointI(425 + dx, 20 + dy);
        var restored = axes.Detach(full, current, Area, (uint)dpi, grip, pointer);
        Assert.Equal(detach ? current with { Height = home.Height } : (RectI?)null, restored);
        Assert.Null(axes.Detach(full, current with { Width = 940 }, Area, (uint)dpi, grip, pointer));
        Assert.Null(axes.Detach(full, current, Area, (uint)dpi, grip, grip));
    }

    [Fact]
    public void NearlyFullOriginsLeaveBoundedRoomAndReplayPreservesReleaseProtection()
    {
        var w = W(1, new(450,20,1000,1340));
        var full = w.VisualRect with { Y = 0, Height = Area.Height };
        var axes = default(WindowIntervention).Follow(w.VisualRect, full);
        RectI Drop(int y) => axes.Detach(full, full with { Y = y }, Area, w.Dpi, new(600,25), new(600,y+25))!.Value;
        Assert.True(Drop(86).Bottom < Area.Bottom);
        Assert.True(Drop(780).Height >= Area.Height * .8);
        var protectedContext = new TaskLayoutContext(PreferReversibleVerticalFill:true) { DetachedHeights = [w.Handle] };
        var record = RecordedLayoutInput.Capture(LayoutRoute.Smart, new(), null, [w], [V(w)], protectedContext);
        var replay = System.Text.Json.JsonSerializer.Deserialize<RecordedLayoutInput>(
            System.Text.Json.JsonSerializer.Serialize(record))!.Context!;
        Assert.Equal(w.VisualRect, Target(w, Plan(replay, w)));
        Assert.Equal(full, Target(w, Plan(replay with { ExplicitArrange = true }, w)));
        Assert.Equal(full, Target(w, Plan(replay with { DetachedHeights = [2] }, w)));

        var session = new TaskLayoutSession();
        var now = DateTimeOffset.UtcNow;
        session.Gesture(new(w.Handle, full, w.VisualRect, Area, ManualGestureKind.Move, [], 110, 0), now);
        Assert.Equal(w.Handle, session.Capture([w], new(), [], null, now).GestureAnchor);
        session.ConsumeGesture(w.Handle);
        Assert.Null(session.Capture([w], new(), [], null, now).RecentGesture);
    }

    [Fact]
    public void DisabledFillDoesNotTurnNearFullHeightIntoAMandate()
    {
        var w = W(1, new(450, 20, 1000, 1340));
        var plan = Plan(new(PreferReversibleVerticalFill: false), w);
        Assert.Equal(w.VisualRect, Target(w, plan));
        Assert.DoesNotContain(plan.Groups.SelectMany(g => g.Candidates), c => c.Kind == "task-vertical-fill");
    }

    [Fact]
    public void FillRespectsFixedSizesTopmostAndTheResizeOptOut()
    {
        var w = W(1, new(450, 20, 1000, 1340));
        foreach (var blocked in new[] { w with { IsResizable = false }, w with { IsTopmost = true } })
            Assert.Equal(blocked.VisualRect, Target(blocked, Plan(new(PreferReversibleVerticalFill: true), blocked)));
        var noResize = new TaskLayoutContext(Profile: new(AllowUsefulResize: false), PreferReversibleVerticalFill: true);
        Assert.Equal(w.VisualRect, Target(w, Plan(noResize, w)));
    }

    [Fact]
    public void FillDoesNotRecruitAnOrdinaryFloatingWindow()
    {
        var w = W(1, new(450, 250, 1000, 800));
        var plan = Plan(new(PreferReversibleVerticalFill: true), w);
        Assert.Equal(w.VisualRect, Target(w, plan));
        Assert.DoesNotContain(plan.Groups.SelectMany(g => g.Candidates), c => c.Kind == "task-vertical-fill");
    }

    [Fact]
    public void FillingAnAccessibleStackMustNotEraseItsBackWindow()
    {
        WindowSnapshot[] windows = [W(1, new(500, 50, 1000, 1330)), W(2, new(500, 0, 1000, 1330))];
        var plan = Plan(new(PreferReversibleVerticalFill: true), windows);
        var ranks = windows.ToDictionary(w => w.Handle, w => w.ZOrder);
        foreach (var layer in plan.Layers)
        {
            var slots = layer.FrontToBack.Select(w => ranks[w.Handle]).Order().ToArray();
            for (var i = 0; i < slots.Length; i++) ranks[layer.FrontToBack[i].Handle] = slots[i];
        }
        var front = new List<RectI>();
        foreach (var window in windows.OrderBy(w => ranks[w.Handle]))
        {
            var target = Target(window, plan);
            Assert.True(IntentLayoutPlanner.ScreenExposure(target, front, Area, 120).Visible > 0);
            front.Add(target);
        }
    }

    [Fact]
    public void SkippedUndoDoesNotCreateNegativeFeedback()
    {
        var w = W(1, new(100, 100, 800, 700));
        var session = new TaskLayoutSession(); var now = DateTimeOffset.UtcNow;
        session.Requested([w], new([new(w, w.VisualRect with { X = 120 })], [], [new([w.Handle], "local", 0, [])]), now);
        session.RejectExplicitly([]);
        Assert.Empty(session.Capture([w], new(), [], null, now).RejectedLayouts!);
    }

    [Fact]
    public void PartialUndoDoesNotLabelAnEntireTwoWindowArrangement()
    {
        WindowSnapshot[] windows = [W(1, new(100, 100, 800, 700)), W(2, new(900, 100, 800, 700))];
        var moves = windows.Select(w => new TidyMove(w, w.VisualRect with { Y = 110 })).ToArray();
        var session = new TaskLayoutSession(); var now = DateTimeOffset.UtcNow;
        session.Requested(windows, new(moves, [], [new([windows[0].Handle, windows[1].Handle], "columns", 0, [])]), now);
        session.RejectExplicitly([windows[0].Handle]);
        Assert.Empty(session.Capture(windows, new(), [], null, now).RejectedLayouts!);
    }

    [Fact]
    public void LayerOnlyUndoStillProducesOneLocalNegativeExample()
    {
        WindowSnapshot[] windows = [W(1, new(100, 100, 800, 700)), W(2, new(600, 100, 800, 700)), W(3, new(2100, 100, 300, 700))];
        var session = new TaskLayoutSession(); var now = DateTimeOffset.UtcNow;
        session.Requested(windows, new([], [new([windows[1], windows[0]])],
            [new([windows[0].Handle, windows[1].Handle], "restack", 0, []), new([windows[2].Handle], "keep", 0, [])]), now);
        session.RejectExplicitly([windows[0].Handle, windows[1].Handle]);
        Assert.Single(session.Capture(windows, new(), [], null, now).RejectedLayouts!);
    }

    [Fact]
    public void IdleGestureObservationHasNoPointerTimerOrMouseHook()
    {
        RunSta(() =>
        {
            using var manager = new AutoTidyManager();
            Assert.False(manager.PointerTrackingActive);
            Assert.True(manager.IsAvailable); // Geometry observation remains available.
        });
    }

    [Fact]
    public void TogglingAttentionInputStartsAndStopsPointerTracking()
    {
        RunSta(() =>
        {
            using var manager = new AutoTidyManager();
            Assert.True(manager.IsAvailable);
            manager.SetAttentionInput(true);
            Assert.True(manager.PointerTrackingActive);
            var worker = Assert.IsType<Thread>(manager.PointerThread);
            Assert.NotSame(Thread.CurrentThread, worker);
            // 当前布局线程停在 Wait，不处理窗口消息。钩子的消息循环必须仍能响应。
            var dispatcher = System.Windows.Threading.Dispatcher.FromThread(worker);
            Assert.NotNull(dispatcher);
            using var dispatched = new ManualResetEventSlim();
            _ = dispatcher.InvokeAsync(dispatched.Set);
            Assert.True(dispatched.Wait(TimeSpan.FromSeconds(2)));
            manager.SetAttentionInput(true);
            Assert.True(manager.PointerTrackingActive);
            manager.SetPointerObservation(true);
            manager.SetAttentionInput(false);
            Assert.Same(worker, manager.PointerThread);
            Assert.True(manager.PointerHookAvailable);
            Assert.False(manager.TaskInputAvailable);
            manager.SetPointerObservation(false);
            Assert.False(manager.PointerTrackingActive);
            Assert.Null(manager.PointerThread);
            Assert.False(worker.IsAlive);
            manager.SetPointerPrediction(true);
            Assert.True(manager.PointerHookAvailable);
            Assert.NotSame(worker, manager.PointerThread);
            manager.SetPointerPrediction(false);
            Assert.False(manager.PointerHookAvailable);
            Assert.True(manager.IsAvailable);
        });
    }

    [Fact]
    public void JournalSettlesOnlyAnObservedUnchangedKeep()
    {
        RunSta(() =>
        {
            string path = Directory.CreateTempSubdirectory().FullName;
            try
            {
                WindowSnapshot[] before = [W(1, new(0, 80, 1270, 1200)), W(2, new(1270, 80, 1290, 1200))];
                var ctx = new TaskLayoutContext(Focus: new(1, 2, 3)) { IsWorkspaceObservation = true, AllowGestureAssist = false };
                var keep = new IntentLayoutPlan([], [], [new([1, 2], "keep", 0, [])]);
                var session = new TaskLayoutSession();
                WindowSnapshot[]? actual = before;
                using var journal = new LayoutRunJournal(() => actual ?? throw new IOException(), new(path));
                string? outcome = null;
                journal.Completed += (receipt, frames) =>
                {
                    outcome = receipt.Outcome;
                    session.CompleteRequest(receipt, frames);
                };
                void Request(string expected, bool intervened = false, IntentLayoutPlan? proposal = null)
                {
                    Assert.True(session.Requested(before, keep, DateTimeOffset.UtcNow, context: ctx));
                    outcome = null;
                    var request = journal.Record(before, new(keep, []), "automatic-workspace", proposal: proposal ?? keep);
                    Assert.NotNull(request);
                    session.BindRequest(request);
                    if (intervened) journal.MarkGesture(2);
                    Assert.False(session.PreserveVerifiedTask(before, ctx).VerifiedTaskRepeat);
                    journal.CompleteDue(Environment.TickCount64 + 601);
                    Assert.Equal(expected, outcome);
                }
                Assert.False(session.Requested(before, keep, DateTimeOffset.UtcNow, context: ctx with { VerifiedRepeat = true }));
                Request("intervened", intervened: true);
                Request("no-submission", proposal: new([new(before[0], new(30, 80, 1240, 1200))], [], []));
                actual = null;
                Request("verification-error");
                actual = [before[0], before[1] with { VisualRect = before[1].VisualRect with { Width = 1289 } }];
                Request("kept-original");
                actual = before;
                Request("kept-original");
                var flipped = before.Select(w => w with { IsForeground = !w.IsForeground, ZOrder = 3 - w.ZOrder }).ToArray();
                Assert.True(session.PreserveVerifiedTask(flipped, ctx with { Focus = new(2, 1, 4) }).VerifiedTaskRepeat);
            }
            finally { Directory.Delete(path, recursive: true); }
        });
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void JournalAnchorsSubmittedMovesToTheMeasuredFrame(int delta, bool confirmed)
    {
        RunSta(() =>
        {
            string path = Directory.CreateTempSubdirectory().FullName;
            try
            {
                WindowSnapshot[] before = [W(1, new(0, 80, 1270, 1200)), W(2, new(1100, 80, 1250, 1200))];
                var target = before[1].VisualRect with { X = 1270 };
                var plan = new IntentLayoutPlan([new(before[1], target)], [], [new([1, 2], "pair", 0, [])]);
                var ctx = new TaskLayoutContext(Focus: new(1, 2, 3)) { IsWorkspaceObservation = true, AllowGestureAssist = false };
                var actual = new[] { before[0], W(2, target with { X = target.X + delta }) };
                var session = new TaskLayoutSession();
                using var journal = new LayoutRunJournal(() => actual, new(path));
                string? result = null;
                journal.Completed += (receipt, frames) =>
                {
                    result = receipt.Outcome;
                    session.CompleteRequest(receipt, frames);
                };
                Assert.True(session.Requested(before, plan, DateTimeOffset.UtcNow, context: ctx));
                session.BindRequest(journal.Record(before, new(plan, []), "automatic-workspace", proposal: plan));
                journal.CompleteDue(Environment.TickCount64 + 601);
                Assert.Equal(confirmed ? "observed-match" : "observed-difference", result);
                Assert.Equal(confirmed, session.PreserveVerifiedTask(actual, ctx).VerifiedTaskRepeat);
                // 首次移动允许原生误差，后续复用须严格匹配实测外框。
                Assert.False(session.PreserveVerifiedTask(TaskLayoutSession.Project(before, plan), ctx).VerifiedTaskRepeat);
            }
            finally { Directory.Delete(path, recursive: true); }
        });
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception ex) { failure = ex; } });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "Native test thread did not complete.");
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
