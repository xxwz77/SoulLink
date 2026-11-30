using System;
using System.Diagnostics;

namespace SoulLink.TaskEdit;

internal sealed class H264ArrivalClock(int initialPts)
{
    internal const int Timescale = 90_000;
    private long _origin, _lastArrival;
    private long _lastPts = initialPts;
    internal long FrameStep { get; private set; } = Timescale / 30;

    internal long GetPts(long now)
    {
        if (_origin == 0)
        {
            _origin = now;
            _lastArrival = initialPts;
            return _lastPts;
        }

        long arrival = initialPts + (long)(Stopwatch.GetElapsedTime(_origin, now).TotalSeconds * Timescale);
        long delta = arrival - _lastArrival;
        _lastArrival = arrival;
        if (delta >= Timescale / 120 && delta <= Timescale / 5)
            FrameStep += (delta - FrameStep) / 8;

        // Agent v2 supplies no timestamps. Smooth queued frames while bounding lead over the monotonic clock.
        long spaced = delta < FrameStep / 2 ? _lastPts + FrameStep : arrival;
        _lastPts = Math.Max(_lastPts + 1, Math.Min(spaced, arrival + Timescale / 15));
        return _lastPts;
    }
}
