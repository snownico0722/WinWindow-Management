using NeatWin.Core;

namespace NeatWin.Tests;

public sealed class GesturePlacementTests
{
    [Theory]
    [InlineData(13, 600, 150)]
    [InlineData(1300, 600, 760)]
    [InlineData(13, 600, 15)]
    public void EmptyMarginsRemainAtTheReleasePosition(int x, int width, int start)
    {
        var area = new RectI(0, 0, 1920, 1040);
        var frame = new RectI(x, 125, width, 500);
        WindowSnapshot win = new(1, frame, frame, area, 1, default, true, true, true, 0, 96, 1);
        var gesture = new ManualWindowGesture(1, frame with { X = start }, frame, area, ManualGestureKind.Move, [], 400, 50);
        var ctx = new TaskLayoutContext(RecentGesture: gesture, GestureAnchor: 1, Focus: new(1, 0, 0),
            Attention: new Dictionary<nint, LayoutAttention> { [1] = new(1, 1, 1, 0, true) });
        var visible = new VisibilityAnalyzer().SelectVisibleWorkingSet([win]);
        foreach (var route in new[] { LayoutRoute.LightAssist, LayoutRoute.Smart })
            Assert.Empty(LayoutDispatch.Create(route, visible, new(), null, [win], ctx).Moves);
    }
}
