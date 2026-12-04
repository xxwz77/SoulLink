using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed record DesktopSessionTrustTarget(string Device, string DeviceName, string Target, string Label);

internal sealed record DesktopSessionTrustGrant(string Id, string Device, string DeviceName, string Target, string Label,
    string Owner, string Username, string Access, bool AllowLogs, bool Online, bool Paused, DateTimeOffset? ExpiresAt)
{
    internal bool IsExpired => ExpiresAt is { } end && end <= DateTimeOffset.UtcNow;
    internal bool IsAvailable => Online && !Paused && !IsExpired;
    internal bool CanOpen => IsAvailable && (Access is "view" or "full");
}

internal sealed record DesktopSessionTrustPlacement(bool Home = true, bool Remote = true, bool Console = true,
    bool Updates = true, bool Automation = true, bool QuickActions = true)
{
    internal static readonly DesktopSessionTrustPlacement All = new();
}

internal sealed record DesktopSessionTrustList(bool ShowGranted, DesktopSessionTrustTarget[] Owned,
    DesktopSessionTrustGrant[] Outgoing, DesktopSessionTrustGrant[] Incoming,
    Dictionary<string, DesktopSessionTrustPlacement>? Placements = null)
{
    internal DesktopSessionTrustPlacement PlacementFor(string owner) =>
        Placements?.GetValueOrDefault(owner) ?? DesktopSessionTrustPlacement.All;
}

internal static partial class RemoteLink
{
    private static readonly JsonSerializerOptions SessionTrustJson = new(JsonSerializerDefaults.Web);
    internal static event Action? DesktopSessionTrustChanged;

    internal static async Task<DesktopSessionTrustList> DesktopSessionTrustListAsync(CancellationToken ct)
    {
        var reply = await DesktopSessionTrustAsync("list", null, ct).ConfigureAwait(false);
        return reply.Deserialize<DesktopSessionTrustList>(SessionTrustJson) ?? throw new InvalidDataException("无法读取会话授信。");
    }

    internal static async Task<JsonElement> DesktopSessionTrustAsync(string path, object? body, CancellationToken ct)
    {
        ActiveAccount account;
        lock (Sync) account = _activeAccount ?? throw new InvalidOperationException("请先登录 SoulLink。");
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(account.Lifetime.Token, ct);
        var reply = await RequestAsync<JsonElement>(account.Endpoint, "session-trust/" + path,
            body == null ? HttpMethod.Get : HttpMethod.Post, account.Token, body, scope.Token).ConfigureAwait(false);
        scope.Token.ThrowIfCancellationRequested();
        if (!reply.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException(reply.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString() : "会话授信操作失败。");
        if (body != null) DesktopSessionTrustChanged?.Invoke();
        return reply;
    }

    internal static async Task DownloadDesktopSessionTrustLogAsync(string grantId, DateOnly day, Stream stream, CancellationToken ct)
    {
        if (!IsIdentifier(grantId)) throw new ArgumentException("会话授信记录无效。", nameof(grantId));
        ActiveAccount account;
        lock (Sync) account = _activeAccount ?? throw new InvalidOperationException("请先登录 SoulLink。");
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(account.Lifetime.Token, ct);
        scope.CancelAfter(TimeSpan.FromSeconds(115));
        using var request = CreateCloudRequest(account.Endpoint,
            "session-trust/grants/" + grantId + "/logs/" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            HttpMethod.Get, account.Token);
        using var response = await TrustTransfers.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, scope.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException(response.StatusCode switch
            {
                HttpStatusCode.Forbidden => "日志授权已关闭、暂停或到期。",
                HttpStatusCode.NotFound => "该日期没有可下载的日志，或设备暂不支持日志下载。",
                HttpStatusCode.GatewayTimeout => "设备未及时响应，请检查设备是否在线。",
                _ => $"日志下载失败（HTTP {(int)response.StatusCode}）。"
            });
        if (response.Content.Headers.ContentType?.MediaType != "application/zip" ||
            response.Content.Headers.ContentLength is not long length || length is <= 0 or > BgiTrustLogs.MaxZip)
            throw new InvalidDataException("设备返回的日志格式或大小无效。");
        await using var input = await response.Content.ReadAsStreamAsync(scope.Token).ConfigureAwait(false);
        await BgiTrustLogs.CopySnapshotAsync(input, stream, length, scope.Token).ConfigureAwait(false);
    }
}
