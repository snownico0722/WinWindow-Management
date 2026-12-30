using NeatWin.Core;

internal static class WorkspacePriorityChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var area = new RectI(0,0,1920,1080);
        var usableEdge = new RectI(-240,80,1200,800);
        var clipped = IntentLayoutPlanner.ScreenExposure(usableEdge, [], area, 96);
        check(!AttentionLayout.NeedsRescue(usableEdge, area, clipped, 96, true) &&
            AttentionLayout.NeedsRescue(usableEdge, area, clipped with { AccessWidth = 20 }, 96, true) &&
            AttentionLayout.NeedsRescue(usableEdge, area, clipped, 96, false),
            "a usable outer edge remains eligible for keep while loss of the drag affordance still calls for rescue");
        var frame = new RectI(20,80,1000,800);
        var corner = new RectI(520,80,500,440);
        var a = OcclusionMetrics.Measure(frame, [corner], 96);
        var b = OcclusionMetrics.Measure(frame, [corner with { Height = 441 }], 96);
        check(!a.Fits(frame, 720, 576) && a.Fits(frame, 500, 800) &&
            a.ReadableFraction(frame, 1000, 800) == b.ReadableFraction(frame, 1000, 800),
            "a one-pixel change in an L-shaped mask cannot create or remove a full reading block");
        HorizontalSlot[] slots = [new(20, 710, 500, true, 1), new(630, 600, 600, false, 1), new(1290, 540, 450, true, 1)];
        check(OrderedWindowChain.FitBetweenAnchors(0, 1920, slots, 10) && slots[0].PreferredWidth == 620 &&
            slots[2].PreferredWidth == 540 && OrderedWindowChain.Place(0,1920,slots,10) is [0,630,1290],
            "a fixed middle frame isolates shortages even when total width fits");
        HorizontalSlot[] edgeAnchors = [new(0,500,500,false,1),new(510,600,600,false,1),
            new(1130,460,380,true,1),new(1530,390,390,false,1)];
        check(OrderedWindowChain.FitBetweenAnchors(0,1920,edgeAnchors,10) &&
            edgeAnchors[2].PreferredWidth == 400 && OrderedWindowChain.Place(0,1920,edgeAnchors,10) is [0,510,1120,1530],
            "flush and adjacent anchors need exactly one gap per neighboring pair and no exterior gap");
        WindowSnapshot Window(int id, RectI r) => new(id, r, r, area, 1, default, true, id == 1, true, id, 96, 3);
        VisibleWindow Visible(WindowSnapshot w) => new(w, w.VisualRect.Area, w.VisualRect.Area, 1);
        var group = Enumerable.Range(1,5).Select(i => Visible(Window(i, frame with { X = i * 100 }))).ToArray();
        var evidence = group.ToDictionary(v => v.Window.Handle, v => new LayoutAttention(1, .75, 1, .7, v.Window.IsForeground));
        evidence[3] = new(1,0,1,0,false);
        evidence[5] = new(1,0,0,0,false);
        var context = new TaskLayoutContext(Attention:evidence, Focus:new(1,2,4),
            WindowHints:[new(5, PassiveVisual:true)]) { IsWorkspaceObservation = true };
        var targets = AttentionLayout.Targets(group, context, SmartTidyStrength.Balanced)!;
        var shortList = AttentionLayout.Targets(group.Where(v => v.Window.Handle != 3).ToArray(), context, SmartTidyStrength.Balanced)!;
        check(targets[2].OutsideTask && !targets[4].OutsideTask && targets[1].Width == shortList[1].Width,
            "a brief fifth input does not shrink the established readers or displace passive monitoring");
        var three = group.Take(3).ToArray();
        var switchContext = context with { Focus = new(1,2,4,"recent-switch-pair"), WorkspaceCause = WorkspaceChangeCause.Focus };
        AttentionTarget[] goals = [new(AttentionRole.Main, 500, 600, 100, true, true),
            new(AttentionRole.Reference, 500, 600, 100, true, true), new(AttentionRole.Reference, 500, 600, 100, true, true)];
        var coverage = IntentLayoutPlanner.SwitchCoverage(three, goals, area, [], switchContext)!;
        RectI[] spaced = [new(0,20,550,720),new(570,20,550,720),new(1150,20,550,720)];
        var crowded = spaced.ToArray();
        crowded[1] = crowded[1] with { X = 200 };
        check(coverage(new("clear",spaced,[0,1,2])) == 0x77 && coverage(new("crowded",crowded,[0,1,2])) != 0x77 &&
            IntentLayoutPlanner.SwitchCoverage(three,goals,area,[], switchContext with { DisableContinuation = true }) == null,
            "multi-window tie comparison checks continuous reading before and after the learned switch");
        var pricing = new LayoutScene("session-ongoing-3", "workspace", Weights:new(Intervention:1.2),
            WorkspaceEvent:"ongoing") { SessionSize = 3 };
        var captured = RecordedLayoutInput.Capture(LayoutRoute.Smart, new(), null, three.Select(v => v.Window).ToArray(),
            three, switchContext with { Rules = new(Version:9, Scenes:[pricing]) });
        var replayed = System.Text.Json.JsonSerializer.Deserialize<RecordedLayoutInput>(
            System.Text.Json.JsonSerializer.Serialize(captured))!.Context!;
        var local = replayed.Rules!.Scenes!.Single();
        check(local.SessionSize == 3 &&
            IntentLayoutPlanner.SwitchCoverage(three,goals,area,[], replayed with { Scene = new(local,1,[]) }) != null &&
            IntentLayoutPlanner.SwitchCoverage(three,goals,area,[], switchContext with { Scene = new(pricing with { SessionSize = 0 },1,[]) }) == null,
            "locally priced switches still check the peer during replay while imported scenes retain priority");
        var habit = new CompanionReturn();
        var home = Window(1, new(460, 60, 1020, 850));
        var adjusted = Window(1, new(80, 60, 1020, 850));
        var peer = Window(2, new(1100, 60, 810, 850)) with { ProcessId = 77 };
        for (int i = 0; i < 3; i++)
        {
            int tick = i * 20_000;
            habit.Manual(adjusted, 10, home.VisualRect, [adjusted, peer], tick, _ => 20);
            var restore = habit.Depart(adjusted, 10, [adjusted], tick + 6000);
            check(i == 2 ? restore == home.VisualRect : restore == null,
                $"companion departure needs two earlier inverse manual sequences, round {i}");
            habit.Manual(home, 10, adjusted.VisualRect, [home], tick + 8000, _ => 20);
        }
        habit.Manual(adjusted, 10, home.VisualRect, [adjusted, peer], 80_000, _ => 20);
        check(habit.Depart(adjusted, 11, [adjusted], 85_000) == null, "new instances never inherit a manual restoration");
        var restoreContext = context with { Focus = new(1,0,0), LocalPlacementWindow = 1, WorkspaceCause = WorkspaceChangeCause.Removed,
            ReturnAnchors = new Dictionary<nint,ReturnAnchor> { [1] = new(adjusted.VisualRect, null, 0, home.VisualRect) } };
        var result = IntentLayoutPlanner.CreateDetailedPlan([Visible(adjusted)], new(), null, [adjusted], restoreContext);
        check(result.Groups.Any(g => g.Candidates.Any(c => c.Kind == "companion-return" && c.Rejection == null)) &&
            result.Moves is [var moved] && moved.Window.Handle == 1 && moved.TargetVisualRect == home.VisualRect && result.Layers.Count == 0,
            "expected an actual safe return, choices were " + string.Join(", ", result.Groups.SelectMany(g => g.Candidates)
                .Select(c => $"{c.Kind} {c.Cost} {c.GainThreshold} {c.Rejection} {c.Breakdown}")));
        habit.Clear();
        var spare = Window(3, new(10,940,500,130));
        var unrelated = Window(4, new(550,940,500,130));
        var block = Window(5, new(1190,80,500,500));
        string TypeOf(WindowSnapshot w) => w.Handle == 1 ? "reader" : "tool";
        for (int i = 0; i < 3; i++)
        {
            int tick = i * 720_000;
            var tool = peer with { Handle = 20 + i, ProcessId = (uint)(100 + i) };
            var origin = Window(1, home.VisualRect with { X = 400 + i*30 });
            habit.Manual(adjusted, 10, origin.VisualRect, [adjusted, tool, spare, unrelated], tick, _ => 20+i, TypeOf);
            check(habit.Depart(adjusted, 10, [adjusted, tool, spare], tick+1000) == null,
                "unrelated departure cannot consume the pending adjustment");
            var restore = habit.Depart(adjusted, 10, [adjusted, spare], tick+6000);
            if (i < 2)
            {
                check(restore == null, "a single observation cannot move a window");
                habit.Manual(origin, 10, adjusted.VisualRect, [origin, spare], tick+8000, _ => 20+i, TypeOf);
                continue;
            }
            check(restore == origin.VisualRect && habit.Confirmations == 2 && habit.Proposals == 1,
                "reopening a tool can reuse consistent evidence, but only this episode supplies the destination");
            var request = restoreContext with { ReturnAnchors = new Dictionary<nint,ReturnAnchor> { [1] = new(adjusted.VisualRect,null,0,restore) } };
            var applied = LayoutDispatch.Create(LayoutRoute.Smart, [Visible(adjusted),Visible(spare)], new(), null, [adjusted,spare], request);
            check(applied.Moves is [var single] && single.Window.Handle == 1 && single.TargetVisualRect == origin.VisualRect &&
                applied.Layers.Count == 0, "a real return with a background window moves only the foreground to its own home");
            check(LayoutDispatch.Create(LayoutRoute.Smart, [Visible(adjusted),Visible(block)], new(), null,
                [adjusted,block], request).Moves.Count == 0, "a new occupant vetoes the return at solve time");
        }
        habit.Manual(adjusted, 10, home.VisualRect, [adjusted,peer], 1_470_000, _ => 30, TypeOf);
        habit.FinishRequest([adjusted with { IsForeground = false },spare with { IsForeground = true }], _ => 30);
        check(habit.Depart(adjusted, 10, [adjusted], 1_478_000) == null,
            "an ineligible departure cannot be replayed on a later unrelated removal");
        habit.Manual(adjusted, 10, home.VisualRect, [adjusted,peer], 1_480_000, _ => 30, TypeOf);
        habit.FinishRequest([adjusted,peer], _ => 31);
        check(habit.Depart(adjusted, 10, [adjusted], 1_488_000) == null,
            "reusing the tool handle cannot transfer a pending episode to a different instance");
        habit.Manual(adjusted, 10, home.VisualRect, [adjusted,peer], 1_500_000, _ => 30, TypeOf);
        check(habit.Depart(adjusted, 11, [adjusted], 1_506_000) == null, "a replaced foreground cannot inherit the current episode");
        habit.Manual(adjusted, 10, home.VisualRect, [adjusted,peer], 1_520_000, _ => 30, w => w.Handle == 1 ? "reader" : "different");
        check(habit.Depart(adjusted, 10, [adjusted], 1_526_000) == null, "a different application class has no evidence");
        habit.Manual(adjusted, 10, home.VisualRect, [adjusted,Window(2,new(1100,60,810,400)),Window(3,new(1100,470,810,400))],
            1_550_000, _ => 30, TypeOf);
        check(habit.Ambiguous == 1, "comparable visibility gains do not attribute the gesture to either tool");
        habit.Manual(adjusted, 10, home.VisualRect, [adjusted,peer], 7_200_000, _ => 30, TypeOf);
        check(habit.Depart(adjusted, 10, [adjusted], 7_206_000) == null, "old evidence decays before eviction");
        check(CompanionReturn.Safe(adjusted, usableEdge, [adjusted]) &&
            !CompanionReturn.Safe(adjusted, usableEdge with { X = -1190 }, [adjusted]), "only usable outer edges can be homes");
        // 上面最后一轮依靠衰减拒绝执行。下一组仍用同一搭配，分别验证手动回拖和工具栏撤销。
        foreach (bool explicitUndo in new[] { false, true })
        {
            habit.Clear();
            for (int i = 0; i < 4; i++)
            {
                int tick = 20_000 * i;
                habit.Manual(adjusted, 10, home.VisualRect, [adjusted,peer], tick, _ => 20, TypeOf);
                var restore = habit.Depart(adjusted, 10, [adjusted], tick+6000);
                if (i < 2)
                    habit.Manual(home, 10, adjusted.VisualRect, [home], tick+7000, _ => 20, TypeOf);
                else if (i == 2)
                {
                    check(restore == home.VisualRect, "the third opportunity can return");
                    if (explicitUndo)
                    {
                        habit.Submitted("return");
                        habit.Manual(unrelated with { IsForeground = true }, 25, new(500,940,500,130), [unrelated], tick+7000, _ => 25);
                        habit.Undo("return");
                    }
                    else habit.Manual(adjusted, 10, home.VisualRect, [adjusted], tick+7500, _ => 20, TypeOf);
                }
                else check(restore == null, "immediately undoing an automatic return retires only the matching habit");
            }
        }
        var edgeHome = adjusted.VisualRect with { X = -48 };
        var edgeRequest = restoreContext with { Profile = new(AdaptiveEdges:true), Displays = [new(1,area,area)],
            ReturnAnchors = new Dictionary<nint,ReturnAnchor> { [1] = new(adjusted.VisualRect,null,0,edgeHome) } };
        var edgePlan = LayoutDispatch.Create(LayoutRoute.Smart,[Visible(adjusted)],new(),null,[adjusted],edgeRequest);
        check(edgePlan.Groups.Any(g => g.Candidates.Any(c => c.Kind == "companion-return" && c.Rejection == null)) &&
            edgePlan.Moves is [var edgeMove] && edgeMove.TargetVisualRect == edgeHome,
            "known reachable outer-edge home can win without inventing a new frame");
        var protectedEdge = edgeRequest with { WindowHints = [new(1,ProtectPeriphery:true)] };
        check(LayoutDispatch.Create(LayoutRoute.Smart,[Visible(adjusted)],new(),null,[adjusted],protectedEdge).Moves.Count == 0,
            "a protected edge is still respected when the old outer-edge home is known");
        var memory = new ReturnMemory();
        var rear = Window(9, new(260,160,1200,700));
        var click = new PointI(640,172);
        memory.Click(rear, 10, click, 100);
        VisibleWindow[] covers = [Visible(Window(1, new(0,0,564,660))), Visible(Window(2, new(708,0,1100,660)))];
        var anchors = memory.Bind([rear], _ => 10, 120);
        var sites = ReturnAccess.Compile(covers, [rear], context with { ReturnAnchors = anchors });
        var buried = ReturnAccess.Compile([Visible(Window(1, area))], [rear], context with { ReturnAnchors = anchors });
        check(buried.Length == 0, "a fully covered rear window has no exposed click or title site");
        var boxes = covers.Select(v => v.Window.VisualRect).ToArray();
        var other = boxes.Select(r => r with { X = r.X + 152 }).ToArray();
        check(sites.Length == 1 && ReturnAccess.Loss(sites, covers, boxes, [0,1]) == 0 &&
            ReturnAccess.Loss(sites, covers, other, [0,1]) > .5 &&
            memory.Bind([rear], _ => 11, 130) == null, "same exposure at a different site loses the old click; replacement instances forget it");
    }
}
