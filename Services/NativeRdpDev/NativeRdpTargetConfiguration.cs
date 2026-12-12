using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class NativeRdpTargetConfiguration
{
    internal static SoulLinkNativeTarget? Normalize(SoulLinkNativeTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.AccountId) || target.Port is < 1 or > 65535) return null;

        string login = target.Login?.Trim() ?? "";
        string? domain = target.Domain;
        int separator = login.IndexOf('\\');
        if (separator >= 0)
        {
            if (domain != null || separator == 0) return null;
            domain = login[..separator];
            login = login[(separator + 1)..];
        }
        if (!NativeRdpWorkerProcess.ValidLogin(login)) return null;

        string host = target.Host;
        if (target.LocalDelivery)
        {
            if (login.Contains('@') || (domain != null && domain != "." &&
                !string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase)))
                return null;
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
                IPAddress.TryParse(host, out var local) && IPAddress.IsLoopback(local) &&
                local.AddressFamily == AddressFamily.InterNetworkV6)
                host = "127.0.0.1";
            return BoundDevA2.IsLiteralLocalTarget(host, target.Port)
                ? target with { Host = host, Login = login, Domain = null, CertificateFingerprint = null }
                : null;
        }

        if (domain != null && domain != "." && !NativeRdpWorkerProcess.ValidLogin(domain)) return null;
        try
        {
            host = IPAddress.TryParse(host, out var address) ? address.ToString() : new IdnMapping().GetAscii(host).ToLowerInvariant();
        }
        catch (ArgumentException) { return null; }
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown) return null;
        return target with { Host = host, Login = login, Domain = domain, CertificateFingerprint = NormalizeFingerprint(target.CertificateFingerprint) };
    }

    internal static bool IsExact(SoulLinkNativeTarget target) => Normalize(target) == target;

    internal static string? NormalizeFingerprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string hash = string.Concat(value.Where(c => !char.IsWhiteSpace(c) && c != ':')).ToLowerInvariant();
        return DeferredPeerEvidence.IsHash(hash) ? hash : null;
    }

    internal static DeferredPeerEvidence? ConfiguredPeer(SoulLinkNativeTarget target) =>
        !target.LocalDelivery && IsExact(target) && target.CertificateFingerprint is { } fingerprint
            ? new(Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(target))), fingerprint)
            : null;

    internal static async Task<Socket> ConnectAsync(SoulLinkNativeTarget target, CancellationToken token)
    {
        var addresses = IPAddress.TryParse(target.Host, out var address)
            ? new[] { address }
            : await Dns.GetHostAddressesAsync(target.Host, token).ConfigureAwait(false);
        SocketException? failure = null;
        foreach (var candidate in addresses)
        {
            var endpoint = candidate.IsIPv4MappedToIPv6 ? candidate.MapToIPv4() : candidate;
            var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                // Do not hold small GFX frame acknowledgements or input behind a previous send.
                socket.NoDelay = true;
                await socket.ConnectAsync(new IPEndPoint(endpoint, target.Port), token).ConfigureAwait(false);
                return socket;
            }
            catch (SocketException error)
            {
                socket.Dispose();
                failure = error;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw failure ?? new SocketException((int)SocketError.HostNotFound);
    }
}
