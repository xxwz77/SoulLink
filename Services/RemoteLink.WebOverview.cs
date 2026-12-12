using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    // Called only for an owner-verified local browser. The client supplies no address or token.
    internal static async Task<object> WebOverviewDevicesAsync(string? expectedDevice)
    {
        ActiveAccount account;
        CancellationTokenSource timeout;
        lock (Sync)
        {
            if (_activeAccount is not { } current || !IsIdentifier(expectedDevice) ||
                !string.Equals(BoundDeviceId(current), expectedDevice, StringComparison.OrdinalIgnoreCase))
                return new { ok = false, signedOut = true };
            account = current;
            timeout = CancellationTokenSource.CreateLinkedTokenSource(account.Lifetime.Token);
        }
        using (timeout)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var ct = timeout.Token;
            try
            {
                var directory = await RequestAsync<DevicesReply>(account.Endpoint, "devices", HttpMethod.Get,
                    account.Token, null, ct).ConfigureAwait(false);
                if (!directory.Ok || directory.Devices == null) return new { ok = false };
                var devices = directory.Devices.Where(d => d.Online && IsIdentifier(d.Id) &&
                        !d.Id.Equals(expectedDevice, StringComparison.OrdinalIgnoreCase))
                    .DistinctBy(d => d.Id, StringComparer.OrdinalIgnoreCase).ToArray();
                using var gate = new SemaphoreSlim(3);
                var results = await Task.WhenAll(devices.Select(async device =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try { return await ReadWebDeviceAsync(account, device, ct).ConfigureAwait(false); }
                    catch (Exception) { return null; }
                    finally { gate.Release(); }
                })).ConfigureAwait(false);
                lock (Sync)
                {
                    if (!ReferenceEquals(account, _activeAccount)) return new { ok = false };
                    return new { ok = true, deviceId = expectedDevice, groups = results.OfType<object>().ToArray(),
                        unavailable = results.Count(x => x == null) };
                }
            }
            catch (Exception) { return new { ok = false }; }
        }
    }

    private static async Task<object?> ReadWebDeviceAsync(ActiveAccount account, Device device, CancellationToken ct)
    {
        object? Project(JsonObject? data, Uri root, string route)
        {
            if (data?["ok"]?.GetValue<bool>() != true || data["snapshotComplete"]?.GetValue<bool>() == false ||
                !string.Equals(data["deviceId"]?.GetValue<string>(), device.Id, StringComparison.OrdinalIgnoreCase) ||
                data["sessions"] is not JsonArray sessions) return null;
            // Never forward directToken, paths or a peer's command channel to the browser.
            var roles = sessions.OfType<JsonObject>().Where(s => s["bound"]?.GetValue<bool>() == true &&
                s["primarySession"]?.GetValue<bool>() != true).Select(s =>
            {
                var role = new JsonObject();
                foreach (var key in new[] { "id","user","nick","label","online","bound","rdpState","bgiRunning",
                    "screen","configGroup","today","videoEnabled","lanPaired","recording","bgiLogIdleMinutes" })
                    role[key] = s[key]?.DeepClone();
                return role;
            }).ToArray();
            return new { device = device.Id, name = device.Name, roles, route, root = root.AbsoluteUri };
        }

        if (TryLanOrigin(device, out var origin))
        {
            // Two installations on the same PC can have different ports and device IDs.
            if (Uri.TryCreate(WebHost.LanAddress, UriKind.Absolute, out var self) && self.Host == origin.Host &&
                origin.Scheme == "http") origin = new UriBuilder(origin) { Host = "127.0.0.1" }.Uri;
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probe.CancelAfter(TimeSpan.FromMilliseconds(900));
            try
            {
                using var response = await LanReadClient.GetAsync(new Uri(origin, "/api/sessions?picks=1"), probe.Token)
                    .ConfigureAwait(false);
                if (response.IsSuccessStatusCode && Project(await response.Content.ReadFromJsonAsync<JsonObject>(
                    Json, probe.Token).ConfigureAwait(false), origin, "lan") is { } direct) return direct;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* Try the authenticated tunnel below. */ }
        }
        var data = await RequestAsync<JsonObject>(account.Endpoint, $"devices/{device.Id}/proxy/api/sessions?picks=1",
            HttpMethod.Get, account.Token, null, ct).ConfigureAwait(false);
        return Project(data, new Uri(account.Endpoint, $"/api/remote/browser/devices/{device.Id}/workspace/"), "tunnel");
    }
}
