using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class BgiOnlineSources
{
    internal const int MaxManualSourceLength = 2048;
    private const string PackagePrefix = "BetterGI_v";
    private static readonly HttpClient ManualDownloads = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static bool TryNormalizeManualSource(string? value, bool requirePublic, out string address)
    {
        address = "";
        string text = value?.Trim() ?? "";
        if (text.Length == 0) return true;
        if (text.Length > MaxManualSourceLength || !Uri.TryCreate(text, UriKind.Absolute, out var url)
            || !url.IsWellFormedOriginalString() || !IsHttp(url)
            || url.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || (url.Query.Length > 0 && !IsManualArchive(url) && !IsManualManifest(url))
            || (requirePublic && !IsPublicManualUrl(url)) || url.AbsoluteUri.Length > MaxManualSourceLength)
            return false;
        address = url.AbsoluteUri;
        return true;
    }

    private static bool IsPublicManualUrl(Uri url)
    {
        if (!IsHttp(url) || url.Scheme != Uri.UriSchemeHttps) return false;
        string host = url.IdnHost.TrimEnd('.');
        return IPAddress.TryParse(host, out var ip) ? IsPublicMirrorAddress(ip)
            : url.HostNameType == UriHostNameType.Dns && host.Contains('.')
                && !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                && !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
                && !host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsManualArchive(Uri url) => url.AbsolutePath.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);
    private static bool IsManualManifest(Uri url) => url.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private static async Task<Package> CheckManualSourceAsync(string address, bool requirePublic, CancellationToken ct)
    {
        if (!TryNormalizeManualSource(address, requirePublic, out string normalized) || normalized.Length == 0)
            throw new InvalidOperationException(requirePublic ? "请填写公网 HTTPS 手动更新源地址。" : "请填写有效的手动更新源地址。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var url = new Uri(normalized);
        var policy = requirePublic ? ManualSourcePolicy.Public : ManualSourcePolicy.Desktop;
        if (IsManualArchive(url))
            return await InspectManualArchiveAsync(url, policy, token).ConfigureAwait(false);

        var endpoint = IsManualManifest(url) ? url : new Uri(url.AbsoluteUri.TrimEnd('/') + "/bgi-update/latest.json");
        using var response = await OpenAsync(endpoint, token, manualPolicy: policy).ConfigureAwait(false);
        await response.Content.LoadIntoBufferAsync(128 * 1024, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("手动更新源未提供有效的版本清单。");
        var package = ParseCoordinator(json.RootElement, response.RequestMessage?.RequestUri ?? endpoint);
        return package with { ManualPolicy = requirePublic || !SameOrigin(endpoint, package.Url) ? ManualSourcePolicy.Public : policy };
    }

    private static async Task<Package> InspectManualArchiveAsync(Uri url, ManualSourcePolicy policy, CancellationToken token)
    {
        using var response = await OpenAsync(url, token, probe: true, manualPolicy: policy).ConfigureAwait(false);
        long? size = response.StatusCode switch
        {
            HttpStatusCode.PartialContent when response.Content.Headers.ContentRange is { From: 0, To: >= 5, Length: >= 32 } range => range.Length,
            HttpStatusCode.OK => response.Content.Headers.ContentLength,
            _ => throw new InvalidDataException("手动更新源没有返回可读取的 7z 安装包。")
        };
        if (size is < 32) throw new InvalidDataException("手动更新源的 7z 安装包不完整。");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await CheckSignatureAsync(stream, token).ConfigureAwait(false);

        string file = Uri.UnescapeDataString(url.AbsolutePath[(url.AbsolutePath.LastIndexOf('/') + 1)..]);
        string version = file.StartsWith(PackagePrefix, StringComparison.OrdinalIgnoreCase) ? file[PackagePrefix.Length..^3] : "";
        return VersionPattern.IsMatch(version)
            ? new Package(version, PackagePrefix + version + ".7z", url, size, null, StrongTag(response), ManualPolicy: policy)
            : new Package("手动安装包", "BetterGI-manual.7z", url, size, null, StrongTag(response), ManualPolicy: policy);
    }

    private static System.Net.Http.Headers.EntityTagHeaderValue? StrongTag(HttpResponseMessage response)
        => response.Headers.ETag is { IsWeak: false } tag ? tag : null;
}
