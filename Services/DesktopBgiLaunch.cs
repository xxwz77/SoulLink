using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Relay;

namespace SoulLink.Services;

internal static class DesktopBgiLaunch
{
    private static readonly Version MinimumHelper = new(1, 0, 23);
    private static readonly object ReceiptGate = new();
    private const int ReceiptLimit = 32 * 1024;

    private sealed record Receipt(DateTimeOffset Time, string Id, string Phase, int Session, int? Pid,
        string Route, bool? ForegroundConfirmed, string? ForegroundDiagnostic, string? ErrorType);

    internal sealed record Route(ActionService.Target Target, BgiSessionLaunch.Request Request, string Helper,
        Func<bool> Authorized)
    {
        internal async Task<ExecResult> StartAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var elapsed = Stopwatch.StartNew();
            string id = Guid.NewGuid().ToString("N")[..12];
            int session = Request.Session.SessionId;
            WriteReceipt(id, "request", session);
            BgiSessionLaunch.Reply reply;
            try
            {
                reply = await BgiSessionLaunch.RequestAsync(Request, "", (bootstrap, cancellation) =>
                    BgiSessionHelperBootstrap.StartAsync(Helper, bootstrap, true, Authorized, cancellation), Authorized, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                WriteReceipt(id, "reply", session, errorType: ex.GetType().Name);
                throw;
            }
            WriteReceipt(id, "reply", session, reply.Pid > 0 ? reply.Pid : null, reply.ForegroundConfirmed,
                reply.ForegroundDiagnostic, reply.Ok ? null : reply.Message switch
                {
                    BgiSessionLaunch.Unknown => "dispatch-unconfirmed",
                    BgiSessionLaunch.Unavailable => "helper-unavailable",
                    _ => "launch-rejected"
                });
            string outcome = reply.ExplorerSubmitted ? "资源管理器已接收请求，窗口状态待确认" : reply.Ok
                ? $"PID {reply.Pid} · " + (reply.ForegroundConfirmed switch
                {
                    true => "已成为前台窗口",
                    false => "未验证到前台窗口",
                    _ => "没有前台验证结果"
                }) : reply.Message;
            string command = $"目标会话资源管理器 → 会话 {Request.Session.SessionId} · BetterGI.exe · {outcome}";
            LogBus.Write(reply.Ok ? LogLevel.Ok : LogLevel.Error, "BetterGI 目标会话启动", command);
            return new ExecResult
            {
                Ok = reply.Ok, ExitCode = reply.Ok ? 0 : 1, AffectedCount = reply.Ok && reply.Pid > 0 ? 1 : 0,
                Message = reply.Ok && !reply.ExplorerSubmitted ? $"{reply.Message} {outcome}。" : reply.Message,
                Command = command, ElapsedMs = elapsed.ElapsedMilliseconds
            };
        }
    }

    private static void WriteReceipt(string id, string phase, int session, int? pid = null,
        bool? foreground = null, string? diagnostic = null, string? errorType = null)
    {
        try
        {
            if (!CloudUpdater.IsDevelopmentBuild) return;
            byte[] record = JsonSerializer.SerializeToUtf8Bytes(new Receipt(DateTimeOffset.UtcNow, id, phase, session, pid,
                "target-session-explorer", foreground, SafeForegroundDiagnostic(diagnostic), errorType));
            string directory = Path.Combine(AppIdentity.DataDir, "diagnostics");
            string file = Path.Combine(directory, "bgi-desktop-launch.jsonl");
            lock (ReceiptGate)
            {
                Directory.CreateDirectory(directory);
                var info = new FileInfo(file);
                if (info.Exists && info.Length + record.Length + 1 > ReceiptLimit)
                    File.Move(file, file + ".1", overwrite: true);
                using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(record);
                stream.WriteByte((byte)'\n');
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or
            ArgumentException or NotSupportedException)
        {
            // Local diagnostics must not change the launch result or cause a retry.
        }
    }

    private static string? SafeForegroundDiagnostic(string? diagnostic)
    {
        // Persist only known fixed messages. A later or malformed helper reply may contain arbitrary text.
        if (string.IsNullOrEmpty(diagnostic)) return null;
        const string attempted = "SetForegroundWindow 返回 ";
        string detail = diagnostic;
        if (diagnostic.StartsWith(attempted + "0", StringComparison.Ordinal) ||
            diagnostic.StartsWith(attempted + "1", StringComparison.Ordinal))
        {
            detail = diagnostic[(attempted.Length + 1)..];
            if (detail.Length > 1 && detail[0] is '。' or '，') detail = detail[1..];
        }
        return detail switch
        {
            "捕获桌面失败：助手不在目标 Windows 会话。" or "捕获桌面失败：目标会话的活动输入桌面不可用。" or
            "捕获桌面失败：会话所有者验证未通过。" or "捕获桌面失败：无法读取目标会话的输入状态。" or
            "捕获桌面失败：无法验证目标会话的桌面或身份。" or "无法从已创建进程的句柄确认启动时间。" or
            "无法验证已创建进程的句柄。" or "进程启动时间或标识不符合本次启动。" or "已错过本次启动的窗口确认时限。" or
            "已创建进程的标识、启动时间、会话或所有者校验未通过。" or "焦点确认已取消或已到时限。" or
            "目标进程已退出或无法确认仍在运行。" or "目标窗口自行成为前台。" or
            "已找到目标窗口，但前台窗口在时限内仍不可确认。" or "等待超时：目标进程有窗口，未找到可激活的顶层窗口。" or
            "等待超时：目标进程未出现顶层窗口。" or "窗口确认中断：系统未能继续验证目标桌面或进程。" or
            "目标会话登录或输入桌面已变化。" or "目标会话所有者已变化。" or "焦点请求已取消：目标会话授权未通过。" or
            "准备激活时暂时无法读取前台窗口。" or "前台已转移到其他窗口，已停止焦点切换。" or
            "目标会话在启动后出现新的输入活动，已停止焦点切换。" or "无法读取目标会话输入状态，已停止焦点切换。" or
            "准备激活时目标窗口已关闭或更换。" or "目标窗口已在前台。" or "Windows 未接受还原目标窗口的请求。" or
            "准备激活时目标窗口已不可用。" or "已确认目标窗口在前台。" or "等待实际前台确认超时。" or
            "Windows 未接受激活请求。" => diagnostic,
            _ => "unrecognized-foreground-diagnostic"
        };
    }

    internal static async Task<(Route? Route, ExecResult? Error)> PrepareAsync(ActionItem action, AppConfig config,
        CancellationToken ct)
    {
        if (!CloudUpdater.IsDevelopmentBuild || !config.Actions.Contains(action) ||
            action.LaunchMode != ProgramLaunchMode.Explorer ||
            action.AccountId == QuickActionPlan.PrimaryId || action.Kind != ActionKind.Launch || action.BgiQueueMode != BgiQueueMode.Off ||
            !BgiSessionLaunch.TryExecutable(action.ExePath, out var executable) || !BgiSessionLaunch.TryGroup(action.Arguments, out var group) ||
            QuickActionPlan.ResolveCurrentPrimarySession() is not { } primary) return default;

        string accountId = action.AccountId;
        var accounts = config.Accounts.Where(account => account?.Id == accountId).Take(2).ToArray();
        if (accounts.Length == 0) return default;
        if (accounts.Length != 1) return (null, ExecResult.Fail("目标账号有重复标识，请修正账号配置。"));
        var account = accounts[0];
        var address = ModuleMessaging.RdpTarget.From(account);
        if (!RdpSessionOperation.UsesLocalSession(address.Host, AccountScope.IsLanAgentPaired(account)) ||
            !PinnedPathMatches(config, address.User, executable)) return default;

        string? owner = RdpSessionOperation.ResolveOwner(address.User);
        if (owner == primary.OwnerSid) return default;
        if (owner == null || RdpSessionOperation.ResolveOwner(address.Login) != owner || !AccountScope.IsAllowed(account, config))
            return (null, ExecResult.Fail("无法核实目标 Windows 用户或执行权限。"));
        if (!string.IsNullOrWhiteSpace(address.Host) && !await RdpSessionOperation.IsVerifiedFileDropHostAsync(address.Host).ConfigureAwait(false))
            return (null, ExecResult.Fail("无法核实 RDP 地址属于本机。"));
        ct.ThrowIfCancellationRequested();

        var (session, error) = RdpSessionOperation.FindLocal(address.User, address.Login, address.SessionId);
        if (session is not { State: "Active" } || session.Id == primary.Id || session.OwnerSid != owner ||
            SessionExplorer.Inspect(session.Id) is not { } binding || binding.OwnerSid != owner || binding.LogonTime != session.LogonTime)
            return (null, ExecResult.Fail(error ?? "目标 Windows 会话未连接或身份已变更。"));

        string helper = BgiSessionHelperBootstrap.InstalledHelper;
        if (EngineComponentVersions.Read(helper, EngineComponentVersions.AgentFile) is not { } version || version < MinimumHelper)
            return (null, ExecResult.Fail("本机缺少 1.0.23 或更新版本的开发版 BetterGI 会话助手。"));

        var sid = new SecurityIdentifier(owner);
        bool stopBgi = action.StopBgiFirst, closeGame = action.CloseGenshin;
        int stopWait = action.StopWaitSeconds;
        bool RelayMatches()
        {
            var relay = RelayClient.FindLiveBySession(session.Id);
            return relay == null || ReferenceEquals(relay, RelayClient.FindLiveForAccount(account, session.Id, out _)) &&
                relay.MatchesFileDropPeer(sid, out _);
        }
        bool Authorized() => !ct.IsCancellationRequested && ReferenceEquals(App.Config, config) &&
            CloudUpdater.IsDevelopmentBuild && action.UseDesktopBgiHelper && QuickActionPlan.MatchesCurrentPrimarySession(primary.Id, primary.OwnerSid) &&
            config.Actions.Contains(action) && action.AccountId == accountId && action.Kind == ActionKind.Launch &&
            action.LaunchMode == ProgramLaunchMode.Explorer &&
            action.BgiQueueMode == BgiQueueMode.Off && action.StopBgiFirst == stopBgi && action.CloseGenshin == closeGame &&
            action.StopWaitSeconds == stopWait && BgiSessionLaunch.TryExecutable(action.ExePath, out var path) &&
            string.Equals(path, executable, StringComparison.OrdinalIgnoreCase) &&
            BgiSessionLaunch.TryGroup(action.Arguments, out var task) && task == group &&
            config.Accounts.Count(candidate => candidate?.Id == accountId) == 1 && config.Accounts.Contains(account) &&
            ModuleMessaging.RdpTarget.From(account) == address && AccountScope.IsAllowed(account, config) &&
            PinnedPathMatches(config, address.User, executable) && SessionExplorer.Inspect(session.Id) == binding && RelayMatches();

        if (!Authorized()) return (null, ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage));
        var target = new ActionService.Target
        {
            Account = account, ExpectedOwnerSid = owner, Authorize = Authorized,
            Session = new SessionInfo { Id = session.Id, UserName = account.UserName, State = session.State, SessionName = session.Station }
        };
        return (new Route(target, new BgiSessionLaunch.Request(binding, executable, group,
            RunAsAdmin: true, BringToForeground: true, UseExplorer: true), helper, Authorized), null);
    }

    private static bool PinnedPathMatches(AppConfig config, string user, string executable)
    {
        if (config.Settings.BgiPinnedUsers?.Contains(user, StringComparer.OrdinalIgnoreCase) != true ||
            config.Settings.BgiPaths == null) return false;
        var paths = config.Settings.BgiPaths.ToArray();
        var matches = paths.Where(pair => BgiSessionLaunch.TryExecutable(pair.Value, out var path) &&
            string.Equals(path, executable, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 && string.Equals(matches[0].Key, user, StringComparison.OrdinalIgnoreCase);
    }
}
