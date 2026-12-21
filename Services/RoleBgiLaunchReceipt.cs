using System;

namespace SoulLink.Services;

internal static class RoleBgiLaunchReceipt
{
    internal static SystemLauncher.Result Read(RelayClient.RelayResponse? reply, int existingPid, int sessionId,
        string ownerSid, string exe, long requestedUtcTicks, Func<bool> current, string guardMessage)
    {
        SystemLauncher.Result Reject(string reason) => new() { DispatchRoute = "角色代理", Message = reason };
        if (reply is not { Info: Relay.SessionExplorer.BgiCommand, BgiChildPid: > 0 and <= int.MaxValue,
                BgiForegroundConfirmed: bool focused } || reply.Ok != focused)
            return Reject(string.IsNullOrWhiteSpace(reply?.Message)
                ? "未收到角色代理的 BetterGI 启动回执，请查看目标会话。" : reply.Message);
        int pid = (int)reply.BgiChildPid;
        if (!current()) return Reject("角色账号或登录会话已变化。");

        // Activating an existing window has no independent launch to acknowledge.
        if (existingPid != 0)
        {
            if (pid != existingPid || reply.BgiReadyStartUtcTicks is > 0)
                return Reject("已有 BetterGI 进程身份已变化。");
            return new()
            {
                Ok = focused, Pid = pid, DispatchRoute = "角色代理", BgiAlreadyRunning = true,
                BgiForegroundConfirmed = focused,
                Message = focused ? $"已有 BetterGI 窗口已取得前台（PID {pid}），已保留当前任务。"
                    : "未确认已有 BetterGI 窗口取得前台。"
            };
        }

        // A V4 agent only reports a non-null foreground outcome for a new child
        // after verifying its token and a responsive window for at least 800 ms.
        // Older V4 builds lack the timestamp, so also require a fresh live process
        // of this user, session and image. Never accept a PID-only acknowledgement.
        try
        {
            using var child = BgiProcessProbe.TryOpenLive(pid);
            if (child == null) return Reject("BetterGI 已在启动确认前退出。");
            long started = BgiProcessProbe.ReadStartedTicks(child);
            var owner = BrokerSecurity.InspectProcess(pid);
            if (started < requestedUtcTicks || started > DateTime.UtcNow.Ticks ||
                reply.BgiReadyStartUtcTicks is long stamp && stamp != started ||
                owner.SessionId != sessionId || owner.Sid != ownerSid ||
                !string.Equals(BgiProcessProbe.ReadImage(child), exe, StringComparison.OrdinalIgnoreCase) ||
                !current() || !BgiProcessProbe.MatchesLiveSession(child, pid, sessionId, started))
                return Reject("无法核实本次启动的 BetterGI 进程或所属会话。");
        }
        catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex) || ex is UnauthorizedAccessException)
        {
            return Reject("无法核实本次启动的 BetterGI 进程身份。");
        }

        return new()
        {
            Ok = true, Pid = pid, DispatchRoute = "角色代理", BgiWindowReady = true,
            BgiForegroundConfirmed = focused,
            Message = focused ? $"角色代理已确认 BetterGI 窗口在前台（PID {pid}）。{guardMessage}"
                : $"BetterGI 已启动（PID {pid}），窗口已就绪，未确认切到前台。"
        };
    }
}
