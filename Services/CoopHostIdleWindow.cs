using System;

namespace SoulLink.Services;

internal sealed class CoopHostIdleWindow
{
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumSampleGap = TimeSpan.FromSeconds(40);
    private long? _firstIdle;
    private long _latestIdle;

    internal bool Observe(TimeProvider clock, bool confirmedIdle)
    {
        if (!confirmedIdle)
        {
            _firstIdle = null;
            return false;
        }

        long now = clock.GetTimestamp();
        if (_firstIdle is not { } first || clock.GetElapsedTime(_latestIdle, now) > MaximumSampleGap)
            _firstIdle = first = now;
        _latestIdle = now;
        return clock.GetElapsedTime(first, now) >= IdleLimit;
    }
}
