using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Each executor measures its own wheel and slider. Input delivery and scaling
// can differ between game windows, even on the same machine.
internal sealed partial class MapZoom
{
    internal const double InitialStep = .085;
    internal const double Precision = .05;
    internal const double WheelTolerance = .12;
    internal const double SliderTolerance = .15;
    private const int BurstLimit = 10;
    private const int Top = 468, Bottom = 612;

    internal double Step { get; private set; } = InitialStep;
    private double _bias;

    // The game reports *larger* levels as the map zooms out.
    internal static double Level(int y) => 1 + 5.0 * (Math.Clamp(y, Top, Bottom) - Top) / (Bottom - Top);
    internal static int SliderY(double level) =>
        Top + (int)Math.Round((Math.Clamp(level, 1, 6) - 1) * (Bottom - Top) / 5);

    internal static bool Reached(int actual, int target, double tolerance = Precision, double? maxAllowedZoom = null)
    {
        if (actual is < 464 or > 616) return false;
        double level = Level(actual);
        return Math.Abs(level - Level(target)) <= tolerance &&
            (!maxAllowedZoom.HasValue || level <= maxAllowedZoom.Value);
    }

    // Also used by the route planner. A correction burst may be capped at
    // ten notches, but an initial estimate over that limit means use the slider.
    internal static int WheelCount(double delta, double step = InitialStep)
    {
        double distance = Math.Abs(delta);
        if (!TeleportTiming.EnableWheelZoom || !(distance > 0 && distance <= TeleportTiming.WheelZoomMaxDelta)) return 0;
        int count = Estimate(distance, step);
        return count <= BurstLimit ? count : 0;
    }

    private static int Estimate(double distance, double step) =>
        Math.Max(1, (int)Math.Round(distance / Math.Max(.02, step)));

    internal int WheelNotches(int from, int target)
    {
        double delta = Level(from) - Level(target);
        return Math.Sign(delta) * WheelCount(delta, Step);
    }

    internal int TrimNotches(int start, int current, int target)
    {
        double delta = Level(current) - Level(target);
        if (!TeleportTiming.EnableWheelZoom || Math.Abs(Level(current) - Level(start)) < .03 ||
            Math.Abs(delta) > TeleportTiming.WheelZoomMaxDelta) return 0;
        return Math.Sign(delta) * Math.Min(BurstLimit, Estimate(Math.Abs(delta), Step));
    }

    internal void Observe(int before, int after, int notches)
    {
        double change = Level(before) - Level(after);
        if (change * notches <= 0 || Math.Abs(change) < .03) return;
        double measured = Math.Clamp(change / notches, .02, .25);
        double gain = Math.Abs(measured - Step) > Step * .25 ? .7 : .3;
        Step += gain * (measured - Step);
    }

    internal int DragTarget(int target)
    {
        double level = Level(target);
        return SliderY(level is > 1.05 and < 5.95 ? level - _bias : level);
    }

    internal void ObserveDrag(int target, int aim, int actual)
    {
        if (Level(target) is <= 1.15 or >= 5.85 || Math.Abs(Level(actual) - Level(target)) > .35) return;
        double error = Math.Clamp(Level(actual) - Level(aim), -.18, .18);
        _bias += .6 * (error - _bias);
    }

    // The thumb can reach its destination before the map starts animating.
    // The motion deadline and the settle deadline therefore run in sequence.
    internal sealed class SliderSettle
    {
        private readonly Vec3b[]? _before;
        private readonly int _threshold, _quietMs, _timeoutMs;
        private Vec3b[]? _previous;
        private long _motionAt, _lastChange;
        private int _matches;

        internal SliderSettle(Vec3b[]? before, double distance, bool underground)
        {
            _before = before;
            _threshold = TeleportMotion.Threshold(3, underground);
            _quietMs = distance >= 1.2 ? TeleportTiming.SliderZoomMinSettleLongMs : TeleportTiming.SliderZoomMinSettleShortMs;
            _timeoutMs = distance >= 1.2 ? TeleportTiming.SliderZoomStableTimeoutLongMs : TeleportTiming.SliderZoomStableTimeoutShortMs;
            if (distance >= .25 && before != null && !TeleportMotion.Flat(before, TeleportMotion.Threshold(10, underground)))
                _motionAt = -1;
        }

        internal bool Expired(long ms) => _motionAt < 0
            ? ms >= TeleportTiming.SliderZoomMotionWaitMs : ms - _motionAt >= _timeoutMs;

        internal bool CheckHandle(long ms) => _motionAt < 0 && ms >= 60;

        internal bool Ready(Vec3b[]? samples, long ms, bool handleAtTarget)
        {
            if (samples == null)
            {
                _previous = null;
                _matches = 0;
                return false;
            }
            if (_motionAt < 0)
            {
                if (TeleportMotion.CloseCount(_before!, samples, _threshold) >= 10 &&
                    !(CheckHandle(ms) && handleAtTarget)) return false;
                _motionAt = ms;
            }

            if (_previous != null && TeleportMotion.CloseCount(_previous, samples, _threshold) >= 10)
                _matches++;
            else
            {
                _lastChange = ms;
                _matches = 0;
            }
            _previous = samples;
            return _matches >= 2 && ms - _lastChange >= _quietMs;
        }
    }
}
