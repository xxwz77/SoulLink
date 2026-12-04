using System;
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
