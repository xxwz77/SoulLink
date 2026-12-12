using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class RdpSessionOperation
{
    internal const string SelfLogoffCapability = "own-rdp-logoff-v1";
    private static readonly CancellationTokenSource DesktopExit = new();

    internal static bool IsDesktopExiting => DesktopExit.IsCancellationRequested;
    internal static CancellationToken DesktopExitToken => DesktopExit.Token;

    // CancelAsync closes the authorization gate synchronously and runs cancellation callbacks off the UI thread.
    internal static Task BeginDesktopExit() => DesktopExit.CancelAsync();

    internal static bool IsAuthorized(Func<bool>? authorize)
    {
        if (IsDesktopExiting) return false;
        try { return authorize?.Invoke() != false && !IsDesktopExiting; }
        catch { return false; }
    }

    internal sealed record Session(int Id, string OwnerSid, long LogonTime, short Protocol, string Station, string State);

    internal static string NormalizeHost(string? host) => (host ?? "").Trim().TrimEnd('.').Trim('[', ']');

    internal static bool IsLocalHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        string name = NormalizeHost(host);
        if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(name, out var address) && IPAddress.IsLoopback(WithoutMappedPrefix(address));
    }

    internal static bool UsesLocalSession(string? host, bool paired)
        => !paired && IsLocalHost(host);

    internal static async Task<bool> IsVerifiedFileDropHostAsync(string host,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null, Func<IEnumerable<IPAddress>>? local = null)
    {
        string name = NormalizeHost(host);
        if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(name, out var address)) return IPAddress.IsLoopback(WithoutMappedPrefix(address));
        if (!name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return false;

        // Use the same local computer name as RDP session setup, after checking where it resolves.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            var resolved = await (resolve ?? Dns.GetHostAddressesAsync)(name, deadline.Token)
                .WaitAsync(deadline.Token).ConfigureAwait(false);
            var localAddresses = (local ?? LocalAddresses)().Select(WithoutMappedPrefix).ToHashSet();
            return resolved.Length > 0 && resolved.Select(WithoutMappedPrefix).All(ip =>
                IPAddress.IsLoopback(ip) || localAddresses.Contains(ip));
        }
        catch (Exception ex) when (ex is SocketException or NetworkInformationException or OperationCanceledException)
        {
            return false;
        }
    }

    private static IPAddress WithoutMappedPrefix(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IEnumerable<IPAddress> LocalAddresses()
        => NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter =>
            adapter.GetIPProperties().UnicastAddresses.Select(info => info.Address));

    internal static string? ResolveOwner(string configuredUser)
    {
        try
        {
            string principal = configuredUser.Trim();
            if (principal.StartsWith(@".\", StringComparison.Ordinal)) principal = Environment.MachineName + principal[1..];
            if (!principal.Contains('\\') && !principal.Contains('@')) principal = Environment.MachineName + "\\" + principal;
            return ((SecurityIdentifier)new NTAccount(principal).Translate(typeof(SecurityIdentifier))).Value;
        }
        catch (SystemException) { return null; }
    }

    internal static Session? Inspect(int id)
        => Inspect(id, requireActualDisconnectedState: false);

    internal static Session? Inspect(int id, bool requireActualDisconnectedState)
    {
        if (id <= 0 || WtsSessionQuery.ReadIdentity(id, requireActualDisconnectedState) is not { } info) return null;
        var (user, domain) = WtsSessionQuery.AccountForSession(id);
        if (user.Length == 0 || domain.Length == 0 || ResolveOwner(domain + "\\" + user) is not { } sid) return null;
        if (requireActualDisconnectedState)
        {
            var rechecked = WtsSessionQuery.ReadIdentity(id, requireActualDisconnectedState: true);
            if (rechecked is not { } current || current.LogonTime != info.LogonTime) return null;
            info = current;
        }
        return new(id, sid, info.LogonTime, info.Protocol, info.Station, info.State);
    }

    internal static bool IsSafeRdp(Session session, uint console)
        => HasNonConsoleLogin(session, console) && session.Protocol == 2 && session.State is "Active" or "Disc";

    private static bool HasNonConsoleLogin(Session session, uint console)
        => session.Id > 0 && console != uint.MaxValue && (uint)session.Id != console && session.LogonTime > 0 &&
            !session.Station.StartsWith("console", StringComparison.OrdinalIgnoreCase);

    // Disconnecting the RDP transport can clear both the station name and the protocol type.
    // A known off-console login in this state can be reused without a Windows disconnect call.
    internal static bool CanReuseDisconnectedLogin(Session session, uint console)
        => HasNonConsoleLogin(session, console) && session.Protocol == 0 && session.Station.Length == 0 && session.State == "Disc";

    internal static (Session? session, string? error) Select(IEnumerable<Session?>? candidates, string ownerSid, int configuredId,
        uint console) => Select(candidates, ownerSid, configuredId, console, forConnection: false);

    internal static (Session? session, string? error) Select(IEnumerable<Session?>? candidates, string ownerSid, int configuredId,
        uint console, bool forConnection)
    {
        if (candidates == null) return (null, "无法核实本机 Windows 会话。");
        var sessions = candidates.ToArray();
        if (sessions.Any(session => session == null)) return (null, "无法核实同名 Windows 会话的身份。");
        var matches = sessions.OfType<Session>().Where(session => session.OwnerSid == ownerSid &&
            (configuredId <= 0 || session.Id == configuredId)).ToArray();
        if (matches.Length == 0) return (null, null);
        if (matches.Length != 1 || !(IsSafeRdp(matches[0], console) ||
            forConnection && CanReuseDisconnectedLogin(matches[0], console)))
            return (null, "无法唯一核实一个非控制台 RDP 会话。");
        return (matches[0], null);
    }

    // Keep the original entry point for independently installed desktop modules.
    internal static (Session? session, string? error) FindLocal(string user, string rdpUser, int configuredId)
        => FindLocal(user, rdpUser, configuredId, forConnection: false);

    internal static (Session? session, string? error) FindCommandTarget(string user, string rdpUser, int configuredId)
        => FindLocal(user, rdpUser, configuredId, forConnection: true, command: true);

    private static (Session? session, string? error) FindLocal(string user, string rdpUser, int configuredId, bool forConnection,
        bool command = false)
    {
        string? owner = ResolveOwner(user);
        if (owner == null || ResolveOwner(rdpUser) != owner) return (null, "无法核实 RDP 登录名和配置账号属于同一 Windows 用户。");
        string bare = user.Split('\\')[^1].Split('@')[0];
        var roster = WtsSessionQuery.Enumerate();
        if (configuredId > 0 && roster?.Any(session => session.Id == configuredId &&
            !string.Equals(session.UserName, bare, StringComparison.OrdinalIgnoreCase)) == true)
            return (null, "配置会话号已由其他 Windows 用户占用。");
        var candidates = roster?.Where(session => string.Equals(session.UserName, bare, StringComparison.OrdinalIgnoreCase))
            .Select(session => Inspect(session.Id, requireActualDisconnectedState: command)).ToArray();
        var result = Select(candidates, owner, configuredId, WtsSessionQuery.WTSGetActiveConsoleSessionId(), forConnection);
        if (command && configuredId > 0 && result is (null, null) &&
            candidates?.Any(session => session?.OwnerSid == owner) == true)
            return (null, "当前 Windows 会话号与账号配置不一致。");
        return result;
    }

    internal static (Session? session, string? error) FindConnectionTarget(string user, string rdpUser,
        int configuredId, int observedId, Session? expected,
        Func<string, string, int, (Session? session, string? error)>? find = null)
    {
        var (current, error) = find == null ? FindLocal(user, rdpUser, configuredId, forConnection: true) : find(user, rdpUser, configuredId);
        if (error != null) return (null, error);
        if (current == null) return (null, "无法核实连接前要断开的 Windows 会话。");

        int targetId = configuredId > 0 ? configuredId : observedId;
        if (current.Id != targetId || expected != null && (current.Id != expected.Id ||
            current.OwnerSid != expected.OwnerSid || current.LogonTime != expected.LogonTime))
            return (null, "目标 Windows 登录已变化，请重新连接。");
        return (current, null);
    }

    internal static (bool ok, string reason) Commit(Session expected, Func<bool> authorized,
        Func<int, Session?> inspect, Func<uint> console, Func<int, bool> apply, bool disconnect = false,
        bool allowDisconnectedLogin = false)
    {
        if (!IsAuthorized(authorized) || inspect(expected.Id) is not { } current || current.Id != expected.Id || current.OwnerSid != expected.OwnerSid ||
            current.LogonTime != expected.LogonTime || !IsAuthorized(authorized))
            return (false, "会话身份或授权已变更。");
        uint physicalConsole = console();
        bool safeRdp = IsSafeRdp(current, physicalConsole);
        if (disconnect && current.State == "Disc" && (safeRdp || CanReuseDisconnectedLogin(current, physicalConsole)))
            return (true, "会话已断开，直接连接。");
        if (!(safeRdp || allowDisconnectedLogin && CanReuseDisconnectedLogin(current, physicalConsole)) || !IsAuthorized(authorized))
            return (false, "会话身份或授权已变更。");
        if (apply(current.Id)) return (true, disconnect ? "已请求断开原 RDP 连接。" : "Windows 已接受注销请求。");
        return (false, (disconnect ? "断开会话失败" : "注销会话失败") + "（Windows 错误 " + Marshal.GetLastWin32Error() + "）。");
    }

    internal static (bool ok, string reason) Disconnect(Session expected, Func<bool> authorized)
        => Commit(expected, authorized, Inspect, WtsSessionQuery.WTSGetActiveConsoleSessionId,
            id => WtsSessionQuery.WTSDisconnectSession(IntPtr.Zero, id, wait: true), disconnect: true);

    internal static (bool ok, string reason) DisconnectCommandTarget(Session expected, Func<bool> authorized)
        => Commit(expected, authorized, id => Inspect(id, requireActualDisconnectedState: true),
            WtsSessionQuery.WTSGetActiveConsoleSessionId,
            id => WtsSessionQuery.WTSDisconnectSession(IntPtr.Zero, id, wait: true), disconnect: true);

    internal static (bool ok, string reason) RequestLogoff(Session expected, Func<bool> authorized)
        => Commit(expected, authorized, Inspect, WtsSessionQuery.WTSGetActiveConsoleSessionId,
            id => WtsSessionQuery.WTSLogoffSession(IntPtr.Zero, id, wait: false));

    internal static async Task<(bool ok, string reason)> LogoffLocalAsync(Session expected, Func<bool> authorized,
        bool requireCompletion = false, bool command = false, Action? accepted = null)
    {
        var request = command
            ? Commit(expected, authorized, id => Inspect(id, requireActualDisconnectedState: true),
                WtsSessionQuery.WTSGetActiveConsoleSessionId,
                id => WtsSessionQuery.WTSLogoffSession(IntPtr.Zero, id, wait: false), allowDisconnectedLogin: true)
            : RequestLogoff(expected, authorized);
        if (!request.ok) return request;
        accepted?.Invoke();
        for (int attempt = 0; attempt < 20; attempt++)
        {
            await Task.Delay(250).ConfigureAwait(true);
            var remaining = WtsSessionQuery.Enumerate();
            if (remaining?.All(session => session.Id != expected.Id) == true ||
                Inspect(expected.Id) is { } current && current.LogonTime != expected.LogonTime)
                return (true, "会话 " + expected.Id + " 已注销。");
        }
        return (!requireCompletion, "Windows 已接受注销请求，会话尚未确认退出。");
    }

    internal static async Task<(bool ok, string reason)> RestartLocalAsync(Session original, Func<bool> allowed,
        Func<Task<(bool ok, string reason)>> logoff, Func<bool, (Session? session, string? error)> inspect,
        Func<Task<(bool ok, string reason)>> connect, string caption, Func<Task>? waitForLogin = null)
    {
        const string revocation = "原 RDP 会话已注销，授权或配置已变更，未继续重启。";
        if (!IsAuthorized(allowed)) return (false, "会话授权已变更，未执行重启。");
        var ended = await logoff();
        if (!ended.ok) return (false, "重启在注销阶段未完成。" + ended.reason);
        if (!IsAuthorized(allowed)) return (false, revocation);

        // A login created while Windows was closing the original one does not belong to this restart.
        var remaining = inspect(true);
        if (remaining.error != null || remaining.session != null)
            return (false, "原 RDP 会话已注销，当前 Windows 登录状态已变化，未重新登录。");
        if (!IsAuthorized(allowed)) return (false, revocation);
        var connection = await connect();
        if (!connection.ok) return (false, "原 RDP 会话已注销，重新登录失败。" + connection.reason);

        for (int attempt = 0; attempt < 12; attempt++)
        {
            if (!IsAuthorized(allowed)) return (false, revocation);
            var current = inspect(false);
            if (current.error != null) break;
            if (current.session is { State: "Active" } login && login.LogonTime != original.LogonTime &&
                login.OwnerSid == original.OwnerSid && IsAuthorized(allowed))
                return (true, "会话「" + caption + "」已重启，RDP 画面已连接。");
            if (attempt < 11) await (waitForLogin?.Invoke() ?? Task.Delay(200));
        }
        return (false, "原 RDP 会话已注销，尚未确认新的 Windows 登录。");
    }
}
