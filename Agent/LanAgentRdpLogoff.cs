using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Agent;

internal static class LanAgentRdpLogoff
{
    internal static bool CanAdvertise(LanAgentConfiguration config) => config.RdpHost.Length > 0 && InspectOwn(config) != null;

    internal static async Task<LanAgentResult> ExecuteAsync(LanAgentConfiguration config, LanAgentCommand command, Guid id,
        LanAgentConnection connection, Func<bool> paired, CancellationToken ct)
    {
        LanAgentResult Fail(string message) => new(command.Id, false, message);
        if (!string.Equals(config.RdpHost, RdpSessionOperation.NormalizeHost(command.RdpHost), StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(command.WindowsUser) || RdpSessionOperation.ResolveOwner(command.WindowsUser) != config.Owner.Value ||
            InspectOwn(config) is not { } session || !await IsThisComputerAsync(config.RdpHost, ct).ConfigureAwait(false))
            return Fail("无法核实代理所在电脑、Windows 用户和非控制台 RDP 会话，请核对配对文件。");
        if (!paired() || !await connection.AuthorizeLogoffAsync(id, ct).ConfigureAwait(false))
            return Fail("注销授权已变更。");
        var result = RdpSessionOperation.RequestLogoff(session, () => !ct.IsCancellationRequested && paired());
        return new(command.Id, result.ok, result.ok ? "B 端 Windows 已接受当前 RDP 会话的注销请求。" : result.reason);
    }

    private static RdpSessionOperation.Session InspectOwn(LanAgentConfiguration config)
    {
        using var process = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        if (process.SessionId != config.SessionId || identity.User != config.Owner ||
            RdpSessionOperation.Inspect(config.SessionId) is not { } session || session.OwnerSid != config.Owner.Value ||
            !RdpSessionOperation.IsSafeRdp(session, WtsSessionQuery.WTSGetActiveConsoleSessionId())) return null;
        return session;
    }

    private static async Task<bool> IsThisComputerAsync(string host, CancellationToken ct)
    {
        try
        {
            var local = NetworkInterface.GetAllNetworkInterfaces().SelectMany(network => network.GetIPProperties().UnicastAddresses)
                .Select(address => Normalize(address.Address)).ToHashSet();
            var target = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            return target.Length > 0 && target.All(address => !IPAddress.IsLoopback(Normalize(address)) && local.Contains(Normalize(address)));
        }
        catch (Exception ex) when (ex is SocketException or NetworkInformationException or ArgumentException) { return false; }
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
