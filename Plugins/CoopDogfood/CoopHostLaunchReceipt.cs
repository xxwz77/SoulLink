using System;

namespace SoulLink.Services;

internal static class CoopHostLaunchReceipt
{
    // The role agent returns its child PID even when new user input stops foreground activation.
    // Only the returned child can establish a dispatch. Group completion is verified separately.
    internal static DateTime? Verify(SystemLauncher.Result launch, int sessionId, string sid, string exe,
        DateTimeOffset requestedAt, Func<bool> owns)
    {
        if (launch.Pid <= 0 || launch.SessionMismatch || launch.BgiAlreadyRunning || !owns()) return null;
        // 7.5.0 leaves the foreground flag unset on negative role-agent replies.
        if (!launch.Ok && launch.BgiForegroundConfirmed != false &&
            !(launch.DispatchRoute == "角色代理" && launch.BgiForegroundConfirmed == null)) return null;
        using var process = BgiProcessProbe.TryOpenLive(launch.Pid);
        if (process == null) return null;
        long started = BgiProcessProbe.ReadStartedTicks(process);
        var identity = BrokerSecurity.InspectProcess(launch.Pid);
        if (started < requestedAt.UtcTicks || started > DateTime.UtcNow.Ticks ||
            identity.SessionId != sessionId || identity.Sid != sid ||
            !string.Equals(BgiProcessProbe.ReadImage(process), exe, StringComparison.OrdinalIgnoreCase) ||
            !owns() || !BgiProcessProbe.MatchesLiveSession(process, launch.Pid, sessionId, started)) return null;
        return new DateTime(started, DateTimeKind.Utc);
    }
}
