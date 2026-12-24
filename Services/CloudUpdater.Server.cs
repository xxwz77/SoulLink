using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class CloudUpdater
{
    private const int MaximumManifestSize = 512 * 1024;
    private const long MaximumAssetSize = 2L * 1024 * 1024 * 1024;
    private static readonly JsonSerializerOptions ServerJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false
    };
    private static readonly HttpClient UpdateServer = CreateUpdateServerClient();
    private static readonly Lazy<Uri?> BundledUpdateEndpoint = new(ReadBundledUpdateEndpoint);

    private sealed record ServerRelease(string? Version, string? Notes, ServerAsset? Core, ServerAsset? Agent,
        ServerAsset? Broker, ServerAsset? Installer);
    private sealed record ServerAsset(string? Name, string? Version, string? Sha256, long Size);
    private sealed record LocalUpdateSource(string? Endpoint);

    internal static Uri? ConfiguredUpdateEndpoint => RemoteLink.UpdateEndpoint ?? BundledUpdateEndpoint.Value;
    internal static Uri? OfficialDownloadEndpoint => BundledUpdateEndpoint.Value;

    private static HttpClient CreateUpdateServerClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SoulLink-Updater");
        return client;
    }

    private static Uri? ReadBundledUpdateEndpoint()
    {
        try
        {
            string path = Path.Combine(AppIdentity.ExeDir, "windows-update-source.json");
            using var source = File.OpenRead(path);
            if (source.Length is <= 0 or > 4096) return null;
            byte[] bytes = new byte[(int)source.Length];
            source.ReadExactly(bytes);
            return ParseBundledUpdateEndpoint(bytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static Uri? ParseBundledUpdateEndpoint(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        try
        {
            var source = JsonSerializer.Deserialize<LocalUpdateSource>(bytes, ServerJson);
            return source?.Endpoint is { Length: > 0 } endpoint ? RemoteLink.ParseEndpoint(endpoint) : null;
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { return null; }
    }

    internal static string ServerFeedPath(bool experimental)
        => experimental ? "/api/windows-update/experimental" : "/api/windows-update";

    private static async Task<Manifest?> FetchOptionalExperimentalReleaseAsync(Uri endpoint, CancellationToken ct)
    {
        try { return await FetchServerReleaseAsync(endpoint, experimental: true, ct).ConfigureAwait(false); }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException))
        {
            return null;
        }
    }

    // The caller's login deadline also cancels the HTTP body read. Interactive checks retain
    // their short timeout. An unavailable configured feed must surface to the login retry loop.
    internal static async Task<Manifest?> FetchLoginReleaseAsync(Uri? endpoint, bool experimental, CancellationToken ct)
    {
        if (endpoint == null) return await FetchLatestReleaseAsync(null, experimental, ct).ConfigureAwait(false);
        var stable = await FetchServerReleaseAsync(endpoint, false, ct, login: true).ConfigureAwait(false);
        if (!experimental) return SelectLatest(stable, null, false);
        Manifest? preview;
        try { preview = await FetchServerReleaseAsync(endpoint, true, ct).ConfigureAwait(false); }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            (error is HttpRequestException { StatusCode: HttpStatusCode.NotFound } or InvalidDataException ||
             (stable != null && IsNewer(stable) && LoginStartup.Transient(error))))
        {
            preview = null;
        }
        return SelectLatest(stable, preview, true);
    }

    private static async Task<Manifest?> FetchServerReleaseAsync(Uri endpoint, bool experimental, CancellationToken ct, bool login = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!login) timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, ServerFeedPath(experimental) + "/update.json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await UpdateServer.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength > MaximumManifestSize)
            throw new InvalidDataException("更新发布清单过大。");
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var bytes = new byte[MaximumManifestSize + 1];
        int size = await stream.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length, throwOnEndOfStream: false,
            timeout.Token).ConfigureAwait(false);
        if (size > MaximumManifestSize) throw new InvalidDataException("更新发布清单过大。");
        return ParseServerRelease(bytes.AsSpan(0, size), endpoint, experimental);
    }

    internal static Manifest ParseServerRelease(ReadOnlySpan<byte> bytes, Uri endpoint, bool experimental = false)
    {
        ServerRelease? release;
        try { release = JsonSerializer.Deserialize<ServerRelease>(bytes, ServerJson); }
        catch (JsonException) { throw new InvalidDataException("更新发布清单无效。"); }
        if (release?.Version is not { } version || !TryVersion(version, out var main) || experimental && main.Build == 0)
            throw new InvalidDataException("更新发布清单缺少有效版本。");

        var core = ReadServerAsset(release.Core, v => $"update-{v}.zip", main);
        var agent = ReadServerAsset(release.Agent, v => $"agent-{v}.zip");
        var broker = ReadServerAsset(release.Broker, v => $"broker-{v}.zip");
        _ = ReadServerAsset(release.Installer, v => $"SoulLink-{v}-win-x64.zip", main);
        return new Manifest
        {
            Version = version, Notes = release.Notes ?? "", Core = core, Agent = agent, Broker = broker,
            UpdateEndpoint = endpoint, UsesExperimentalFeed = experimental
        };
    }

    private static Asset ReadServerAsset(ServerAsset? asset, Func<string, string> fileName, Version? expected = null)
    {
        if (asset?.Version is not { } version || !TryVersion(version, out var parsed) ||
            (expected != null && parsed != expected) || asset.Name != fileName(version) ||
            asset.Size is <= 0 or > MaximumAssetSize || asset.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("更新发布清单缺少有效的组件校验信息。");
        return new Asset(asset.Name, parsed, hash, asset.Size);
    }
}
