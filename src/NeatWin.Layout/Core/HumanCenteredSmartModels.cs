namespace NeatWin.Core;

public readonly record struct PointI(int X, int Y);

public enum ManualGestureKind
{
    Move,
    Resize,
    MoveAndResize,
}

public sealed record PointerMotionSample(
    PointI Point,
    long ElapsedMilliseconds);

public sealed record ManualWindowGesture(
    nint WindowHandle,
    RectI StartRect,
    RectI EndRect,
    RectI WorkArea,
    ManualGestureKind Kind,
    IReadOnlyList<PointerMotionSample> PointerSamples,
    long DurationMilliseconds,
    double EndSpeedPixelsPerSecond, long? ReleasedTick = null)
{
    public uint ProcessId { get; init; }
}
