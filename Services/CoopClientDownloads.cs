using System;
using static SoulLink.Services.StandaloneDownload;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class CoopClientDownloads
{
    internal const string FileName = "SoulLink.CoopClient.exe";
    internal const string ReadmeName = "SoulLink.CoopClient.README.md";
    internal const string Version = "1.1.0";
    private static Uri Repository => DirectoryFor("coop", Version);

    private sealed record Release(string Version, long Size, string Sha256, string Signature);

    internal static async Task SaveReadmeAsync(string directory)
    {
        using var resource = typeof(CoopClientDownloads).Assembly.GetManifestResourceStream("SoulLink.CoopClient.README.md")
            ?? throw new InvalidDataException("无法读取独立客户端说明。");
        string destination = Path.Combine(directory, ReadmeName);
        string staging = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                await resource.CopyToAsync(file).ConfigureAwait(false);
            File.Move(staging, destination, overwrite: true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    internal static async Task<string> GetVersionAsync(CancellationToken ct) =>
        (await ReadReleaseAsync(ct).ConfigureAwait(false)).Version;

    private static async Task<Release> ReadReleaseAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var stream = await Http.GetStreamAsync(new Uri(Repository, "release.json"), timeout.Token).ConfigureAwait(false);
        byte[] manifest = new byte[4097];
        int length = await stream.ReadAtLeastAsync(manifest, manifest.Length, false, timeout.Token).ConfigureAwait(false);
        if (length == manifest.Length ||
            JsonSerializer.Deserialize<Release>(manifest.AsSpan(0, length), JsonSerializerOptions.Web) is not { } release ||
            release.Version != Version ||
            release.Size is <= 0 or > 256 * 1024 * 1024 || release.Sha256 is not { Length: 64 } ||
            release.Signature is not { Length: 88 })
            throw new InvalidDataException("独立客户端的发布记录无效。");
        string expected = string.Join('\n', "coop-client-v1", FileName, release.Version,
            release.Size.ToString(CultureInfo.InvariantCulture), release.Sha256);
        using var publisher = ECDsa.Create();
        publisher.ImportSubjectPublicKeyInfo(Convert.FromBase64String(DesktopPlugins.OfficialPublicKey), out _);
        if (!publisher.VerifyData(Encoding.UTF8.GetBytes(expected), Convert.FromBase64String(release.Signature),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("独立客户端的发布签名无效。");
        return release;
    }

    internal static async Task SaveAsync(string destination, CancellationToken ct, IProgress<Transfer>? progress = null)
    {
        var release = await ReadReleaseAsync(ct).ConfigureAwait(false);
        progress?.Report(new(Phase.Connecting, 0, release.Size));
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = TimeSpan.FromSeconds(45);
        idle.CancelAfter(timeout);
        string staging = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var response = await Http.GetAsync(new Uri(Repository, FileName), HttpCompletionOption.ResponseHeadersRead, idle.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != release.Size)
                throw new InvalidDataException("下载大小与签名记录不符。");
            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            await using (var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false))
            {
                await CopyAsync(stream, file, release.Size, idle, timeout, progress).ConfigureAwait(false);
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                progress?.Report(new(Phase.Verifying, release.Size, release.Size));
                file.Position = 0;
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)) != release.Sha256)
                    throw new InvalidDataException("下载文件的 SHA-256 校验失败。");
            }
            ct.ThrowIfCancellationRequested();
            File.Move(staging, destination, overwrite: true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}
