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

    // Read once per download. Both immutable URLs come from this signed version.
    internal sealed record Release(string Version, long Size, string Sha256, string Signature,
        int ReadmeSize, string ReadmeSha256, string ReadmeSignature);

    internal static async Task<Release> ReadReleaseAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var uri = new Uri(DirectoryFor("coop", "latest"), "release.json");
        using var stream = await Http.GetStreamAsync(uri, timeout.Token).ConfigureAwait(false);
        byte[] manifest = new byte[4097];
        int length = await stream.ReadAtLeastAsync(manifest, manifest.Length, false, timeout.Token).ConfigureAwait(false);
        return VerifyRelease(manifest.AsSpan(0, length));
    }

    internal static Release VerifyRelease(ReadOnlySpan<byte> manifest)
    {
        if (manifest.Length > 4096) throw new InvalidDataException("独立客户端发布记录过大。");
        Release? release;
        try
        {
            release = JsonSerializer.Deserialize<Release>(manifest,
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false });
        }
        catch (JsonException e) { throw new InvalidDataException("独立客户端发布记录格式无效。", e); }
        if (release == null || !System.Version.TryParse(release.Version, out var version) ||
            version.Build < 0 || version.Revision >= 0 || version.ToString(3) != release.Version ||
            release.Size is <= 0 or > 256 * 1024 * 1024 || release.Sha256 is not { Length: 64 } ||
            release.ReadmeSize is <= 0 or > 1024 * 1024 || release.ReadmeSha256 is not { Length: 64 })
            throw new InvalidDataException("独立客户端的发布记录无效。");

        using var publisher = ECDsa.Create();
        publisher.ImportSubjectPublicKeyInfo(Convert.FromBase64String(DesktopPlugins.OfficialPublicKey), out _);
        void Verify(string material, string? signature)
        {
            Span<byte> bytes = stackalloc byte[64];
            if (signature is not { Length: 88 } || !Convert.TryFromBase64String(signature, bytes, out int count) ||
                count != bytes.Length || !publisher.VerifyData(Encoding.UTF8.GetBytes(material), bytes,
                    HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new InvalidDataException("独立客户端或使用说明的发布签名无效。");
        }
        Verify(string.Join('\n', "coop-client-v1", FileName, release.Version,
            release.Size.ToString(CultureInfo.InvariantCulture), release.Sha256), release.Signature);
        Verify(string.Join('\n', "coop-client-guide-v1", ReadmeName, release.Version, release.Sha256,
            release.ReadmeSize.ToString(CultureInfo.InvariantCulture), release.ReadmeSha256), release.ReadmeSignature);
        return release;
    }

    internal static async Task SaveAsync(string destination, Release release, CancellationToken ct,
        IProgress<Transfer>? progress = null)
    {
        var repository = DirectoryFor("coop", release.Version);
        var guide = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, ReadmeName);
        if (string.Equals(Path.GetFullPath(destination), guide, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("程序与说明不能保存到同一个文件。");
        var suffix = "." + Guid.NewGuid().ToString("N") + ".tmp";
        var exeTemp = destination + suffix;
        var guideTemp = guide + suffix;
        try
        {
            await FetchAsync(new Uri(repository, ReadmeName), guideTemp, release.ReadmeSize,
                release.ReadmeSha256, ct, null).ConfigureAwait(false);
            await FetchAsync(new Uri(repository, FileName), exeTemp, release.Size,
                release.Sha256, ct, progress).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(exeTemp, destination, overwrite: true);
            try { File.Move(guideTemp, guide, overwrite: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { throw new GuideSaveException(e); }
        }
        finally
        {
            if (File.Exists(guideTemp)) File.Delete(guideTemp);
            if (File.Exists(exeTemp)) File.Delete(exeTemp);
        }
    }

    internal sealed class GuideSaveException(Exception cause) : IOException("EXE 已保存，使用说明写入失败。", cause);

    private static async Task FetchAsync(Uri uri, string path, long size, string sha256,
        CancellationToken ct, IProgress<Transfer>? progress)
    {
        progress?.Report(new(Phase.Connecting, 0, size));
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = TimeSpan.FromSeconds(45);
        idle.CancelAfter(timeout);
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != size)
            throw new InvalidDataException("下载大小与签名记录不符。");
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true);
        await using var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        await CopyAsync(stream, file, size, idle, timeout, progress).ConfigureAwait(false);
        idle.CancelAfter(Timeout.InfiniteTimeSpan);
        progress?.Report(new(Phase.Verifying, size, size));
        file.Position = 0;
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)) != sha256)
            throw new InvalidDataException("下载文件的 SHA-256 校验失败。");
    }
}
