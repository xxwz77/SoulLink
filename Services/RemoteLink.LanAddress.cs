using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    private sealed record LanAddressReply(bool Ok);
    private static readonly HttpClient LanReadClient = new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    }) { MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    private static bool TryLanOrigin(Device device, out Uri origin)
    {
        origin = null!;
        if (!Uri.TryCreate(device.LanAddress, UriKind.Absolute, out var candidate) ||
            candidate.Scheme is not ("http" or "https") || candidate.AbsolutePath != "/" ||
            candidate.Query.Length != 0 || candidate.Fragment.Length != 0 || candidate.UserInfo.Length != 0 ||
            !IPAddress.TryParse(candidate.IdnHost.Trim('[', ']'), out var ip) || !IsPrivateLanIp(ip))
            return false;
        origin = candidate;
        return true;
    }

    private static async Task<IReadOnlyList<Session>?> TryLanOverviewAsync(Device device, CancellationToken cancellationToken)
    {
        if (!TryLanOrigin(device, out var origin)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(750));
        try
        {
            // Direct access uses the device's existing LAN policy. Cloud credentials stay on the cloud connection.
            using var response = await LanReadClient.GetAsync(new Uri(origin, "/api/sessions"), timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var overview = await response.Content.ReadFromJsonAsync<OverviewReply>(Json, timeout.Token).ConfigureAwait(false);
            return overview is { Ok: true } && string.Equals(overview.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase)
                ? overview.Sessions ?? [] : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException) { return null; }
    }

    private static bool IsPrivateLanIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        byte[] address = ip.GetAddressBytes();
        return address.Length == 4
            ? address[0] == 10 || address[0] == 192 && address[1] == 168 ||
              address[0] == 172 && address[1] is >= 16 and <= 31 || address[0] == 169 && address[1] == 254
            : ip.IsIPv6LinkLocal || (address[0] & 0xfe) == 0xfc;
    }

    internal static async Task PublishLanAddressAsync(Uri endpoint, string deviceId, string deviceToken,
        CancellationToken cancellationToken)
    {
        var changes = Channel.CreateBounded<bool>(1);
        void AddressChanged() => changes.Writer.TryWrite(true);

        WebHost.LanAddressChanged += AddressChanged;
        AddressChanged();
        try
        {
            bool published = false;
            string? lastPublishedAddress = null;
            // Read the latest address after the previous request completes and combine simultaneous changes.
            await foreach (bool _ in changes.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                string? lanAddress = WebHost.LanAddress;
                if (published && lanAddress == lastPublishedAddress) continue;
                published = false;
                using var request = CreateCloudRequest(endpoint, $"tunnel/{deviceId}/lan", HttpMethod.Post, deviceToken);
                request.Content = JsonContent.Create(new { lanAddress }, options: Json);
                try
                {
                    using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.OK &&
                        await response.Content.ReadFromJsonAsync<LanAddressReply>(Json, cancellationToken).ConfigureAwait(false)
                            is { Ok: true })
                    {
                        published = true;
                        lastPublishedAddress = lanAddress;
                    }
                }
                catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException)
                {
                    // A reconnect or address change retries independently of the control channel.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            WebHost.LanAddressChanged -= AddressChanged;
        }
    }
}
