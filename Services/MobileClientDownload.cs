using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// Both version checks and downloads use only the official public feed, without
// account tokens, configured relays, experimental feeds or redirects.
internal static class MobileClientDownload
{
    private const int MaxManifest = 512;
    private const long MaxPackage = 512L * 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static string DirectoryFor(bool ios) =>
        Path.Combine(AppIdentity.DataDir, "SoulLink客户端", ios ? "iOS" : "Android");

    internal sealed record Release(Uri Package, string FileName, string Version, string? Build, byte[] Sha256);

    private static Uri OfficialOrigin()
    {
        var origin = CloudUpdater.OfficialDownloadEndpoint;
        if (origin == null || origin.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("未找到官方下载地址，请使用完整安装包更新电脑端。");
        return origin;
    }

    internal static Task<Release> GetReleaseAsync(bool ios, CancellationToken ct) =>
        GetReleaseAsync(ios, Client, OfficialOrigin(), ct);

    internal static async Task<Release> GetReleaseAsync(bool ios, HttpClient client, Uri origin, CancellationToken ct)
    {
        var feed = new Uri(origin, ios ? "/api/ios-update/" : "/api/android-update/");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var manifest = await GetAsync(client, new Uri(feed, "update.txt"), MaxManifest, token).ConfigureAwait(false);
        using var text = await manifest.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] bytes = new byte[MaxManifest + 1];
        int n = await text.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
        string[] lines = Encoding.UTF8.GetString(bytes, 0, n).TrimStart('\uFEFF').TrimEnd('\r','\n')
            .Replace("\r\n", "\n").Split('\n');
        string pattern = ios ? @"\ASoulLink-(?<version>[0-9]+(?:\.[0-9]+){1,2})-(?<build>[1-9][0-9]*)-unsigned\.ipa\z"
                             : @"\ASoulLink-(?<version>[0-9]+\.[0-9]+\.[0-9]+)\.apk\z";
        if (n > MaxManifest || lines.Length != 2 || lines[0].Length > 96 ||
            Regex.Match(lines[0], pattern) is not { Success: true } match || !Regex.IsMatch(lines[1], @"\Asha256=[a-fA-F0-9]{64}\z"))
            throw new InvalidDataException("安装包清单无效，请稍后重试。");
        return new(new Uri(feed, lines[0]), lines[0], match.Groups["version"].Value,
            ios ? match.Groups["build"].Value : null, Convert.FromHexString(lines[1].AsSpan(7)));
    }

    internal static Task<string> DownloadAsync(bool ios, CancellationToken cancellationToken) =>
        DownloadAsync(ios, Client, OfficialOrigin(), DirectoryFor(ios), cancellationToken);

    internal static async Task<string> DownloadAsync(bool ios, HttpClient client, Uri origin, string folder, CancellationToken ct)
    {
        var release = await GetReleaseAsync(ios, client, origin, ct).ConfigureAwait(false);
        string path = Path.Combine(folder, release.FileName);
        byte[] expected = release.Sha256;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        Directory.CreateDirectory(folder);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("下载目录不可用。");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
        {
            using var saved = File.OpenRead(path);
            if (saved.Length is > 0 and <= MaxPackage &&
                (await SHA256.HashDataAsync(saved, token).ConfigureAwait(false)).AsSpan().SequenceEqual(expected))
            {
                CheckPackage(saved, ios);
                return path;
            }
        }

        using var response = await GetAsync(client, release.Package, MaxPackage, token).ConfigureAwait(false);
        using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        string stage = Path.Combine(folder, $".{Guid.NewGuid():N}.part");
        try
        {
            using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    if (file.Position + read > MaxPackage) throw new InvalidDataException("安装包过大。");
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
                if (!hash.GetHashAndReset().AsSpan().SequenceEqual(expected))
                    throw new InvalidDataException("安装包 SHA-256 校验失败，请重新下载。");
                CheckPackage(file, ios);
            }
            token.ThrowIfCancellationRequested();
            File.Move(stage, path, overwrite: true);
            return path;
        }
        finally
        {
            try { File.Delete(stage); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri uri, long limit, CancellationToken token)
    {
        var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.OK && !(response.Content.Headers.ContentLength > limit))
            return response;
        response.Dispose();
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
            throw new InvalidDataException(uri.AbsolutePath.EndsWith("/update.txt", StringComparison.Ordinal)
                ? "暂未发布安装包。" : "安装包已更新，请重新下载。");
        throw new HttpRequestException("无法下载客户端。", null, response.StatusCode);
    }

    private static void CheckPackage(Stream file, bool ios)
    {
        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (!ios && archive.GetEntry("AndroidManifest.xml") is { Length: > 0 }) return;
        if (ios)
            foreach (var entry in archive.Entries)
                if (entry.Length > 0 && Regex.IsMatch(entry.FullName, @"\APayload/[^/\\]+\.app/Info\.plist\z")) return;
        throw new InvalidDataException("安装包格式与所选平台不符。");
    }
}
