using System;

namespace SoulLink.Services;

internal readonly record struct RdpAutoBgiStatus(BgiRuntimeStatus.Activity Activity, bool IdleElapsed)
{
    internal bool WorkerActive { get; init; }
}

// Used by both RDP clients. Unknown and startup reset the continuous idle interval.
internal sealed class RdpAutoBgiIdle
{
    private long? _idleSince;

    internal void Reset() => _idleSince = null;

    internal RdpAutoBgiStatus Observe(BgiRuntimeStatus.Activity activity, long now, int idleSeconds) =>
        Observe(activity, now, idleSeconds, false);

    internal RdpAutoBgiStatus Observe(BgiRuntimeStatus.Activity activity, long now, int idleSeconds, bool workerActive)
    {
        if (workerActive || activity != BgiRuntimeStatus.Activity.Idle)
        {
            Reset();
            return new(activity, false) { WorkerActive = workerActive };
        }
        _idleSince ??= now;
        return new(activity, now - _idleSince.Value >= idleSeconds * 1000L);
    }

    internal static bool KeepPicture(bool keepFullScreen, long now,
        long lastInput, int inputIdleSeconds) =>
        keepFullScreen || now - lastInput < inputIdleSeconds * 1000L;

    internal static bool MayRequestRemotePause(bool keepPicture, RdpAutoBgiStatus bgi, bool maskSettled) =>
        !keepPicture && !bgi.WorkerActive && bgi.IdleElapsed && maskSettled;
}
