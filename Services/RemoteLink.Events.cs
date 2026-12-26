using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    private sealed record AccountEvent(string? Type, PermissionsReply? Account, string? MinVersion);
    private sealed record UpgradeReply(string? MinVersion);
    private static readonly TimeSpan EventIdleTimeout = TimeSpan.FromSeconds(45);
    internal static event Action<object, string?, bool?>? BgiJsRepositoryChanged;
    internal static event Action<object, string?>? DesktopPluginRepositoryChanged;
    static partial void OnRouteRepositoryEvent(Uri endpoint, string bindingName, string? revision, bool? canUpload);

    private static string DisplayTier(Profile profile) => !string.IsNullOrWhiteSpace(profile.TierLabel)
        ? profile.TierLabel : NormalizeTier(profile.Tier, profile.Vip) switch
    {
        "svip" => "SVIP",
        "svip-promax" => "SVIP ProMax",
        _ => "VIP"
    };

    private static string NormalizeTier(string? tier, bool vip)
        => !string.IsNullOrWhiteSpace(tier) ? tier : vip ? "vip" : "regular";

    private static Profile WithMembership(Profile profile, PermissionsReply reply)
    {
        bool vip = reply.Vip ?? profile.Vip;
        string tier = NormalizeTier(reply.Tier ?? (vip == profile.Vip ? profile.Tier : null), vip);
        return profile with
        {
            Tier = tier,
            TierLabel = !string.IsNullOrWhiteSpace(reply.TierLabel) ? reply.TierLabel
                : tier == profile.Tier ? profile.TierLabel : null,
            Vip = vip,
            CanControl = reply.CanControl ?? profile.CanControl,
            CanLive = reply.CanLive ?? vip,
            MinBitrateKbps = reply.MinBitrateKbps ?? profile.MinBitrateKbps,
            MaxBitrateKbps = reply.MinBitrateKbps.HasValue ? reply.MaxBitrateKbps : reply.MaxBitrateKbps ?? profile.MaxBitrateKbps,
            RelayBitrateKbps = reply.RelayBitrateKbps ?? profile.RelayBitrateKbps
        };
    }

    private static HttpRequestMessage CreateCloudRequest(Uri endpoint, string path, HttpMethod method, string? token)
    {
        var request = new HttpRequestMessage(method, new Uri(endpoint, "/api/remote/" + path));
        request.Headers.Add(PlatformHeader, ClientPlatform);
        request.Headers.Add(VersionHeader, ClientVersion);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task MaintainAccountEventsAsync(ActiveAccount account)
    {
        CancellationToken ct = account.Lifetime.Token;
        bool legacySyncAttempted = false;
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                long sent = TimeProvider.System.GetTimestamp();
                using var request = CreateCloudRequest(account.Endpoint, "events", HttpMethod.Get, account.Token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/x-ndjson"));
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                switch (response.StatusCode)
                {
                    case HttpStatusCode.Unauthorized:
                        ExpireAccount(account);
                        return;
                    case HttpStatusCode.UpgradeRequired:
                        SetUpgradeMessage(account, await ReadUpgradeMessageAsync(response, ct).ConfigureAwait(false));
                        return;
                    case HttpStatusCode.NotFound:
                    case HttpStatusCode.MethodNotAllowed:
                    case HttpStatusCode.NotImplemented:
                        if (!legacySyncAttempted)
                        {
                            legacySyncAttempted = true;
                            Task current;
                            lock (Sync)
                            {
                                if (_activeAccount != account) return;
                                current = GetPermissionRequestLocked(account);
                            }
                            await ObservePermissionRequestAsync(current).ConfigureAwait(false);
                        }
                        await CheckDevicePresenceAsync(account, ct).ConfigureAwait(false);
                        // Older services can start serving push after a server update. Probe the event route at a low rate.
                        await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                        continue;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentType?.MediaType != "application/x-ndjson")
                    throw new InvalidDataException("远程账号事件格式无效。");

                // Seed the room clock on an authenticated connection. Later ticket
                // responses keep it current, independent of changes to Windows time.
                if (account.Endpoint.Scheme == Uri.UriSchemeHttps && response.Headers.Date is { } server)
                {
                    lock (Sync)
                    {
                        if (_activeAccount != account) return;
                        if (!account.RoomTime.HasSample) account.RoomTime.ObserveServer(sent, server);
                    }
                }

                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var lines = new EventLines(stream);
                while (!ct.IsCancellationRequested)
                {
                    readDeadline.CancelAfter(EventIdleTimeout);
                    byte[]? line = await lines.ReadAsync(readDeadline.Token).ConfigureAwait(false);
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    var update = JsonSerializer.Deserialize<AccountEvent>(line, Json);
                    switch (update?.Type)
                    {
                        case "account" when update.Account != null:
                            UpdateMembership(account, update.Account, fromEvents: true);
                            if (ReferenceEquals(DesktopPluginSession, account))
                            {
                                DesktopPluginRepositoryChanged?.Invoke(account, update.Account.DesktopPluginRevision);
                                BgiJsRepositoryChanged?.Invoke(account, update.Account.BgiJsRevision, update.Account.CanUploadBgiJs);
                                OnRouteRepositoryEvent(account.Endpoint, account.BindingName, update.Account.RouteRepositoryRevision,
                                    update.Account.CanUploadRoutes);
                            }
                            failures = 0;
                            break;
                        case "heartbeat":
                            failures = 0;
                            break;
                        case "expired":
                            ExpireAccount(account);
                            return;
                        case "upgrade":
                            SetUpgradeMessage(account, UpgradeMessage(update.MinVersion));
                            return;
                    }
                    if (update?.Type is "account" or "heartbeat")
                        await CheckDevicePresenceAsync(account, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { /* Keep the last confirmed membership across transport failures. */ }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures++, 5))), ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }

    private static async Task<string> ReadUpgradeMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var reply = await response.Content.ReadFromJsonAsync<UpgradeReply>(Json, timeout.Token).ConfigureAwait(false);
            return UpgradeMessage(reply?.MinVersion);
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            (error is JsonException or HttpRequestException or IOException or NotSupportedException or OperationCanceledException))
        {
            return UpgradeMessage(null);
        }
    }

    private static string UpgradeMessage(string? minimum) =>
        Version.TryParse(minimum, out var version)
            ? $"远程服务要求 SoulLink {version} 或更高版本。"
            : "远程服务要求更新 SoulLink 客户端。";

    private static void SetUpgradeMessage(ActiveAccount account, string message)
    {
        lock (Sync)
        {
            if (_activeAccount != account || _upgradeMessage == message) return;
            _upgradeMessage = message;
        }
        Changed?.Invoke();
    }

    internal sealed class EventLines(Stream source)
    {
        private const int MaxLine = 16 * 1024;
        private readonly byte[] _buffer = new byte[4096];
        private int _start;
        private int _end;

        internal async Task<byte[]?> ReadAsync(CancellationToken ct)
        {
            using var line = new MemoryStream();
            while (true)
            {
                if (_start == _end)
                {
                    _end = await source.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                    _start = 0;
                    if (_end == 0) return line.Length == 0 ? null : line.ToArray();
                }
                int newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                int count = (newline < 0 ? _end : newline) - _start;
                if (line.Length + count > MaxLine) throw new InvalidDataException("远程事件过长。");
                line.Write(_buffer, _start, count);
                _start += count;
                if (newline >= 0)
                {
                    _start++;
                    return line.ToArray();
                }
            }
        }
    }
}
