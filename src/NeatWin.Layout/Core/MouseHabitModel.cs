namespace NeatWin.Core;

public sealed record MouseHabitProfile(double? ComfortSwitchRadiusDip = null, double? MaxSwitchRadiusDip = null,
    double? MicroStepDip = null, double? BrakeRatio = null, double[]? LandingWeights = null,
    double[][]? PhaseWeights = null)
{
    internal bool IsValid() =>
        (ComfortSwitchRadiusDip, MaxSwitchRadiusDip) is (null, null) or (>= 1 and <= 10000, >= 1 and <= 10000) &&
        !(ComfortSwitchRadiusDip > MaxSwitchRadiusDip) && MicroStepDip is null or >= 1 and <= 100 &&
        BrakeRatio is null or >= .35 and <= .98 &&
        (LandingWeights == null || LandingWeights.Length == 4 && LandingWeights.All(w => w is >= 0 and <= 1) &&
            Math.Abs(LandingWeights.Sum() - 1) <= .001) &&
        (PhaseWeights == null || PhaseWeights.Length == 3 &&
            PhaseWeights.All(row => row is { Length: 9 } && row.All(w => w is >= -20 and <= 20)));
}

public readonly record struct MouseMotionFeatures(double SpeedDipPerMs, double SpeedRatio, double TravelDip,
    double Straightness, double MicroDensity, double NearTarget, double IdleFraction, double MovingFraction)
{
    internal MousePhase Evaluate(MouseHabitProfile? profile)
    {
        var weights = profile?.PhaseWeights;
        // The shared phase model keeps its own normalization. A profile may contain a
        // braking threshold that was validated for the landing forecast alone.
        double micro = weights == null ? 12 : profile?.MicroStepDip ?? 12;
        double brake = weights == null ? .8 : profile?.BrakeRatio ?? .8;
        // Feature order is also the Version 8 fitting contract. Measurements use the same prefix in live and replay.
        Span<double> x = stackalloc double[] { 1, Math.Clamp(SpeedDipPerMs / 3, 0, 1), Math.Clamp((1 - SpeedRatio) / brake, -1, 1),
            Math.Clamp(TravelDip / (micro * 4), 0, 1), Straightness, MicroDensity, NearTarget, IdleFraction, MovingFraction };
        double hold = -.55 + 2.1 * x[6] + 1.4 * x[2] + 1.5 * x[5] * x[8] - 1.4 * x[7];
        double flight = -.65 + 2.1 * x[1] + 1.3 * x[3] + x[8] - 2.9 * x[7] - .9 * x[2];
        double ready = -.5 + 4.7 * x[7] - 1.8 * x[8] - .7 * x[6];
        if (weights != null)
        {
            double Score(double[] row, ReadOnlySpan<double> input)
            {
                double sum = 0;
                for (int i = 0; i < row.Length; i++) sum += row[i] * input[i];
                return sum;
            }
            (hold, flight, ready) = (Score(weights[0], x), Score(weights[1], x), Score(weights[2], x));
        }
        double max = Math.Max(hold, Math.Max(flight, ready));
        (hold, flight, ready) = (Math.Exp(hold - max), Math.Exp(flight - max), Math.Exp(ready - max));
        double total = hold + flight + ready;
        return new(hold / total, flight / total, ready / total);
    }
}

public readonly record struct MousePhase(double Hold, double InFlight, double Intervene)
{
    // 时间以原事件为锚。持续鼠标移动不能为同一请求不断延长截止时间。
    internal int Wait(int baseline) => Math.Clamp(baseline + (int)Math.Round(56 * Hold + 72 * InFlight - 32 * Intervene),
        0, baseline + 72);
    internal double Intervention => 1 - .19 * Hold - .12 * InFlight + .06 * Intervene;
    internal double Damping => 1 + .24 * Hold + .15 * InFlight;
}

internal sealed class MouseStroke
{
    // 近时窗口用于推断。完整记录另留真正的起点和累计路程，长段抽稀保留两端。
    internal const int QuietMs = 150;
    internal const int FeatureWindowMs = 160;
    private const int Capacity = 384;
    private readonly List<PointerPathSample> _samples = new(Capacity);
    private PointerPathSample? _previous;
    private double _length;
    private int _compactions;
    private long _polled;
    internal bool Started => _samples.Count >= 2;
    internal PointerPathSample? First => Started ? _samples[0] : null;
    internal PointI? CursorAt(long tick) => _previous is { } last && tick - last.Tick is >= 0 and <= 65 ? last.Point : null;
    internal void Clear()
    {
        _samples.Clear();
        _previous = null;
        _length = 0;
        _compactions = 0;
        _polled = 0;
    }

    internal void Complete()
    {
        _samples.Clear();
        _length = 0;
        _compactions = 0;
    }

    internal void Observe(PointI point, long tick)
    {
        if (tick < _polled) Clear();
        _polled = tick;
        var sample = new PointerPathSample(point, tick);
        if (_previous is { } previous && previous.Point != point && tick > previous.Tick)
        {
            if (_samples.Count == 0) _samples.Add(previous);
            _length += Distance(previous.Point, point);
            if (_samples.Count == Capacity)
            {
                int target = 1;
                for (int source = 2; source < Capacity / 2; source += 2) _samples[target++] = _samples[source];
                _samples.RemoveRange(target, Capacity / 2 - target);
                _compactions++;
            }
            _samples.Add(sample);
        }
        _previous = sample;
    }

    internal (PointerPathSample[] Samples, double Travel, bool Compacted)? Before(long tick)
    {
        int count = SampleCountAt(tick, beforePress: true);
        if (count < 2) return null;
        double length = _length;
        for (int i = _samples.Count - 1; i >= count; i--) length -= Distance(_samples[i - 1].Point, _samples[i].Point);
        return (_samples.GetRange(0, count).ToArray(), length, _compactions != 0);
    }

    private int SampleCountAt(long tick, bool beforePress)
    {
        int count = _samples.Count;
        while (count > 0)
        {
            long sampled = _samples[count - 1].Tick;
            if (sampled < tick || !beforePress && sampled == tick) break;
            count--;
        }
        return count;
    }

    internal MouseMotionFeatures? Features(long now, uint dpi, double nearTarget, bool beforePress = false)
    {
        // 点击回调可能晚于定时采样。特征和录制轨迹使用同一个按下前缀。
        int lastIndex = SampleCountAt(now, beforePress) - 1;
        if (lastIndex < 2 || now - _polled > 65) return null;
        var last = _samples[lastIndex];
        if (now - last.Tick > QuietMs * 2) return null;
        int start = lastIndex;
        // On settling, retain the last measured approach so the idle signal can decay it.
        while (start > 0 && last.Tick - _samples[start - 1].Tick <= FeatureWindowMs &&
            _samples[start].Tick - _samples[start - 1].Tick <= 65) start--;
        if (lastIndex - start < 2) return null;
        double scale = Math.Max(96u, dpi) / 96d;
        double travel = 0, previousSpeed = 0, terminalSpeed = 0;
        int micro = 0;
        for (int i = start + 1; i <= lastIndex; i++)
        {
            double step = Distance(_samples[i - 1].Point, _samples[i].Point) / scale;
            travel += step;
            long stepMs = _samples[i].Tick - _samples[i - 1].Tick;
            if (step >= 2 && stepMs > 0)
                (previousSpeed, terminalSpeed) = (terminalSpeed, step / stepMs);
            if (step <= 12) micro++;
        }
        long elapsed = last.Tick - _samples[start].Tick;
        long latestMs = last.Tick - _samples[lastIndex - 1].Tick;
        if (elapsed <= latestMs || latestMs <= 0) return null;
        double speed = Distance(_samples[lastIndex - 1].Point, last.Point) / (scale * latestMs);
        double idle = Math.Clamp((now - last.Tick) / (double)QuietMs, 0, 1);
        return new(speed, previousSpeed > 0 ? terminalSpeed / previousSpeed : 1, travel,
            travel <= 0 ? 0 : Math.Min(1, Distance(_samples[start].Point, last.Point) / (scale * travel)),
            micro / (double)(lastIndex - start), nearTarget, idle, 1 - idle);
    }

    internal static double Distance(PointI a, PointI b)
    {
        double x = (double)a.X - b.X, y = (double)a.Y - b.Y;
        return Math.Sqrt(x * x + y * y);
    }
}

internal static class MouseLandingAccess
{
    // Disjoint regions. The geometry contract is shared with fit-mouse.
    internal static RectI[] Regions(RectI frame, uint dpi)
    {
        double scale = Math.Max(96u, dpi) / 96d;
        int top = Math.Min(frame.Height, (int)Math.Round(28 * scale));
        int edge = Math.Min(frame.Width / 2, Math.Min((int)Math.Round(64 * scale), frame.Width / 8));
        return [
            new(frame.X, frame.Y, frame.Width, top),
            new(frame.X, frame.Y + top, edge, frame.Height - top),
            new(frame.Right - edge, frame.Y + top, edge, frame.Height - top),
            new(frame.X + edge, frame.Y + top, frame.Width - 2 * edge, frame.Height - top),
        ];
    }

    private static readonly double[] UniformWeights = [.25, .25, .25, .25];

    internal static (double Exposure, double? Reach) Measure(RectI frame, RectI area, uint dpi,
        IEnumerable<RectI> occluders, MouseHabitProfile profile, PointI? origin)
    {
        double[] weights = profile.LandingWeights ?? UniformWeights;
        var visible = new List<RectI> { frame.Intersect(area) };
        foreach (var blocker in occluders)
            visible = RectRegion.Subtract(visible, blocker, maxFragments: 512);
        double weightedExposure = 0, weightedReach = 0, visibleWeight = 0;
        var regions = Regions(frame, dpi);
        for (int i = 0; i < regions.Length; i++)
        {
            var region = regions[i];
            if (region.IsEmpty || weights[i] <= 0) continue;
            long areaVisible = 0;
            double distance = double.PositiveInfinity;
            foreach (var piece in visible)
            {
                var part = region.Intersect(piece);
                if (part.IsEmpty) continue;
                areaVisible += part.Area;
                if (origin is { } point)
                {
                    var closest = new PointI(Math.Clamp(point.X, part.Left, part.Right - 1),
                        Math.Clamp(point.Y, part.Top, part.Bottom - 1));
                    distance = Math.Min(distance, MouseStroke.Distance(point, closest));
                }
            }
            double exposure = weights[i] * areaVisible / region.Area;
            weightedExposure += exposure;
            if (!double.IsFinite(distance) || exposure == 0 || profile.ComfortSwitchRadiusDip is not double comfort ||
                profile.MaxSwitchRadiusDip is not double maximum) continue;
            double dip = distance / (Math.Max(96u, dpi) / 96d);
            // Beyond the observed upper quantile the cost keeps rising softly. A long route is still feasible.
            double miss = Math.Max(0, dip - comfort) / Math.Max(1, Math.Max(.06 * comfort, maximum - comfort));
            weightedReach += exposure * miss / (1 + miss);
            visibleWeight += exposure;
        }
        return (weightedExposure, visibleWeight > 0 ? weightedReach / visibleWeight : null);
    }

    internal static PointI? ProjectOrigin(PointI? point, RectI before, RectI after)
    {
        if (point is not { } actual || !PointerAim.Contains(before, actual)) return null;
        return new(after.Left + (int)((actual.X - before.Left) / (double)before.Width * after.Width),
            after.Top + (int)((actual.Y - before.Top) / (double)before.Height * after.Height));
    }
}
