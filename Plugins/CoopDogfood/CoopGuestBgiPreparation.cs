using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Relay;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal static class CoopGuestBgiPreparation
{
    // Only called after validating the formal guest roster and the v2 executor.
    internal static async Task<bool> PrepareAsync(string accountId, Guid seat, Func<bool> current, CancellationToken ct)
    {
        int? sessionId = null;
        void Log(string result, string? reason = null) =>
            CoopModuleActivity.Write(accountId, seat, CoopExecutorActivity.GuestAction, result, reason, sessionId);
        bool Block(string reason)
        {
            Log("取消占位", reason);
            return false;
        }

        var cfg = App.Config;
        var account = CoopRideLaunch.LocalAccounts().SingleOrDefault(a => a.Id == accountId);
        if (account == null || !current() || ct.IsCancellationRequested) return false;
        var session = SessionService.Find(await SessionService.QueryAsync().ConfigureAwait(false), account.UserName);
        if (session == null) return Block("未找到小号登录会话");
        int id = session.Id;
        sessionId = id;
        bool Allowed() => !ct.IsCancellationRequested && current() && ReferenceEquals(cfg, App.Config) &&
            AccountScope.UsesLocalDelivery(account) && AccountScope.IsAllowed(account, cfg) &&
            (account.SessionId <= 0 || account.SessionId == id);
        if (FlowRunner.BindLocalSession(accountId, id, cfg, Allowed, out var owner) is not { } owns || !owns())
            return Block("无法核实小号会话归属或发车授权");
        async Task<bool> ReadyAsync()
        {
            if (!await CoopAgentPreflight.ReadyAsync(accountId, id, owns, ct).ConfigureAwait(false) || !owns())
                return Block("本地会话代理或发车授权未就绪，未执行占位");
            return true;
        }
        if (!await ReadyAsync().ConfigureAwait(false)) return false;
        // The lightweight executor also works on machines without a BetterGI installation.
        if (!BgiTaskPreparer.HasRunningProcess(id)) return owns();

        string PathForAccount() => !App.IsCoopClient && AccountScope.IsPrimaryUser(account, cfg)
            ? BgiPathResolver.GetBoundPath(account.UserName) : BgiPathResolver.GetPath(account.UserName);
        string path = PathForAccount();
        if (!BgiSessionLaunch.TryExecutable(path, out var exe) || !File.Exists(exe))
            return Block("本会话仍在运行 BetterGI，无法核实安装路径");
        // The game launch queue is already held. Group launches acquire these locks in reverse order.
        var gate = CoopRideLaunch.InstallationGate(exe);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return Block("该 BetterGI 正在准备其他任务");
        try
        {
            bool Bound() => owns() && string.Equals(path, PathForAccount(), StringComparison.OrdinalIgnoreCase) &&
                !BgiPathResolver.HasSharedBoundDirectory(account.UserName, exe);
            if (!Bound()) return Block("BetterGI 绑定已变化或多个账号共用安装目录");
            int pid = BgiTaskPreparer.FindBgiPid(id, exe);
            if (pid <= 0)
            {
                if (!BgiTaskPreparer.HasRunningProcess(id)) return Bound();
                return Block("运行中的 BetterGI 与小号安装路径不匹配");
            }
            using var process = BgiProcessProbe.TryOpenLive(pid);
            if (process == null || BrokerSecurity.InspectProcess(pid) is not { Sid: var sid, SessionId: var actual } ||
                sid != owner || actual != id || !string.Equals(BgiProcessProbe.ReadImage(process), exe, StringComparison.OrdinalIgnoreCase))
                return Block("无法核实 BetterGI 进程归属");
            long started = BgiProcessProbe.ReadStartedTicks(process);
            bool SameInstance() => Bound() && BgiProcessProbe.MatchesLiveSession(process, pid, id, started) &&
                IsOnlyInstance(id, pid);
            if (!SameInstance()) return Block("本会话存在多个 BetterGI 或进程已变化");
            Log("正在停止本会话的 BetterGI");
            // Pin both the hotkey (including delayed relay delivery) and close to the verified instance.
            var ports = new BgiStartGuard.Ports
            {
                FindPid = (_, _) => pid,
                StopScript = (session, target, key, token) =>
                    BgiTaskPreparer.SendStopHotkeyAsync(session, target, key, token, SameInstance),
                CloseProcesses = (session, file, token) => BgiTaskPreparer.CloseProcessesAsync(session, file, token,
                    new DateTime(started, DateTimeKind.Utc), SameInstance, pid)
            };
            var stopped = await BgiStartGuard.BeforeStartAsync(id, exe, ct, ports, SameInstance).ConfigureAwait(false);
            // An automatically detected path can disappear when its process exits.
            if (!owns()) return Block("停止期间会话或发车授权已变化");
            if (BgiTaskPreparer.HasRunningProcess(id) || !BgiProcessProbe.Exited(process))
                return Block("未确认本会话的 BetterGI 已退出，未接管游戏");
            Log("已确认本会话的 BetterGI 退出", stopped.Ok && stopped.StopMethod == "kill" ? "直接结束进程" : null);
            return await ReadyAsync().ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal static bool IsOnlyInstance(int session, int pid)
    {
        var processes = Process.GetProcessesByName("BetterGI");
        try { return processes.Any(p => p.Id == pid) && processes.All(p => p.Id == pid || p.SessionId != session); }
        finally { foreach (var p in processes) p.Dispose(); }
    }
}
