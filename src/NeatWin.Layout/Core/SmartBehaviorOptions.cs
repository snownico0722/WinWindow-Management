namespace NeatWin.Core;

public enum VideoBlackBarTendency
{
    Shrink,
    Expand,
}

public sealed record SmartBehaviorOptions(
    bool PreferReversibleVerticalFill = true,
    bool RemoveVideoBlackBars = false,
    VideoBlackBarTendency VideoBlackBarTendency = VideoBlackBarTendency.Shrink);
