namespace NeatWin.Core;

/// <summary>
/// Smart behavior B: interpret a just-finished manual move/resize and, only when the intent is
/// sufficiently clear, complete a nearby spatial alignment at the released edge. This follows the small snap
/// zones + speed gating used by mature window movers, then adds short kinematic evidence and a
/// bounded personal target prior learned from the user's own raw mouse-up rectangles.
/// </summary>
internal static class FollowHandAssistant
{
    private const int MinimumWidth = 180;
    private const int MinimumHeight = 120;
    private const double FlyThroughSpeedPixelsPerSecond = 3200.0;

    internal static FollowHandDecision Decide(
        ManualWindowGesture gesture,
        IReadOnlyList<VisibleWindow> visibleWindows,
        TidyOptions options,
        SmartInteractionContext interaction,
        SmartPersonalizationState personalization, GesturePreview? preview = null, TaskLayoutContext? task = null)
    {
        personalization = personalization.Normalize();
        var moved = visibleWindows.FirstOrDefault(item => item.Window.Handle == gesture.WindowHandle);
        if (moved is null || gesture.StartRect.IsEmpty || gesture.EndRect.IsEmpty ||
            WindowStateRules.FillsWorkArea(gesture.EndRect, gesture.WorkArea, moved.Window.Dpi))
        {
            return new FollowHandDecision(false, gesture.EndRect, FollowHandTargetKind.None, 0);
        }

        double scale = moved.Window.Dpi == 0 ? 1 : Math.Max(.5, moved.Window.Dpi / 96d);
        // A fast monitor-crossing fling is not an invitation to snap to every relation it crosses.
        // The raw endpoint still reaches the learning path with reduced confidence, but behavior B
        // stays out of the way for this gesture.
        if (double.IsFinite(gesture.EndSpeedPixelsPerSecond) &&
            gesture.EndSpeedPixelsPerSecond >= FlyThroughSpeedPixelsPerSecond * scale)
        {
            return new FollowHandDecision(false, gesture.EndRect, FollowHandTargetKind.None, 0);
        }

        var delta = Math.Max(Math.Max(Math.Abs(gesture.StartRect.Left - gesture.EndRect.Left), Math.Abs(gesture.StartRect.Top - gesture.EndRect.Top)),
            Math.Max(Math.Abs(gesture.StartRect.Right - gesture.EndRect.Right), Math.Abs(gesture.StartRect.Bottom - gesture.EndRect.Bottom)));
        if (delta < 8 * scale) return new(false, gesture.EndRect, FollowHandTargetKind.None, 0);
        int radius = SnapRadius(options.SmartStrength, scale);
        int preferredGap = (int)Math.Round(personalization.PreferredGapPixels);
        var candidates = new List<Candidate>();
        void AddSource(nint handle, RectI? rect)
        {
            var choices = preview?.For(gesture, handle, options.SmartStrength, preferredGap);
            if (choices == null) CollectGeometry(candidates, gesture, moved.Window, rect, radius, preferredGap, scale);
            else foreach (var candidate in choices)
                Add(candidates, candidate.Kind, candidate.Target, candidate.BaseScore);
        }
        AddSource(0, null);
        foreach (var other in visibleWindows)
            if (other.Window.Handle != gesture.WindowHandle && other.Window.MonitorHandle == moved.Window.MonitorHandle)
                AddSource(other.Window.Handle, other.Window.VisualRect);
        if (candidates.Count == 0)
        {
            return new FollowHandDecision(false, gesture.EndRect, FollowHandTargetKind.None, 0);
        }

        var endSpeedDip = gesture.EndSpeedPixelsPerSecond / scale;
        var speedGate = SpeedGate(endSpeedDip);
        Candidate? best = null;
        double bestScore = double.NegativeInfinity, bestBias = 0, bestPenalty = 0;
        bool keepWrap = task?.HoldsTextView(moved.Window) == true;
        foreach (var generated in candidates)
        {
            var candidate = generated;
            if (keepWrap && (candidate.Target.Width != gesture.EndRect.Width || candidate.Target.Height != gesture.EndRect.Height))
            {
                // 手摆正在使用的正文时，松手的换行宽度应保留。只在能完整放回工作区时对齐外框。
                var end = gesture.EndRect;
                var edge = candidate.Target;
                int dx = edge.Left - end.Left + edge.Right - end.Right;
                int dy = edge.Top - end.Top + edge.Bottom - end.Bottom;
                var aligned = end with { X = end.X + dx, Y = end.Y + dy };
                var area = gesture.WorkArea;
                if (aligned.Intersect(area) != aligned ||
                    dx > 0 && end.Left == area.Left || dx < 0 && end.Right == area.Right ||
                    dy > 0 && end.Top == area.Top || dy < 0 && end.Bottom == area.Bottom) continue;
                candidate = candidate with { Target = aligned };
            }
            if (task != null && (candidate.Target.Width != gesture.EndRect.Width || candidate.Target.Height != gesture.EndRect.Height))
            {
                var floor = task.MinimumSize(moved.Window.Handle);
                if (!task.Preferences.AllowUsefulResize ||
                    candidate.Target.Width < Math.Min(gesture.EndRect.Width, Math.Max(floor.Width, options.MinimumWidth * scale)) ||
                    candidate.Target.Height < Math.Min(gesture.EndRect.Height, Math.Max(floor.Height, options.MinimumHeight * scale))) continue;
            }
            if (!IsUsable(candidate.Target, gesture.WorkArea))
            {
                continue;
            }

            var correction = RectDistance(gesture.EndRect, candidate.Target);
            // A relation already satisfied at mouse-up is context, not a possible next action. If
            // zero-distance candidates remain in the competition they always look artificially
            // attractive and can suppress another nearby relation the user actually meant to finish.
            if (correction < 1.5)
            {
                continue;
            }

            var proximity = Math.Clamp(1.0 - (correction / Math.Max(8.0, radius * 2.2)), 0, 1);
            var kinematic = KinematicIntentBonus(gesture, candidate.Target);
            var attentionPenalty = AttentionConflictPenalty(moved, candidate.Target, visibleWindows, interaction, task);
            var personalBias = SmartPersonalizationLearner.FollowBias(personalization, candidate.Kind);

            var score =
                candidate.BaseScore +
                (1.35 * proximity) +
                (0.65 * speedGate) +
                (0.55 * kinematic) +
                (0.42 * personalBias) -
                (1.15 * attentionPenalty) -
                (0.020 * correction / scale);

            // 一次松手只给手下这扇窗低成本。轻度模式也读取同一场景的打断权重，在候选评分中生效。
            if (task != null)
                score -= (task.Scene?.Settings?.Weights?.Interruption ?? 1) * IntentLayoutPlanner.AttentionInterruption(
                    moved, candidate.Target, task, task.WindowHints?.FirstOrDefault(h => h.Handle == moved.Window.Handle), directSnap: true);
            if (score > bestScore)
            {
                best = candidate;
                bestScore = score; bestBias = personalBias; bestPenalty = attentionPenalty;
            }
        }

        if (best is null)
        {
            return new FollowHandDecision(false, gesture.EndRect, FollowHandTargetKind.None, 0);
        }

        var maxCorrection = options.SmartStrength switch
        {
            SmartTidyStrength.Gentle => 22.0,
            SmartTidyStrength.Assertive => 52.0,
            _ => 36.0,
        };
        var correctionDistance = RectDistance(gesture.EndRect, best.Target);
        var threshold = options.SmartStrength switch
        {
            SmartTidyStrength.Gentle => 1.55,
            SmartTidyStrength.Assertive => 1.15,
            _ => 1.35,
        };

        if (endSpeedDip > 2200)
        {
            threshold += 0.55;
        }

        var learnedTargetSupport =
            personalization.FollowGestureSamples >= 12 &&
            bestBias >= 0.30 &&
            correctionDistance <= radius &&
            bestPenalty <= 0.20 &&
            endSpeedDip <= 1500;
        var scoreAccepted = bestScore >= threshold ||
                            (learnedTargetSupport && bestScore >= threshold - 0.55);
        var shouldApply = correctionDistance <= maxCorrection * scale && scoreAccepted;
        var confidence = Math.Clamp(
            ((bestScore - 0.7) / 2.2) + (learnedTargetSupport ? 0.12 : 0),
            0,
            1);
        return new FollowHandDecision(
            shouldApply,
            shouldApply ? best.Target : gesture.EndRect,
            shouldApply ? best.Kind : FollowHandTargetKind.None,
            confidence);
    }

    internal static SmartPersonalizationState LearnFromRawGesture(
        SmartPersonalizationState personalization,
        ManualWindowGesture gesture,
        IReadOnlyList<VisibleWindow> visibleWindows)
    {
        personalization = personalization.Normalize();
        var rect = gesture.EndRect;
        var workArea = gesture.WorkArea;
        var bestKind = FollowHandTargetKind.None;
        var bestConfidence = 0.12;
        double? observedGap = null;
        double? observedRatio = null;

        var edgeDistance = new[]
        {
            Math.Abs(rect.Left - workArea.Left),
            Math.Abs(rect.Top - workArea.Top),
            Math.Abs(workArea.Right - rect.Right),
            Math.Abs(workArea.Bottom - rect.Bottom),
        }.Min();
        if (edgeDistance <= 16)
        {
            bestKind = FollowHandTargetKind.ScreenEdge;
            bestConfidence = 1.0 - (edgeDistance / 24.0);
        }

        foreach (var other in visibleWindows)
        {
            if (other.Window.Handle == gesture.WindowHandle)
            {
                continue;
            }

            var otherRect = other.Window.VisualRect;
            if (rect.VerticalOverlapRatio(otherRect) >= 0.30)
            {
                var gap = HorizontalGap(rect, otherRect);
                if (gap is >= 0 and <= 48)
                {
                    var confidence = 0.82 - (gap.Value / 90.0);
                    if (confidence > bestConfidence)
                    {
                        bestKind = FollowHandTargetKind.NeighborGap;
                        bestConfidence = confidence;
                        observedGap = gap.Value;
                    }
                }
            }

            if (rect.HorizontalOverlapRatio(otherRect) >= 0.30)
            {
                var gap = VerticalGap(rect, otherRect);
                if (gap is >= 0 and <= 48)
                {
                    var confidence = 0.82 - (gap.Value / 90.0);
                    if (confidence > bestConfidence)
                    {
                        bestKind = FollowHandTargetKind.NeighborGap;
                        bestConfidence = confidence;
                        observedGap = gap.Value;
                    }
                }
            }

            var alignmentError = new[]
            {
                Math.Abs(rect.Left - otherRect.Left),
                Math.Abs(rect.Right - otherRect.Right),
                Math.Abs(rect.Top - otherRect.Top),
                Math.Abs(rect.Bottom - otherRect.Bottom),
            }.Min();
            if (alignmentError <= 8 && 0.65 - (alignmentError / 20.0) > bestConfidence)
            {
                bestKind = FollowHandTargetKind.EdgeAlignment;
                bestConfidence = 0.65 - (alignmentError / 20.0);
            }
        }

        if (gesture.Kind != ManualGestureKind.Move && workArea.Width > 0 && workArea.Height > 0)
        {
            var widthRatio = (double)rect.Width / workArea.Width;
            var heightRatio = (double)rect.Height / workArea.Height;
            var commonRatios = new[] { 0.50, 0.60, 0.618, 2.0 / 3.0, 0.75 };
            var widthNearest = commonRatios.MinBy(value => Math.Abs(value - widthRatio));
            var heightNearest = commonRatios.MinBy(value => Math.Abs(value - heightRatio));
            var widthError = Math.Abs(widthNearest - widthRatio);
            var heightError = Math.Abs(heightNearest - heightRatio);
            var ratioError = Math.Min(widthError, heightError);
            if (ratioError <= 0.025 && 0.72 - (ratioError * 8.0) > bestConfidence)
            {
                bestKind = FollowHandTargetKind.WorkAreaRatio;
                bestConfidence = 0.72 - (ratioError * 8.0);
                observedRatio = widthError <= heightError ? widthRatio : heightRatio;
            }
        }

        // Fast releases are weaker teaching examples: they are more likely to be rough temporary
        // moves than deliberate final placement.
        bestConfidence *= SpeedGate(gesture.EndSpeedPixelsPerSecond) * 0.65 + 0.35;
        return SmartPersonalizationLearner.LearnFollowGesture(
            personalization,
            bestKind,
            observedGap,
            observedRatio,
            Math.Clamp(bestConfidence, 0.08, 1.0));
    }

    internal static int SnapRadius(SmartTidyStrength strength, double scale) =>
        (int)Math.Round((strength switch { SmartTidyStrength.Gentle => 14, SmartTidyStrength.Assertive => 30, _ => 22 }) * scale);

    // Geometry is independent of pointer speed, foreground attention and the identity of the
    // eventual task partner. Each source is reusable separately after those facts are known.
    internal static List<Candidate> Geometry(ManualWindowGesture gesture, WindowSnapshot moved, RectI? neighbor,
        int radius, int gap, double scale)
    {
        var choices = new List<Candidate>();
        CollectGeometry(choices, gesture, moved, neighbor, radius, gap, scale);
        return choices;
    }

    private static void CollectGeometry(List<Candidate> choices, ManualWindowGesture gesture,
        WindowSnapshot moved, RectI? neighbor, int radius, int gap, double scale)
    {
        var release = gesture.EndRect;
        if (gesture.Kind == ManualGestureKind.Move)
        {
            if (neighbor is { } other)
            {
                AddNeighborCandidates(choices, release, other, gap, radius);
                AddAlignmentCandidates(choices, release, other, radius);
            }
            else
            {
                AddScreenCandidates(choices, gesture, radius);
                int centerX = gesture.WorkArea.Left + (gesture.WorkArea.Width - release.Width) / 2;
                if (!gesture.WorkArea.IsEmpty && Math.Abs(release.Left - centerX) <= radius &&
                    Math.Abs(gesture.StartRect.Left - centerX) - Math.Abs(release.Left - centerX) >= 24 * scale)
                    Add(choices, FollowHandTargetKind.EdgeAlignment, release with { X = centerX }, 1.05);
            }
        }
        else if (moved.IsResizable && !gesture.WorkArea.IsEmpty)
            AddResizeEdges(choices, gesture, neighbor, radius, scale);
    }

    private static void AddScreenCandidates(
        ICollection<Candidate> candidates,
        ManualWindowGesture gesture,
        int radius)
    {
        var rect = gesture.EndRect;
        var area = gesture.WorkArea;
        if (area.IsEmpty)
        {
            return;
        }

        AddTranslatedEdgeCandidate(candidates, rect, area.Left - rect.Left, horizontal: true, radius);
        AddTranslatedEdgeCandidate(candidates, rect, area.Right - rect.Right, horizontal: true, radius);
        AddTranslatedEdgeCandidate(candidates, rect, area.Top - rect.Top, horizontal: false, radius);
        AddTranslatedEdgeCandidate(candidates, rect, area.Bottom - rect.Bottom, horizontal: false, radius);
    }

    private static void AddTranslatedEdgeCandidate(
        ICollection<Candidate> candidates,
        RectI rect,
        int shift,
        bool horizontal,
        int radius)
    {
        if (Math.Abs(shift) > radius)
        {
            return;
        }

        var target = horizontal
            ? new RectI(rect.X + shift, rect.Y, rect.Width, rect.Height)
            : new RectI(rect.X, rect.Y + shift, rect.Width, rect.Height);
        Add(candidates, FollowHandTargetKind.ScreenEdge, target, 0.92);
    }

    private static void AddNeighborCandidates(ICollection<Candidate> candidates, RectI rect, RectI other, int gap, int radius)
    {
        if (rect.VerticalOverlapRatio(other) >= .25)
        {
            AddNear(rect with { X = other.Left - gap - rect.Width });
            AddNear(rect with { X = other.Right + gap });
        }
        if (rect.HorizontalOverlapRatio(other) >= .25)
        {
            AddNear(rect with { Y = other.Top - gap - rect.Height });
            AddNear(rect with { Y = other.Bottom + gap });
        }

        void AddNear(RectI target)
        {
            if (Math.Abs(rect.X - target.X) + Math.Abs(rect.Y - target.Y) <= radius * 2)
                Add(candidates, FollowHandTargetKind.NeighborGap, target, 1.08);
        }
    }

    private static void AddAlignmentCandidates(ICollection<Candidate> candidates, RectI rect, RectI other, int radius)
    {
        if (rect.VerticalOverlapRatio(other) >= 0.18 || RectI.IntervalGap(rect.Top, rect.Bottom, other.Top, other.Bottom) <= 48)
        {
            if (Math.Abs(rect.Left - other.Left) <= radius)
            {
                Add(candidates, FollowHandTargetKind.EdgeAlignment, new RectI(other.Left, rect.Top, rect.Width, rect.Height), 0.82);
            }
            if (Math.Abs(rect.Right - other.Right) <= radius)
            {
                Add(candidates, FollowHandTargetKind.EdgeAlignment, new RectI(other.Right - rect.Width, rect.Top, rect.Width, rect.Height), 0.82);
            }
        }

        if (rect.HorizontalOverlapRatio(other) >= 0.18 || RectI.IntervalGap(rect.Left, rect.Right, other.Left, other.Right) <= 48)
        {
            if (Math.Abs(rect.Top - other.Top) <= radius)
            {
                Add(candidates, FollowHandTargetKind.EdgeAlignment, new RectI(rect.Left, other.Top, rect.Width, rect.Height), 0.82);
            }
            if (Math.Abs(rect.Bottom - other.Bottom) <= radius)
            {
                Add(candidates, FollowHandTargetKind.EdgeAlignment, new RectI(rect.Left, other.Bottom - rect.Height, rect.Width, rect.Height), 0.82);
            }
        }
    }

    // 只替用户收尾刚拖过的边。另一侧可能已经贴屏，整窗平移会破坏这个锚点。
    private static void AddResizeEdges(ICollection<Candidate> candidates, ManualWindowGesture gesture,
        RectI? neighbor, int radius, double scale)
    {
        var start = gesture.StartRect;
        var end = gesture.EndRect;
        var area = gesture.WorkArea;
        void Consider(int previous, int current, int anchor, FollowHandTargetKind kind, Func<int, RectI> correct)
        {
            var travel = Math.Abs(current - previous);
            var shift = Math.Abs(anchor - current);
            if (travel < 8 * scale || shift == 0 || shift > Math.Min(radius, travel * .55 + 1) ||
                Math.Abs(previous - anchor) < shift + 4 * scale) return;
            var target = correct(anchor);
            if (target.Intersect(area) == target)
                Add(candidates, kind, target, kind == FollowHandTargetKind.NeighborGap ? 1.08 : 1.0);
        }

        void Left(int anchor, FollowHandTargetKind kind) => Consider(start.Left, end.Left, anchor, kind,
            x => end with { X = x, Width = end.Right - x });
        void Right(int anchor, FollowHandTargetKind kind) => Consider(start.Right, end.Right, anchor, kind,
            x => end with { Width = x - end.Left });
        void Top(int anchor, FollowHandTargetKind kind) => Consider(start.Top, end.Top, anchor, kind,
            y => end with { Y = y, Height = end.Bottom - y });
        void Bottom(int anchor, FollowHandTargetKind kind) => Consider(start.Bottom, end.Bottom, anchor, kind,
            y => end with { Height = y - end.Top });

        if (neighbor is not { } other)
        {
            Left(area.Left, FollowHandTargetKind.ScreenEdge);
            Right(area.Right, FollowHandTargetKind.ScreenEdge);
            Top(area.Top, FollowHandTargetKind.ScreenEdge);
            Bottom(area.Bottom, FollowHandTargetKind.ScreenEdge);
            // 一次角拖会同时移动两边，可以一起对齐，并保留另一个角。
            var horizontal = candidates.FirstOrDefault(c => c.Target.Width != end.Width)?.Target;
            var vertical = candidates.FirstOrDefault(c => c.Target.Height != end.Height)?.Target;
            if (horizontal is { } x && vertical is { } y)
            {
                var corner = new RectI(x.X, y.Y, x.Width, y.Height);
                if (RectDistance(end, corner) <= radius)
                    Add(candidates, FollowHandTargetKind.ScreenEdge, corner, 1.65);
            }
            // 固定边已经贴屏时，屏幕中线也是可见的分栏目标。
            if (Math.Abs(end.Left - area.Left) <= 4 * scale) Right(area.Left + area.Width / 2, FollowHandTargetKind.WorkAreaRatio);
            if (Math.Abs(end.Right - area.Right) <= 4 * scale) Left(area.Left + area.Width / 2, FollowHandTargetKind.WorkAreaRatio);
            if (Math.Abs(end.Top - area.Top) <= 4 * scale) Bottom(area.Top + area.Height / 2, FollowHandTargetKind.WorkAreaRatio);
            if (Math.Abs(end.Bottom - area.Bottom) <= 4 * scale) Top(area.Top + area.Height / 2, FollowHandTargetKind.WorkAreaRatio);
            return;
        }
        if (end.VerticalOverlapRatio(other) >= .25)
        {
            Right(other.Left, FollowHandTargetKind.NeighborGap);
            Left(other.Right, FollowHandTargetKind.NeighborGap);
        }
        if (end.HorizontalOverlapRatio(other) >= .25)
        {
            Bottom(other.Top, FollowHandTargetKind.NeighborGap);
            Top(other.Bottom, FollowHandTargetKind.NeighborGap);
        }
    }

    private static double KinematicIntentBonus(ManualWindowGesture gesture, RectI target)
    {
        var samples = gesture.PointerSamples;
        if (samples.Count < 3)
        {
            return 0.35;
        }

        var last = samples[^1];
        var startIndex = samples.Count - 2;
        while (startIndex > 0 && last.ElapsedMilliseconds - samples[startIndex].ElapsedMilliseconds < 90)
        {
            startIndex--;
        }

        var start = samples[startIndex];
        var dt = Math.Max(1, last.ElapsedMilliseconds - start.ElapsedMilliseconds) / 1000.0;
        var vx = (last.Point.X - start.Point.X) / dt;
        var vy = (last.Point.Y - start.Point.Y) / dt;
        var speed = Math.Sqrt((vx * vx) + (vy * vy));
        if (speed < 35)
        {
            // A deliberate settle/dwell near a target is strong evidence even without direction.
            return 0.85;
        }

        var correctionX = CenterX(target) - CenterX(gesture.EndRect);
        var correctionY = CenterY(target) - CenterY(gesture.EndRect);
        var correctionLength = Math.Sqrt((correctionX * correctionX) + (correctionY * correctionY));
        if (correctionLength < 1)
        {
            return 1.0;
        }

        var cosine = ((vx * correctionX) + (vy * correctionY)) / Math.Max(1, speed * correctionLength);
        return Math.Clamp((cosine + 1.0) / 2.0, 0, 1);
    }

    private static double AttentionConflictPenalty(VisibleWindow moved, RectI target,
        IReadOnlyList<VisibleWindow> visibleWindows, SmartInteractionContext interaction, TaskLayoutContext? task)
    {
        var penalty = 0.0;
        var source = moved.Window;
        foreach (var other in visibleWindows)
        {
            var peer = other.Window;
            if (peer.Handle == source.Handle) continue;

            // 现有的叠放已经属于用户的落点。只计算候选新遮住的部分，并按被遮窗口的用途计价。
            bool peerOnTop = peer.ZOrder < source.ZOrder;
            var covered = peerOnTop ? source : peer;
            var hint = task?.WindowHints?.FirstOrDefault(h => h.Handle == covered.Handle);
            var regions = task == null ? [] : IntentLayoutPlanner.ProtectedRegions(covered, task);
            var oldContent = covered.VisualRect;
            var nextContent = peerOnTop ? target : oldContent;
            var oldCover = peerOnTop ? peer.VisualRect : source.VisualRect;
            var nextCover = peerOnTop ? peer.VisualRect : target;
            static double Covered(RectI region, RectI cover) =>
                region.Intersect(cover).Area / (double)Math.Max(1, region.Area);
            var loss = regions.Length == 0
                ? Covered(nextContent, nextCover) - Covered(oldContent, oldCover)
                : regions.Max(r => Covered(r.Project(nextContent), nextCover) - Covered(r.Project(oldContent), oldCover));
            var weight = covered.IsForeground ? 2.0 : hint is { PassiveVisual: true } or { MediaCompanion: true }
                ? 1.2 : .30 + interaction.AttentionFor(covered.Handle);
            penalty += Math.Max(0, loss) * weight;
        }
        return Math.Clamp(penalty, 0, 2.0);
    }

    private static void Add(
        ICollection<Candidate> candidates,
        FollowHandTargetKind kind,
        RectI target,
        double baseScore)
    {
        if (target.Width < MinimumWidth || target.Height < MinimumHeight)
        {
            return;
        }

        if (candidates.Any(item => item.Target == target))
        {
            return;
        }

        candidates.Add(new Candidate(kind, target, baseScore));
    }

    private static bool IsUsable(RectI rect, RectI workArea)
    {
        if (rect.Width < MinimumWidth || rect.Height < MinimumHeight)
        {
            return false;
        }

        if (workArea.IsEmpty)
        {
            return true;
        }

        var visible = rect.Intersect(workArea).Area;
        return visible >= rect.Area * 0.80;
    }

    private static double SpeedGate(double pixelsPerSecond)
    {
        if (!double.IsFinite(pixelsPerSecond) || pixelsPerSecond <= 0)
        {
            return 1.0;
        }

        // Smooth rather than binary so a normal quick drag still receives some assistance while a
        // monitor-crossing fling is effectively ignored.
        return 1.0 / (1.0 + Math.Pow(pixelsPerSecond / 1200.0, 2.0));
    }

    private static int? HorizontalGap(RectI a, RectI b)
    {
        if (a.Right <= b.Left)
        {
            return b.Left - a.Right;
        }
        if (b.Right <= a.Left)
        {
            return a.Left - b.Right;
        }
        return null;
    }

    private static int? VerticalGap(RectI a, RectI b)
    {
        if (a.Bottom <= b.Top)
        {
            return b.Top - a.Bottom;
        }
        if (b.Bottom <= a.Top)
        {
            return a.Top - b.Bottom;
        }
        return null;
    }

    private static double RectDistance(RectI first, RectI second)
    {
        var dx = CenterX(second) - CenterX(first);
        var dy = CenterY(second) - CenterY(first);
        var dw = second.Width - first.Width;
        var dh = second.Height - first.Height;
        return Math.Sqrt((dx * dx) + (dy * dy) + (0.35 * dw * dw) + (0.35 * dh * dh));
    }

    private static double CenterX(RectI rect) => (rect.Left + rect.Right) / 2.0;
    private static double CenterY(RectI rect) => (rect.Top + rect.Bottom) / 2.0;

    internal sealed record Candidate(FollowHandTargetKind Kind, RectI Target, double BaseScore);
}
