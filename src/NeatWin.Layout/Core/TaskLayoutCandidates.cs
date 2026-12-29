namespace NeatWin.Core;

internal static partial class IntentLayoutPlanner
{
    // 屏内微调按物理像素计，不给窗口提前预留边距。
    private const int MinEdgeInset = 5, MaxEdgeInset = 10;

    // 已经落在屏内微调范围时，不能为了消除同量级的遮挡再把它推回屏边。
    internal static bool AtInset(RectI a, RectI b, RectI area)
    {
        if (b.Left < a.Left) (a, b) = (b, a);
        int overlap = a.Right - b.Left;
        static bool Near(int gap, int overlap) => gap is >= MinEdgeInset and <= MaxEdgeInset &&
            gap - overlap is >= 0 and < MinEdgeInset;
        return overlap is > 0 and <= MaxEdgeInset && a.Intersect(area) == a && b.Intersect(area) == b &&
            (Near(a.Left - area.Left, overlap) || Near(area.Right - b.Right, overlap));
    }

    // 两栏互相压住时，比较原尺寸横移和把后窗单侧深遮挡分给两侧。
    // 只让当前两窗参与。仍由规划器统一检查回拖、受保护区域、手势权限和实际收益。
    private sealed record LateralRelief(Candidate Move, int Stationary, double Gain, bool Readable, int BalancedPeer, Candidate? InsetOf = null);

    private static LateralRelief[] FindLateralReliefs(VisibleWindow[] group, RectI[] original, RectI area,
        TaskLayoutContext context, TaskEvidence[] relations, AttentionTarget[]? goals,
        WindowLayoutObjective[] objectives, WindowSnapshot[] obstacles, int[] order, bool revealOnly, ReturnAccess[] sites)
    {
        if (goals == null || !context.PairPlanningEnabled || context.GeometryOnlyWindow != 0 ||
            context.Focus is not { Main: not 0 } focus || focus.Evidence == "handoff" ||
            focus.NavigationAncestors is { Length: > 0 } || focus.Navigation is { Length: > 0 } ||
            context.Decision.Occasion == LayoutOccasion.Departure) return [];
        int main = Array.FindIndex(group, v => v.Window.Handle == focus.Main);
        if (main < 0 || context.HoldsWorkAreaFrame(group[main].Window)) return [];
        int peer = -1;
        foreach (var relation in relations)
        {
            int i = relation.First == main ? relation.Second : relation.Second == main ? relation.First : -1;
            if (i < 0 || relation.Purpose == "alternate") continue;
            var other = group[i].Window;
            if (focus.Companion != 0 && focus.Companion != other.Handle) continue;
            // 缺少输入时，明确整理允许从已露出的工作面寻找唯一搭档，普通切换仍需共同使用证据。
            bool working = relation.Purpose is "read-together" or "keep-in-view" || context.HasSharedView(other.Handle);
            if (!working && !(context.ExplicitArrange && group[i].VisibleRatio >= .35)) continue;
            if (!OverlappingColumns(group[main].Window, other)) continue;
            if (peer >= 0) return []; // 有多个可能的对侧工作窗，交给完整求解。
            peer = i;
        }
        if (peer < 0) return [];
        int left = original[main].Left < original[peer].Left ? main : peer;
        int right = left == main ? peer : main;
        if (PairPreferenceFor(group[left].Window.Handle, group[right].Window.Handle, context) is
            { HasPlacementTarget: true } or { Order: 1 }) return [];
        var a = original[left];
        var b = original[right];
        int overlap = a.Right - b.Left;
        // 位置和宽度偏好由各自的代价项比较。未满足的内容需求仍要比较分宽，
        // 不让一条位置偏好排除整组平移，继而只剩下重排两扇窗的方案。
        bool compareSizes = context.ReleaseIntent is { EditedWidth: true } or { EditedHeight: true };
        foreach (int i in new[] { left, right })
        {
            var w = group[i].Window;
            var r = original[i];
            var hint = context.WindowHints?.FirstOrDefault(h => h.Handle == w.Handle);
            if (r.Top < area.Top || r.Bottom > area.Bottom || hint?.InitialTextPlacement == true) return [];
            if (r.Width < .72 * goals[i].Width || r.Height < .72 * goals[i].Height ||
                hint?.UsefulWidthDip > 0 && r.Width < goals[i].Width ||
                hint?.UsefulHeightDip > 0 && r.Height < goals[i].Height ||
                goals[i].LearnedWidth && r.Width != goals[i].WidthFor(r.Width, area.Width) ||
                goals[i].LearnedHeight && r.Height != goals[i].HeightFor(r.Height, area.Height))
                compareSizes = true;
        }
        if (!compareSizes && AtInset(a, b, area)) return [];
        var neighbors = group.Where((_, i) => i != main && i != peer).ToArray();
        var others = neighbors.Select(v => v.Window).Concat(obstacles).ToArray();
        // 外侧已有另一块工作面时，最多让到它的边界。给另一侧分配剩余位移。
        int Room(int i, bool moveLeft, int beyond = 0)
        {
            var w = group[i].Window;
            if (!goals[i].Movable || w.Handle == context.GestureAnchor || context.RecentGesture?.WindowHandle == w.Handle)
                return 0;
            var r = original[i];
            int room = (moveLeft ? r.Left - area.Left : area.Right - r.Right) + beyond;
            foreach (var other in others)
            {
                var box = other.VisualRect;
                if (box.Bottom <= r.Top || box.Top >= r.Bottom || other.IsLocalTo(w)) continue;
                if (other.ZOrder > w.ZOrder && !context.HasRecentInput(other.Handle) &&
                    !context.HasSharedView(other.Handle) &&
                    !neighbors.Any(v => v.Window.Handle == other.Handle && v.VisibleRatio >= .35)) continue;
                if (moveLeft && box.Left < r.Left) room = Math.Min(room, r.Left - box.Right);
                if (!moveLeft && box.Right > r.Right) room = Math.Min(room, box.Left - r.Right);
            }
            return Math.Max(0, room);
        }
        int roomLeft = Room(left, true);
        int roomRight = Room(right, false);
        // 在同一套介入代价下比较单窗与两窗。另一侧仅剩极窄空隙时，多挪一扇并不划算。
        // 同样能完全让开时先保住前台。单边足够就不拆成两次干预。
        var choices = new List<LateralRelief>(4);
        bool rearLeft = peer == left;
        int leftOnly = Math.Min(overlap, roomLeft);
        int rightOnly = Math.Min(overlap, roomRight);
        if (peer == left) Offer(leftOnly, 0);
        Offer(0, rightOnly);
        if (peer == right) Offer(leftOnly, 0);
        if (leftOnly > 0 && rightOnly > 0 && Math.Max(leftOnly, rightOnly) < overlap)
        {
            int recover = Math.Min(overlap, leftOnly + rightOnly);
            int leftShift = peer == left ? leftOnly : recover - rightOnly;
            Offer(leftShift, recover - leftShift);
        }
        // 不只比较起点和尽头。外侧刚好不再遮住历史入口、内侧刚好满足已知内容宽度时，
        // 多走一步的收益会改变。只试这几个几何边界，沿用两种层序和全部保护检查。
        void Boundary(int i, int distance, int maximum)
        {
            if (distance <= 0 || distance >= maximum) return;
            Offer(i == left ? distance : 0, i == right ? distance : 0);
        }
        foreach (var site in sites)
        {
            if (site.Site.IsEmpty) continue;
            if (site.Site.Bottom > a.Top && site.Site.Top < a.Bottom)
                Boundary(left, a.Left - site.Site.Right, leftOnly);
            if (site.Site.Bottom > b.Top && site.Site.Top < b.Bottom)
                Boundary(right, site.Site.Left - b.Right, rightOnly);
        }
        foreach (int i in new[] { left, right })
        {
            var w = group[i].Window;
            if (!goals[i].LearnedWidth && !(context.WindowHints?.Any(h => h.Handle == w.Handle && h.UsefulWidthDip > 0) == true))
                continue;
            int uncovered = original[i].Width - overlap;
            int missing = goals[i].Width - uncovered;
            Boundary(left, missing, leftOnly);
            Boundary(right, missing, rightOnly);
        }
        // 剩余遮挡深时，后窗再向外挪一段，比较把损失分摊到两侧的效果。
        // 先扣掉已经出屏的部分。只让后窗向外越界，刚松手的窗口仍由原有权限保护。
        var rear = group[peer].Window;
        int outer = rearLeft ? area.Left - a.Left : b.Right - area.Right;
        if (!revealOnly && roomLeft + roomRight < overlap && rear.ZOrder > group[main].Window.ZOrder &&
            !rear.IsForeground && !context.HoldsTextView(rear) && original[main].Intersect(area) == original[main] &&
            !WindowStateRules.FillsSide(rear.VisualRect, area))
        {
            var budget = BleedBudget(rear, context, balance: true);
            int room = Room(peer, rearLeft, rearLeft ? budget.Left : budget.Right);
            // 另一边有可用空间时，按两扇同轮平移后的剩余压力计算。否则先花掉
            // 后窗外缘，下一轮又能挪前窗，反复纠正。前台是否值得动仍由单窗方案竞争。
            int frontShift = rearLeft ? roomRight : roomLeft;
            // 另一侧只剩出血量级的空间时，不为这几像素牵动前台。
            if (frontShift <= MaxEdgeInset) frontShift = 0;
            int shift = Math.Min(room, (overlap - frontShift - outer) / 2);
            if (shift > 0 && outer + shift > 0)
                Offer(rearLeft ? shift : frontShift, rearLeft ? frontShift : shift, balance: true);
        }
        return choices.ToArray();

        void Offer(int leftShift, int rightShift, bool balance = false, Candidate? insetOf = null)
        {
            if (leftShift + rightShift == 0) return;
            var frames = (RectI[])original.Clone();
            frames[left] = a with { X = a.X - leftShift };
            frames[right] = b with { X = b.X + rightShift };

            // 用相同的内容框和第三窗遮挡并集模拟两种前后台。普通平移不允许牺牲任一方。
            // 只有背景窗可以用切回后的边缘损失换取当前正文收益，且必须胜过只挪到屏边。
            double gain = 0, balanceGain = 0;
            bool readable = !compareSizes;
            foreach (int i in new[] { main, peer })
            {
                int j = i == main ? peer : main;
                var w = group[i].Window;
                var content = objectives[i].Content;
                var cells = content == null ? context.InteractionCells?.GetValueOrDefault(w.Handle) : null;
                foreach (bool behind in new[] { false, true })
                {
                    int rank = behind ? Math.Max(w.ZOrder, group[j].Window.ZOrder) :
                        Math.Min(w.ZOrder, group[j].Window.ZOrder);
                    var covers = others.Where(o => o.ZOrder < rank && !o.IsLocalTo(w)).Select(o => o.VisualRect).ToArray();
                    OcclusionMetrics.Exposure View(RectI frame, RectI partner) =>
                        ScreenExposure(content?.Content(frame) ?? frame, behind ? covers.Append(partner) : covers, area, w.Dpi, cells);
                    var before = View(original[i], original[j]);
                    var after = View(frames[i], frames[j]);
                    double pixels = after.Visible - before.Visible;
                    double useful = after.WeightedVisible - before.WeightedVisible;
                    if (!balance || i != peer)
                    {
                        if (pixels < 0 || useful < 0) return;
                        gain += pixels;
                    }
                    else
                    {
                        // 要能直接抓回窗口。已知正文或交互热区优先于通用的中心假设。
                        var access = ScreenExposure(frames[i], behind ? covers.Append(frames[j]) : covers, area, w.Dpi);
                        if (!AttentionLayout.UsableOuterEdge(frames[i], area, access, w.Dpi)) return;
                        int edge = rearLeft ? Math.Max(original[i].Left, area.Left) :
                            Math.Min(original[i].Right, area.Right) - original[i].Width;
                        var inside = View(original[i] with { X = edge }, frames[j]);
                        if (behind && (useful <= 0 || after.WeightedVisible <= inside.WeightedVisible)) return;
                        // 屏内这一段与普通平移同价，仅对继续向外的部分核算正文增减。
                        gain += inside.Visible - before.Visible;
                        balanceGain += after.WeightedVisible - inside.WeightedVisible;
                    }
                    // 无论还剩多少重叠，都可以参与比较。可读性不足时继续求解改宽等方案。
                    if (!after.Fits(content?.Content(frames[i]) ?? frames[i], .72 * goals[i].Width, .72 * goals[i].Height))
                        readable = false;
                }
            }
            // 仅给另一扇窗腾地不足以牺牲这扇窗。当前多看见的内容还应抵过切回时仍在屏外的部分。
            if (balance && balanceGain <= 0) return;
            gain += balanceGain;
            if (gain <= 0) return;
            string source = balance ? "lateral-balance" : insetOf != null ? "lateral-inset" : "lateral-relief";
            var move = new Candidate(source, frames, order);
            choices.Add(new(move, leftShift == 0 ? left : rightShift == 0 ? right : -1,
                gain, readable, balance ? peer : -1, insetOf));

            // 出血是在屏内少走几像素。只给一扇本来就要横移、几乎贴边且两窗宽度能放下的窗
            // 试一个相邻落点。空间紧张时不预扣宽度，不另挪同伴，不动用户的原位。
            if (insetOf != null || balance || !readable || a.Width + b.Width > area.Width ||
                leftShift + rightShift != overlap || leftShift != 0 && rightShift != 0) return;
            int moving = leftShift > 0 ? left : right;
            int distance = moving == left ? frames[left].Left - area.Left : area.Right - frames[right].Right;
            if (distance is < 0 or >= MinEdgeInset || WindowStateRules.FillsSide(frames[moving], area)) return;
            int inset = Math.Clamp((int)Math.Round(MinEdgeInset * group[moving].Window.Dpi / 96d),
                MinEdgeInset, MaxEdgeInset);
            // 高 DPI 的首选值若会损失过多有效宽度，再比较最小的物理像素调整。
            // 两者都只和原移动方案比，任何一个胜出后不再作第二次微调。
            TryInset(inset);
            if (inset > MinEdgeInset) TryInset(MinEdgeInset);
            void TryInset(int pixels)
            {
                int shorter = overlap - (pixels - distance);
                if (shorter > 0) Offer(moving == left ? shorter : 0, moving == right ? shorter : 0, insetOf: move);
            }
        }
    }

    private static void AddClippedEdgeRepairs(List<Candidate> candidates, VisibleWindow[] windows, RectI[] original,
        RectI area, TaskLayoutContext context, AttentionTarget[]? goals, int[] order)
    {
        if (!context.Preferences.AllowUsefulResize) return;
        for (int i = 0; i < windows.Length; i++)
        {
            var window = windows[i].Window;
            if (!window.IsResizable || goals?[i].Resizable == false || context.HoldsTextView(window) ||
                window.Handle == context.GestureAnchor) continue;
            var rect = original[i];
            var inside = rect.Intersect(area);
            if (inside.IsEmpty || inside == rect) continue;
            // 只修超出工作区的那一边。把整窗平移进屏会把已露出的内容挪到邻窗上；两种代价应在同轮比较。
            if (inside.Width < rect.Width) Add(rect with { X = inside.X, Width = inside.Width });
            if (inside.Height < rect.Height) Add(rect with { Y = inside.Y, Height = inside.Height });
            if (inside.Width < rect.Width && inside.Height < rect.Height) Add(inside);
            void Add(RectI target)
            {
                var frames = (RectI[])original.Clone();
                frames[i] = target;
                candidates.Add(new("clipped-edge-repair", frames, order));
            }
        }
    }

    // 两窗已有参考关系时，允许只平移遮挡的一方。沿实际相邻边界求最短让位，保留字号、另一轴和所有其他窗。
    // 普通切换与多跳导航没有给出并看意图。中心重合时也没有方向依据，不凭枚举顺序选边。
    private static void AddReferenceClearance(List<Candidate> candidates, VisibleWindow[] windows, RectI[] original,
        RectI area, int gap, TaskLayoutContext context, AttentionTarget[]? goals, int[] order)
    {
        if (context.Focus is not { Main: not 0, Companion: not 0, Evidence: "recent-switch-pair", Switches: >= 2 } focus ||
            focus.Navigation is { Length: > 0 } || !context.PairPlanningEnabled) return;
        int main = Array.FindIndex(windows, w => w.Window.Handle == focus.Main);
        int peer = Array.FindIndex(windows, w => w.Window.Handle == focus.Companion);
        if (main < 0 || peer < 0 || original[main].Intersect(original[peer]).IsEmpty) return;
        Add(main, peer);
        Add(peer, main);

        void Add(int moved, int fixedIndex)
        {
            var window = windows[moved].Window;
            if (goals?[moved].Movable == false || window.Handle == context.GestureAnchor || context.HoldsTextView(window)) return;
            var rect = original[moved];
            var other = original[fixedIndex];
            int dx = Math.Sign((long)rect.Left + rect.Right - other.Left - other.Right);
            int dy = Math.Sign((long)rect.Top + rect.Bottom - other.Top - other.Bottom);
            if (dx != 0 && rect.Width <= area.Width)
                Offer(rect with { X = Math.Clamp(dx < 0 ? other.Left - gap - rect.Width : other.Right + gap, area.Left, area.Right - rect.Width) });
            if (dy != 0 && rect.Height <= area.Height)
                Offer(rect with { Y = Math.Clamp(dy < 0 ? other.Top - gap - rect.Height : other.Bottom + gap, area.Top, area.Bottom - rect.Height) });

            void Offer(RectI target)
            {
                if (target.Intersect(other).Area >= rect.Intersect(other).Area) return;
                var frames = (RectI[])original.Clone();
                frames[moved] = target;
                candidates.Add(new("reference-clearance", frames, order));
            }
        }
    }

    private static void AddAccessRepairs(List<Candidate> candidates, VisibleWindow[] windows, RectI[] original,
        OcclusionMetrics.Exposure[] exposure, WindowSnapshot[] obstacles, RectI area, int gap, int[] order)
    {
        for (var i = 0; i < windows.Length; i++)
        {
            var w = windows[i].Window;
            var rect = original[i];
            var access = Math.Min(rect.Width / 2, (int)Math.Round(140 * w.Dpi / 96.0));
            if (access < 1 || exposure[i].AccessWidth >= access || rect.Width > area.Width || rect.Height > area.Height) continue;
            var title = rect with { Height = Math.Min(rect.Height, (int)Math.Round(32 * w.Dpi / 96.0)) };
            var covers = original.Take(i).Concat(obstacles.Where(o => o.ZOrder < w.ZOrder && !o.IsLocalTo(w)).Select(o => o.VisualRect))
                .Where(r => !r.Intersect(title).IsEmpty).Reverse().Take(3).ToArray();
            if (covers.Length == 0) continue;
            var occupied = original.Where((_, other) => other != i).Concat(obstacles.Where(o => !o.IsLocalTo(w)).Select(o => o.VisualRect));
            foreach (var target in RectRegion.FreeRectangles(area, occupied, rect.Width, rect.Height)
                .Select(region => ClampTo(rect, region)).Where(target => target != rect).Distinct()
                .OrderBy(target => Math.Abs((long)rect.X - target.X) + Math.Abs((long)rect.Y - target.Y)).Take(4))
                AddTarget(target);

            foreach (var cover in covers)
            {
                RectI[] openings = [
                    rect with { X = cover.Left - access - gap },
                    rect with { X = cover.Right - rect.Width + access + gap },
                    rect with { Y = cover.Top - title.Height - gap },
                    rect with { Y = cover.Bottom + gap },
                ];
                foreach (var opening in openings) AddTarget(ClampTo(opening, area));
            }

            void AddTarget(RectI target)
            {
                if (target == rect) return;
                var layout = original.ToArray();
                layout[i] = target;
                candidates.Add(new("window-access", layout, order));
            }
        }

        static RectI ClampTo(RectI rect, RectI free) => rect with
        {
            X = Math.Clamp(rect.X, free.Left, free.Right - rect.Width),
            Y = Math.Clamp(rect.Y, free.Top, free.Bottom - rect.Height),
        };
    }

    private static IEnumerable<int> RowShapes(int count, RectI area)
    {
        if (count <= 8) return Enumerable.Range(1, count);
        var middle = (int)Math.Round(Math.Sqrt(count * (area.Width / (double)area.Height) / 1.5));
        return new[] { 1, count, 2, (count + 1) / 2, middle - 1, middle, middle + 1 }
            .Select(columns => Math.Clamp(columns, 1, count)).Distinct();
    }

    private static void AddCoveredWorkingPairRepair(List<Candidate> candidates, VisibleWindow[] windows, RectI[] original,
        WindowSnapshot[] obstacles, RectI area, int gap, TaskLayoutContext context, int[] order)
    {
        if (context.Focus is not { Main: not 0, Companion: not 0 } focus) return;
        int main = Array.FindIndex(windows, v => v.Window.Handle == focus.Main);
        int companion = Array.FindIndex(windows, v => v.Window.Handle == focus.Companion);
        if (main < 0 || companion < 0 || main == companion) return;

        int front = Math.Min(main, companion), rear = Math.Max(main, companion);
        var covered = original[rear];
        var cover = original[front];
        if (!CoversHalfOfRear(cover, covered)) return;

        // Open a severely covered task window at full size without moving the front window.
        // Surfaces below the target do not take away its available space.
        var paddedCover = RectI.FromEdges(cover.Left - gap, cover.Top - gap, cover.Right + gap, cover.Bottom + gap);
        var occupied = original.Where((_, i) => i < rear && i != front).Append(paddedCover)
            .Concat(obstacles.Where(w => w.ZOrder < windows[rear].Window.ZOrder && !w.IsLocalTo(windows[rear].Window)).Select(w => w.VisualRect));
        foreach (var free in RectRegion.FreeRectangles(area, occupied, covered.Width, covered.Height))
        {
            var target = covered with { X = Math.Clamp(covered.X, free.Left, free.Right - covered.Width),
                Y = Math.Clamp(covered.Y, free.Top, free.Bottom - covered.Height) };
            var layout = original.ToArray();
            layout[rear] = target;
            candidates.Add(new("working-pair-access", layout, order));
        }
    }

    private static void AddDisplayLayouts(List<Candidate> candidates, VisibleWindow[] windows, RectI[] original,
        RectI area, TaskEvidence[] relations, (int Width, int Height)[] sizeFloors, TaskLayoutContext context, int gap, int[] order)
    {
        var indices = order.OrderBy(i => CenterY(original[i])).ThenBy(i => CenterX(original[i])).ToArray();
        var minWidths = new int[windows.Length];
        var minHeights = new int[windows.Length];
        var profile = context.Preferences;
        for (var i = 0; i < windows.Length; i++)
        {
            var w = windows[i].Window;
            var floor = sizeFloors[i];
            var scale = w.Dpi / 96.0;
            var canResize = w.IsResizable && profile.AllowUsefulResize;
            minWidths[i] = canResize ? Minimum(original[i].Width, floor.Width, profile.ComfortableWidthDip * scale) : original[i].Width;
            minHeights[i] = canResize ? Minimum(original[i].Height, floor.Height, profile.ComfortableHeightDip * scale) : original[i].Height;
        }
        foreach (var columns in RowShapes(windows.Length, area))
        {
            var rows = columns == windows.Length
                ? new[] { order.OrderBy(i => CenterX(original[i])).ToArray() }
                : indices.Chunk(columns).Select(row => row.OrderBy(i => CenterX(original[i])).ToArray()).ToArray();
            var heights = FitLengths(rows.Select(row => row.Max(i => original[i].Height)).ToArray(),
                rows.Select(row => row.Max(i => minHeights[i])).ToArray(), area.Height - (rows.Length - 1) * gap);
            if (heights is null) continue;
            var widths = rows.Select(row => FitLengths(row.Select(i => original[i].Width).ToArray(),
                row.Select(i => minWidths[i]).ToArray(), area.Width - (row.Length - 1) * gap)).ToArray();
            if (widths.Any(row => row is null)) continue;
            var spans = widths.Select(row => row!.Sum() + (row!.Length - 1) * gap).ToArray();
            var height = heights.Sum() + (rows.Length - 1) * gap;
            var span = spans.Max();
            var bounds = Bounds(original);
            var screenCenter = context.Focus is { Main: not 0 } focus &&
                relations.Any(r => r.Joint * (1 - r.Uncertainty) > .55)
                ? windows.FirstOrDefault(w => w.Window.Handle == focus.Main)?.Window.VisualRect ?? bounds
                : bounds;
            var left = Math.Clamp((int)Math.Round(CenterX(screenCenter) - span / 2d), area.Left, area.Right - span);
            var y = Math.Clamp((int)Math.Round(CenterY(screenCenter) - height / 2d), area.Top, area.Bottom - height);
            var targets = new RectI[windows.Length];
            for (var row = 0; row < rows.Length; row++)
            {
                var x = left;
                for (var col = 0; col < rows[row].Length; col++)
                {
                    var i = rows[row][col];
                    var width = widths[row]![col];
                    targets[i] = new(x, y, width, Math.Min(original[i].Height, heights[row]));
                    x += width + gap;
                }
                y += heights[row] + gap;
            }
            candidates.Add(new("display-reflow", targets, order));
        }

        static int Minimum(int original, int floor, double comfortable) =>
            Math.Max(floor, (int)Math.Ceiling(.60 * Math.Min(original, comfortable)));
    }

    // Distribute compression across the space each window can actually give up.
    private static int[]? FitLengths(int[] preferred, int[] floors, int available)
    {
        int minimum = floors.Sum();
        if (available < minimum) return null;
        int natural = preferred.Sum();
        if (available >= natural) return preferred;
        var keep = (available - minimum) / (double)(natural - minimum);
        return preferred.Select((size, i) => floors[i] + (int)Math.Floor((size - floors[i]) * keep)).ToArray();
    }

    private static void AddCoveredPairCandidates(List<Candidate> candidates, VisibleWindow[] group,
        RectI[] seed, TaskEvidence[] relations, RectI area, int gap, int[] order)
    {
        // A large window behind a pair can connect it to the rest of the monitor. Try exposing
        // the pair on its own, optionally leaving the underlying title bars accessible.
        foreach (var pair in relations.Where(r => CoversHalfOfRear(group[r.First].Window.VisualRect, group[r.Second].Window.VisualRect)))
        {
            var windows = new[] { group[pair.First], group[pair.Second] };
            var rects = new[] { seed[pair.First], seed[pair.Second] };
            var tops = group.Skip(pair.First + 1).Where(w => w != windows[1])
                .Select(w => w.Window.VisualRect.Top + (int)Math.Ceiling(32 * w.Window.Dpi / 96.0))
                .Where(y => y > area.Top && y < area.Bottom).Prepend(area.Top).Distinct();
            foreach (var top in tops)
            for (var columns = 1; columns <= 2; columns++)
            {
                var space = RectI.FromEdges(area.Left, top, area.Right, area.Bottom);
                var packed = new List<RectI[]>();
                AddPacked(packed, windows, rects, space, gap, columns, false);
                foreach (var layout in packed)
                {
                    var targets = seed.ToArray();
                    targets[pair.First] = layout[0];
                    targets[pair.Second] = layout[1];
                    candidates.Add(new(columns == 2 ? "columns" : "rows", targets, order));
                }
            }
        }
    }

    private static void AddWorkingPair(List<Candidate> candidates, VisibleWindow[] windows, RectI[] seed,
        RectI area, int gap, TaskLayoutContext context, int[] order)
    {
        foreach (var region in context.Placement ?? [])
        {
            if (region.RevealedCell is < 0 or >= 16 || region.RegionConfidence <= .25) continue;
            int cover = Array.FindIndex(windows, w => w.Window.Handle == region.Window);
            int watched = Array.FindIndex(windows, w => w.Window.Handle == region.Partner);
            if (cover < 0 || watched < 0) continue;
            var cell = WindowExposure.Cell(seed[watched], region.RevealedCell);
            var moving = seed[cover];
            foreach (int x in new[] { cell.Right + gap, cell.Left - moving.Width - gap })
            {
                var targets = seed.ToArray();
                targets[cover] = moving with { X = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - moving.Width)) };
                candidates.Add(new("working-region", targets, order));
            }
            foreach (int y in new[] { cell.Bottom + gap, cell.Top - moving.Height - gap })
            {
                var targets = seed.ToArray();
                targets[cover] = moving with { Y = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - moving.Height)) };
                candidates.Add(new("working-region", targets, order));
            }
        }
        var main = Array.FindIndex(windows, w => w.Window.Handle == context.Focus?.Main);
        if (main < 0) main = Array.FindIndex(windows, w => w.Window.IsForeground);
        if (main < 0) main = 0;
        var peer = Array.FindIndex(windows, w => w.Window.Handle == context.Focus?.Companion);
        var pref = context.Placement?.FirstOrDefault(p => p.Window == windows[main].Window.Handle);
        if (peer < 0 && pref is { Partner: not 0 } && (pref.PreferCenter || pref.InnerOverlap.HasValue))
            peer = Array.FindIndex(windows, w => w.Window.Handle == pref.Partner);
        if (peer < 0)
        {
            var mirror = context.Placement?.Where(p => p.Partner == windows[main].Window.Handle && Math.Max(p.PositionConfidence, p.OverlapConfidence) >= .4)
                .OrderByDescending(p => p.Confidence).FirstOrDefault();
            if (mirror != null) peer = Array.FindIndex(windows, w => w.Window.Handle == mirror.Window);
        }
        if (peer < 0 || peer == main) return;
        AddPartialOverlap(candidates, windows, seed, main, peer, area, context, order);
        var a = seed[main]; var b = seed[peer];
        int span = Math.Min(area.Width - gap, a.Width + b.Width);
        if (span <= 1) return;
        var peerPref = context.Placement?.FirstOrDefault(p => p.Window == windows[peer].Window.Handle && p.Partner == windows[main].Window.Handle);
        double preferredFraction = pref is { Confidence: > .35, PreferWidth: true }
            ? Math.Clamp(pref.Width * area.Width / span, .25, .75)
            : peerPref is { Confidence: > .35, PreferWidth: true }
                ? Math.Clamp(1 - peerPref.Width * area.Width / span, .25, .75)
                : a.Width / (double)(a.Width + b.Width);
        int width = (int)Math.Round(span * preferredFraction);
        if (!context.Preferences.AllowUsefulResize)
        {
            if (a.Width + b.Width > span) return;
            width = a.Width;
        }
        var floorMain = context.MinimumSize(windows[main].Window.Handle);
        var floorPeer = context.MinimumSize(windows[peer].Window.Handle);
        if (floorMain.Width > 0) width = Math.Max(width, Math.Min(a.Width, floorMain.Width));
        if (floorPeer.Width > 0) width = Math.Min(width, span - Math.Min(b.Width, floorPeer.Width));
        if (!windows[main].Window.IsResizable) width = a.Width;
        if (!windows[peer].Window.IsResizable) width = span - b.Width;
        if (width <= 0 || span <= width) return;
        foreach (bool mainLeft in new[] { true, false })
        {
            // On an ultrawide keep the pair together, with the primary close to its working position.
            int left = Math.Clamp((int)Math.Round(CenterX(a) - width / 2d) - (mainLeft ? 0 : span - width + gap),
                area.Left, area.Right - span - gap);
            var targets = seed.ToArray();
            targets[main] = a with { X = mainLeft ? left : left + span - width + gap, Width = width };
            targets[peer] = b with { X = mainLeft ? left + width + gap : left, Width = span - width };
            EmitPairAndAuxCandidates("working-pair", candidates, windows, targets, main, peer, area, context, order);
        }

    }

    private static void AddTaskCandidates(List<Candidate> candidates, VisibleWindow[] windows,
        RectI[] original, RectI area, TaskEvidence[] relations, TaskLayoutContext context, int gap)
    {
        if (windows.Length is < 2 or > 8) return;
        var profile = context.Preferences;
        // Pair/block proposals complete a rough relationship; no mandatory template.
        if (windows.Length == 2 && (relations[0].Joint >= .5 ||
            windows.Any(v => context.WindowHints?.Any(h => h.Handle == v.Window.Handle && h.UsefulWidthDip is > 0 and <= 4000) == true)))
        {
            var left = CenterX(original[0]) <= CenterX(original[1]) ? 0 : 1;
            var right = 1 - left;
            var a = original[left]; var b = original[right];
            var crowded = a.Width + b.Width >= area.Width * .78;
            if (crowded)
            {
                AddPair("task-edge", a.Width, a.Height, b.Width, b.Height, false, true);
                AddPair("task-bleed", a.Width, a.Height, b.Width, b.Height, true, true);
            }
            if (profile.AllowUsefulResize)
            {
                var scale = windows[0].Window.Dpi / 96.0;
                // Include smaller readable arrangements and useful enlargement, not fill at any cost.
                var total = Math.Min(area.Width * 1.12, DemandWidth(windows[left].Window, a) + DemandWidth(windows[right].Window, b));
                foreach (var ratio in new[] { a.Width / (double)(a.Width + b.Width), .50, .58, .42 }.Distinct())
                foreach (var occupancy in new[] { .82, .90, 1.0, 1.10, 1.18 })
                {
                    var targetTotal = Math.Min(area.Width * 1.18, total * occupancy);
                    var widthA = (int)Math.Round(targetTotal * ratio);
                    var widthB = (int)Math.Round(targetTotal * (1 - ratio));
                    var heightA = ResizeHeight(a, widthA);
                    var heightB = ResizeHeight(b, widthB);
                    AddPair("task-fit", widthA, a.Height, widthB, b.Height, false, crowded);
                    AddPair("task-fit", widthA, heightA, widthB, heightB, false, crowded);
                    if (crowded) AddPair("task-bleed", widthA, heightA, widthB, heightB, true, true);
                }
                double DemandWidth(WindowSnapshot w, RectI r)
                {
                    var hint = context.WindowHints?.FirstOrDefault(h => h.Handle == w.Handle)?.UsefulWidthDip;
                    return hint is double d && double.IsFinite(d) && d > 0 ? Math.Clamp(d, 160, 4000) * scale :
                        Math.Max(r.Width * .8, Math.Min(profile.ComfortableWidthDip * scale, r.Width * 1.25));
                }
                int ResizeHeight(RectI r, int width) => Math.Min(area.Height,
                    (int)Math.Round(r.Height * Math.Clamp(width / (double)r.Width, .75, 1.25)));
            }

            void AddPair(string kind, int aw, int ah, int bw, int bh, bool bleed, bool edgeAnchor)
            {
                if (!windows[left].Window.IsResizable) { aw = a.Width; ah = a.Height; }
                if (!windows[right].Window.IsResizable) { bw = b.Width; bh = b.Height; }
                if (aw <= 0 || bw <= 0 || ah > area.Height || bh > area.Height) return;
                var ba = bleed ? BleedBudget(windows[left].Window, context).Left : 0;
                var bb = bleed ? BleedBudget(windows[right].Window, context).Right : 0;
                if (bleed && ba == 0 && bb == 0) return;
                var span = edgeAnchor ? area.Width : Math.Min(area.Width, aw + bw + gap);
                var x = edgeAnchor ? area.Left : Math.Clamp((int)Math.Round(CenterX(Bounds(original)) - span / 2.0), area.Left, area.Right - span);
                var top = Math.Clamp((int)Math.Round((a.Top + b.Top) / 2.0), area.Top, area.Bottom - Math.Max(ah, bh));
                var targets = original.ToArray();
                targets[left] = new(x - ba, top, aw, ah);
                targets[right] = new(x + span - bw + bb, top, bw, bh);
                AddOrders(candidates, kind, targets, windows);
            }
        }

        // Preserve a same-column group as a block instead of spraying its members across columns.
        var columns = new List<List<int>>();
        foreach (var index in Enumerable.Range(0, windows.Length).OrderBy(i => CenterX(original[i])))
        {
            var column = columns.FirstOrDefault(c => c.Any(i => relations.Any(r => r.SameColumn &&
                ((r.First == i && r.Second == index) || (r.Second == i && r.First == index)))));
            if (column is null) columns.Add([index]); else column.Add(index);
        }
        if (columns.Count > 1 && columns.Count < windows.Length)
        {
            var widthSum = columns.Sum(c => c.Max(i => original[i].Width));
            var ratio = Math.Min(1, (area.Width - (columns.Count - 1) * gap) / (double)widthSum);
            if (ratio < .60) return;
            var target = original.ToArray();
            var x = area.Left;
            foreach (var column in columns)
            {
                var minTop = column.Min(i => original[i].Top);
                var maxBottom = column.Max(i => original[i].Bottom);
                var top = Math.Clamp(minTop, area.Top, Math.Max(area.Top, area.Bottom - (maxBottom - minTop)));
                foreach (var i in column)
                {
                    var r = original[i];
                    var width = windows[i].Window.IsResizable && profile.AllowUsefulResize ? (int)Math.Floor(r.Width * ratio) : r.Width;
                    target[i] = new(x, top + r.Top - minTop, width, r.Height);
                }
                x += column.Max(i => target[i].Width) + gap;
            }
            AddOrders(candidates, "task-columns", target, windows);
        }
    }
}
