using System;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Relay;

namespace SoulLink.Services;

internal static class SessionExplorerService
{
    internal const string ModuleId = "rdp-explorer";
    private const string RemoteUnavailable = "当前 RDP 不在这台 Windows 上，无法传递本机盘符路径。";
    private const string Unverified = "无法核实该 Windows 登录会话或其注入代理，请重新连接并更新会话代理。";
    internal sealed record MenuSession(Account Account, int SessionId, RelayClient Relay)
    {
        public string Caption => Account.Caption;
    }
    internal static MenuSession[] MenuSessions() => RelayClient.GetLiveSessions()
        .Where(id => id != SessionService.CurrentSessionId)
        .SelectMany(id => App.Config.Accounts.Where(account => AccountScope.IsAllowed(account) &&
            RdpSessionOperation.UsesLocalSession(account.RdpHost, AccountScope.IsLanAgentPaired(account)))
            .Select(account => RelayClient.FindLiveForAccount(account, id, out _) is { } relay
                ? new MenuSession(account, id, relay) : null))
        .OfType<MenuSession>().OrderBy(item => item.Caption).ToArray();

    internal static Task<(bool Ok, string Message)> OpenInSessionAsync(Account account, int sessionId, string path,
        CancellationToken ct = default)
        => Task.Run(() => OpenAsync(account, sessionId, path, inSession: true, ct), ct);

    internal static Task<(bool Ok, string Message)> OpenOnThisDesktopAsync(Account source, int sourceSessionId, string path,
        CancellationToken ct = default)
        => Task.Run(() => OpenAsync(source, sourceSessionId, path, inSession: false, ct), ct);

    internal static Task KeepMenuAsync(MenuSession? remote, Action<SessionExplorer.Reply> status, Action<string> selection,
        CancellationToken ct)
        => Task.Run(async () =>
        {
            if (DesktopPlugins.GetActive(ModuleId) is not { } module ||
                SessionExplorer.Inspect(SessionService.CurrentSessionId) is not { } desktop)
            {
                status(new(false, Unverified));
                return;
            }
            bool LocalAuthorized() => !ct.IsCancellationRequested && ReferenceEquals(module, DesktopPlugins.GetActive(ModuleId)) &&
                SessionExplorer.Inspect(desktop.SessionId) == desktop;
            if (remote == null)
            {
                string executable = AgentExecutable();
                if (!File.Exists(executable)) { status(new(false, "缺少本机的 SoulLink 会话代理。")); return; }
                await SessionExplorer.KeepMenuAsync(desktop, (request, cancellation) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    return Task.FromResult(LocalAuthorized()
                        ? SessionExplorer.StartInCurrentDesktop(executable, request, (uint)Environment.ProcessId) : 0);
                }, LocalAuthorized, status, selection, ct).ConfigureAwait(false);
                return;
            }

            var account = remote.Account;
            string host = account.RdpHost ?? "";
            if (!RdpSessionOperation.UsesLocalSession(host, AccountScope.IsLanAgentPaired(account)) ||
                (!string.IsNullOrWhiteSpace(host) &&
                 !await RdpSessionOperation.IsVerifiedFileDropHostAsync(host).ConfigureAwait(false)))
            {
                status(new(false, RemoteUnavailable));
                return;
            }
            if (SessionExplorer.Inspect(remote.SessionId) is not { } targetSession ||
                targetSession.OwnerSid == desktop.OwnerSid || !AccountScope.IsAllowed(account) ||
                RdpSessionOperation.ResolveOwner(account.UserName) != targetSession.OwnerSid ||
                RdpSessionOperation.ResolveOwner(account.EffectiveRdpUserName) != targetSession.OwnerSid ||
                !ReferenceEquals(remote.Relay, RelayClient.FindLiveForAccount(account, remote.SessionId, out _)))
            {
                status(new(false, Unverified));
                return;
            }
            var sid = new SecurityIdentifier(targetSession.OwnerSid);
            if (!remote.Relay.MatchesFileDropPeer(sid, out uint agent))
            {
                status(new(false, Unverified));
                return;
            }
            var configured = ModuleMessaging.RdpTarget.From(account);
            bool Authorized() => LocalAuthorized() && AccountScope.IsAllowed(account) && configured == ModuleMessaging.RdpTarget.From(account) &&
                SessionExplorer.Inspect(remote.SessionId) == targetSession &&
                ReferenceEquals(remote.Relay, RelayClient.FindLiveBySession(remote.SessionId)) &&
                remote.Relay.MatchesFileDropPeer(sid, out uint current) && current == agent;
            await SessionExplorer.KeepMenuAsync(targetSession,
                (request, cancellation) => remote.Relay.StartSessionExplorerAsync(request, Authorized, cancellation),
                Authorized, status, selection, ct).ConfigureAwait(false);
        }, ct);

    private static string AgentExecutable() => File.Exists(AgentSync.TargetAgent) ? AgentSync.TargetAgent : AgentSync.SourceAgent;

    private static async Task<(bool Ok, string Message)> OpenAsync(Account account, int sessionId, string path,
        bool inSession, CancellationToken ct)
    {
        if (DesktopPlugins.GetActive(ModuleId) is not { } module) return (false, "请先启用 RDP 资源管理器模块。");
        string host = account.RdpHost ?? "";
        if (!RdpSessionOperation.UsesLocalSession(host, AccountScope.IsLanAgentPaired(account)) ||
            (!string.IsNullOrWhiteSpace(host) &&
             !await RdpSessionOperation.IsVerifiedFileDropHostAsync(host).ConfigureAwait(false)))
            return (false, RemoteUnavailable);
        if (!SessionExplorer.TryNormalizePath(path, out path)) return (false, SessionExplorer.InvalidPath);

        int desktopId = SessionService.CurrentSessionId;
        var desktop = SessionExplorer.Inspect(desktopId);
        var session = desktopId != sessionId ? SessionExplorer.Inspect(sessionId) : null;
        if (desktop == null || session == null || !AccountScope.IsAllowed(account) ||
            RdpSessionOperation.ResolveOwner(account.UserName) != session.OwnerSid ||
            RdpSessionOperation.ResolveOwner(account.EffectiveRdpUserName) != session.OwnerSid ||
            RelayClient.FindLiveForAccount(account, sessionId, out _) is not { } relay)
            return (false, Unverified);
        var guest = new SecurityIdentifier(session.OwnerSid);
        if (!relay.MatchesFileDropPeer(guest, out uint agentPid)) return (false, Unverified);

        var target = ModuleMessaging.RdpTarget.From(account);
        bool Authorized() => !ct.IsCancellationRequested && ReferenceEquals(module, DesktopPlugins.GetActive(ModuleId)) &&
            AccountScope.IsAllowed(account) && target == ModuleMessaging.RdpTarget.From(account) &&
            !AccountScope.IsLanAgentPaired(account) && SessionExplorer.Inspect(desktopId) == desktop &&
            SessionExplorer.Inspect(sessionId) == session &&
            ReferenceEquals(relay, RelayClient.FindLiveBySession(sessionId)) &&
            relay.MatchesFileDropPeer(guest, out uint currentPid) && currentPid == agentPid;

        string executable = AgentExecutable();
        if (!File.Exists(executable)) return (false, "缺少 SoulLink 会话代理，请更新引擎组件。");
        Task<uint> StartLocal(SessionExplorer.LaunchRequest request, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(Authorized()
                ? SessionExplorer.StartInCurrentDesktop(executable, request, (uint)Environment.ProcessId) : 0);
        }
        Task<uint> StartRemote(SessionExplorer.LaunchRequest request, CancellationToken cancellation)
            => relay.StartSessionExplorerAsync(request, Authorized, cancellation);

        var origin = inSession ? desktop : session;
        var destination = inSession ? session : desktop;
        var read = await SessionExplorer.RequestAsync(origin, new(path, null),
            inSession ? StartLocal : StartRemote, Authorized, ct).ConfigureAwait(false);
        if (!read.Ok || string.IsNullOrEmpty(read.Identity))
            return (false, "来源 Windows 用户无法提供可用路径。" +
                (string.IsNullOrEmpty(read.Message) ? "" : " " + read.Message));
        var result = await SessionExplorer.RequestAsync(destination, new(path, read.Identity),
            inSession ? StartRemote : StartLocal, Authorized, ct).ConfigureAwait(false);
        return (result.Ok, result.Message);
    }
}
