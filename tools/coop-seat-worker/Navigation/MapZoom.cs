namespace SoulLink.CoopSeat;

// Local to one route executor. Do not carry calibration across windows or accounts.
internal sealed class MapZoom
{
    internal const double InitialStep = 4.8;
    private double _step = InitialStep;
    internal int Interval { get; private set; }
    private int _goodBursts;

    internal int WheelNotches(int from, int target)
    {
        int steps = (int)Math.Round((from - target) / _step);
        // Short wheel bursts finish faster. Long bursts take as long as a slider
        // gesture and accumulate more uncertainty when a session drops input.
        if (Math.Abs(steps) > (Interval == 0 ? 14 : Interval > 12 ? 4 : 6)) return 0;
        return steps;
    }

    internal void Observe(int before, int after, int notches)
    {
        double actual = (before - after) / (double)notches;
        if (actual <= 0 || actual < _step * 0.70 || actual > _step * 1.35)
        {
            Interval = Math.Min(24, Interval + 8);
            _goodBursts = 0;
        }
        else if (++_goodBursts >= 3)
        {
            Interval = Math.Max(0, Interval - 8);
            _goodBursts = 0;
        }
        if (after is <= 469 or >= 611 || actual is < 1 or > 9) return;
        _step += (actual - _step) * (Math.Abs(actual - _step) > 1 ? 0.5 : 0.25);
    }
}
