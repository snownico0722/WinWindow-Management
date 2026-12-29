using NeatWin.Core;

internal static class GesturePreviewChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var area = new RectI(0, 0, 1920, 1040);
        var start = new RectI(200, 100, 540, 530);
        var end = start with { X = 395 };
        WindowSnapshot Window(int id, RectI rect) => new(id, rect, rect, area, 1, default, true, id == 1, true,
            id - 1, 96, (uint)id);
        var original = new[] { Window(1, start), Window(2, new(948, 140, 550, 525)), Window(3, new(1500, 790, 300, 245)) };
        var gesture = new ManualWindowGesture(1, start, end, area, ManualGestureKind.Move, [], 230, 400) { ProcessId = 1 };
        WindowSnapshot[] At(RectI released) => [Window(1, released), original[1], original[2]];
        var desktop = new GesturePreviewDesktop(original);
        var preview = desktop.Prepare(gesture, 500)!;
        var live = At(end);
        var visible = new VisibilityAnalyzer().SelectVisibleWorkingSet(live);
        var analyzer = new VisibilityAnalyzer();
        check(preview.Matches(gesture, live, 1, 550) &&
            preview.WorkingSet(gesture, live, false, false)!.SequenceEqual(analyzer.SelectVisibleWorkingSet(live, includeStackAccess: true)),
            "the first drag precomputes the same visible working surfaces as a fresh capture");
        var jitter = gesture with { EndRect = end with { X = end.X + 7 } };
        check(preview.Matches(jitter, At(jitter.EndRect), 1, 585) &&
            preview.WorkingSet(jitter, At(jitter.EndRect), false, false) == null,
            "release drift recomputes visibility rather than reusing stale exposure");
        var task = new TaskLayoutContext(RecentGesture: gesture, GestureAnchor: 1, Focus: new(1, 2, 1));
        var fast = gesture with { EndSpeedPixelsPerSecond = 3500 };
        check(GesturePlacement.Resolve(task, visible).ReleaseIntent != null &&
            GesturePlacement.Resolve(task with { RecentGesture = fast }, visible).ReleaseIntent == null,
            "precomputed geometry cannot override release speed");
        check(!preview.Matches(gesture, live, 2, 550) && !preview.Matches(gesture, live, 1, 1000) &&
            !preview.Matches(gesture, At(end with { Y = 15 }), 1, 550) &&
            !preview.Matches(gesture, [live[0], live[1] with { IsResizable = false }, live[2]], 1, 550) &&
            !preview.Matches(gesture, [live[0], live[1] with { ProcessId = 25 }, live[2]], 1, 550) &&
            !preview.Matches(gesture, [live[0] with { Dpi = 144 }, live[1], live[2]], 1, 550) &&
            !preview.Matches(gesture, [live[0] with { MonitorHandle = 2 }, live[1], live[2]], 1, 550) &&
            !preview.Matches(gesture, [live[0], live[1]], 1, 550),
            "stale time, real frame, display, focus, peer identity, membership or state invalidates preview");
        var session = new TaskLayoutSession();
        var clock = DateTimeOffset.UnixEpoch;
        session.Gesture(gesture, clock);
        var reusedHandle = new[] { live[0] with { ProcessId = 90 }, live[1], live[2] };
        check(session.Capture(reusedHandle, new(), [], null, clock) is { GestureAnchor: 0, RecentGesture: null },
            "a reused HWND cannot inherit the released process's task anchor");
        var full = new GesturePreviewDesktop(original, full: true, rescue: true).Prepare(gesture, 500)!;
        check(full.WorkingSet(gesture, live, true, true)!.SequenceEqual(analyzer.SelectForManualArrange(live, true)) &&
            full.WorkingSet(gesture, live, false, true) == null && full.WorkingSet(gesture, live, true, false) == null,
            "full and standard visibility caches respect their membership and rescue settings");

        var cache = new GesturePreviewCache();
        int captures = 0;
        using var started = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        cache.Begin(() =>
        {
            Interlocked.Increment(ref captures);
            started.Set();
            if (!resume.Wait(3000)) throw new TimeoutException();
            return new(original);
        });
        var first = cache.Offer(gesture, 500);
        bool activeWorker = started.Wait(3000);
        _ = cache.Offer(gesture with { EndRect = start with { X = 25 } }, 520);
        var last = cache.Offer(jitter, 550);
        resume.Set();
        var done = last.Wait(3000);
        var result = cache.Take(jitter, At(jitter.EndRect), 1, 565);
        check(activeWorker && done && ReferenceEquals(first, last) && captures == 1 && result?.Exact(jitter) == true &&
            cache.Take(jitter, At(jitter.EndRect), 1, 570) == null,
            "one worker captures the cold desktop once, replaces queued frames and consumes only its latest candidate");
        cache.Begin(() => new(original));
        cache.Offer(gesture, 600).Wait(3000);
        var heartbeat = cache.Offer(gesture, 1800);
        var held = cache.Take(gesture, live, 1, 1850);
        check(heartbeat.IsCompletedSuccessfully && held?.SampledAt == 600,
            "holding position refreshes the same geometry without another worker or desktop capture");
        cache.Begin(() => new(original));
        _ = cache.Offer(gesture, 600);
        cache.Clear();
        check(cache.Take(gesture, live, 1, 610) == null, "cancelled gesture cannot publish an old result");
        var onePixel = gesture with { EndRect = end with { X = end.X + 1 } };
        foreach (bool back in new[] { false, true })
        {
            cache.Begin(() => new(original));
            cache.Offer(gesture, 900).GetAwaiter().GetResult();
            cache.Offer(onePixel, 925).GetAwaiter().GetResult();
            var release = back ? gesture : onePixel;
            var atRelease = At(release.EndRect);
            var chosen = cache.Take(release, atRelease, 1, 928);
            check(chosen?.WorkingSet(release, atRelease, false, false)?.SequenceEqual(
                analyzer.SelectVisibleWorkingSet(atRelease, includeStackAccess: true)) == true &&
                cache.LastTake.Outcome == (back ? "previous" : "available"),
                $"one pixel counts at a release and after returning to the previous frame (back={back})");
        }
        cache.Begin(() => new(original));
        cache.Offer(gesture, 1200).GetAwaiter().GetResult();
        cache.Offer(onePixel, 1640).GetAwaiter().GetResult();
        check(cache.Take(gesture, live, 1, 1660) == null,
            "a neighboring sample cannot renew expired geometry");
        cache.Begin(() => new(original));
        cache.Offer(gesture, 1700).GetAwaiter().GetResult();
        cache.Offer(onePixel, 1725).GetAwaiter().GetResult();
        check(cache.Take(gesture, reusedHandle, 1, 1730) == null,
            "returning to an earlier exact frame still verifies the real window instance");
    }
}
