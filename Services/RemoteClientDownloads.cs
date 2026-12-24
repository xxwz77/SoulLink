using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using static SoulLink.Services.StandaloneDownload;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class RemoteClientDownloads
{
    internal const string FileName = "SoulLink.RemoteClient.exe";
    private const string ManifestName = "release.json";
    private const int MaxManifestBytes = 4 * 1024;
    private const long MaxExecutableBytes = 256 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false };
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);

    private sealed record Release(string Version, long Size, string Sha256, string Signature, string? ReleaseNotes)
    {
        internal string SignaturePayload => ReleaseNotes == null
            ? string.Join('\n', "remote-client-v1", FileName, Version, Size.ToString(CultureInfo.InvariantCulture), Sha256)
            : string.Join('\n', "remote-client-v2", FileName, Version, Size.ToString(CultureInfo.InvariantCulture), Sha256, ReleaseNotes);
    }

    internal sealed record Downloaded(string Directory, Version Version, string Sha256)
    {
        internal string? Notes { get; init; }
    }

    internal static string Root => Path.Combine(AppIdentity.DataDir, "独立远控客户端");

    internal static Downloaded? FindDownloaded() => FindDownloaded(Root, DesktopPlugins.OfficialPublicKey);

    internal static async Task<(string Version, string? Notes)> ReadReleaseAsync(CancellationToken ct)
    {
        var (release, _) = await ReadLatestAsync(DesktopPlugins.OfficialPublicKey, ct).ConfigureAwait(false);
        return (release.Version, release.ReleaseNotes);
    }

    private static async Task<(Release Release, byte[] Manifest)> ReadLatestAsync(string signingKey, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var uri = new Uri(DirectoryFor("remote", "latest"), ManifestName);
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new HttpRequestException("无法获取远控客户端发布记录。", null, response.StatusCode);
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        byte[] buffer = new byte[MaxManifestBytes + 1];
        int length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token).ConfigureAwait(false);
        byte[] manifest = buffer[..length];
        return (VerifyRelease(manifest, signingKey), manifest);
    }

    internal static Task<Downloaded> DownloadAsync(CancellationToken ct, IProgress<Transfer>? progress = null)
        => DownloadAsync(null, Root, DesktopPlugins.OfficialPublicKey, ct, allowPublicDownload: true, progress: progress);

    internal static Task VerifyDownloadedAsync(Downloaded download, CancellationToken ct) =>
        VerifyDownloadedAsync(download, DesktopPlugins.OfficialPublicKey, ct);

    internal static Downloaded? FindDownloaded(string root, string signingKey)
    {
        try
        {
            if (!IsDirectory(root)) return null;
            return Directory.EnumerateDirectories(root)
                .Select(directory => ReadDownload(directory, signingKey))
                .OfType<Downloaded>()
                .OrderByDescending(item => item.Version)
                .ThenByDescending(item => File.GetCreationTimeUtc(Path.Combine(item.Directory, ManifestName)))
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static Downloaded? ReadDownload(string directory, string signingKey)
    {
        string name = Path.GetFileName(directory);
        var parts = name.Split('-', 2);
        if (!CommunityModulePackage.IsReleaseVersion(parts[0], out var version) ||
            parts.Length > 1 && !Guid.TryParseExact(parts[1], "N", out _)) return null;
        try
        {
            var release = ReadRelease(directory, signingKey, out _);
            string file = Path.Combine(directory, FileName);
            if (release.Version != parts[0] || !IsFile(file) || new FileInfo(file).Length != release.Size) return null;
            return new Downloaded(directory, version, release.Sha256);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException) { return null; }
    }

    internal static async Task VerifyDownloadedAsync(Downloaded download, string signingKey, CancellationToken ct)
    {
        var release = ReadRelease(download.Directory, signingKey, out _);
        if (release.Version != download.Version.ToString(3) || release.Sha256 != download.Sha256)
            throw new InvalidDataException("已下载程序的版本记录无效。");
        using var executable = OpenExecutable(download.Directory, release);
        await VerifyExecutableAsync(executable, release, ct).ConfigureAwait(false);
    }

    internal static async Task<Downloaded> DownloadAsync(string? repository, string root, string signingKey,
        CancellationToken ct, bool allowPublicDownload = false, IProgress<Transfer>? progress = null)
    {
        await DownloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Resolve latest once per download. Only the signed version selects the executable URL.
            byte[] manifest;
            Release release;
            if (repository == null)
                (release, manifest) = await ReadLatestAsync(signingKey, ct).ConfigureAwait(false);
            else
                release = ReadRelease(repository, signingKey, out manifest);
            string destination = Path.Combine(root, release.Version);
            if (FindDownloaded(root, signingKey) is { } existing &&
                existing.Version.ToString(3) == release.Version && existing.Sha256 == release.Sha256)
            {
                try
                {
                    using var current = OpenExecutable(existing.Directory, release);
                    await VerifyExecutableAsync(current, release, ct).ConfigureAwait(false);
                    return existing with { Notes = release.ReleaseNotes };
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException) { /* Keep the previous directory. */ }
            }

            Directory.CreateDirectory(root);
            if (!IsDirectory(root)) throw new IOException("下载目录不可用。");
            string stage = Path.Combine(root, ".download-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                using (var executable = new FileStream(Path.Combine(stage, FileName), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    if (repository == null || (allowPublicDownload && Attributes(Path.Combine(repository, FileName)) == null))
                        await DownloadPublicExecutableAsync(executable, release, ct, progress).ConfigureAwait(false);
                    else
                    {
                        using var source = OpenExecutable(repository, release);
                        await source.CopyToAsync(executable, ct).ConfigureAwait(false);
                    }
                    executable.Position = 0;
                    await VerifyExecutableAsync(executable, release, ct).ConfigureAwait(false);
                }
                await File.WriteAllBytesAsync(Path.Combine(stage, ManifestName), manifest, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!IsDirectory(root) || !IsDirectory(stage)) throw new IOException("下载目录在保存期间发生变化。");
                if (Attributes(destination) != null) destination += "-" + Guid.NewGuid().ToString("N");
                Directory.Move(stage, destination);
                return new Downloaded(destination, Version.Parse(release.Version), release.Sha256) { Notes = release.ReleaseNotes };
            }
            finally
            {
                try
                {
                    if (IsDirectory(root) && IsDirectory(stage))
                    {
                        File.Delete(Path.Combine(stage, FileName));
                        File.Delete(Path.Combine(stage, ManifestName));
                        Directory.Delete(stage);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        finally { DownloadGate.Release(); }
    }

    private static async Task DownloadPublicExecutableAsync(Stream destination, Release release,
        CancellationToken ct, IProgress<Transfer>? progress)
    {
        var uri = new Uri(DirectoryFor("remote", release.Version), FileName);
        progress?.Report(new(Phase.Connecting, 0, release.Size));
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = TimeSpan.FromSeconds(45);
        idle.CancelAfter(timeout);
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length && length != release.Size)
            throw new InvalidDataException("远控客户端文件大小与签名记录不一致。");
        using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        await CopyAsync(source, destination, release.Size, idle, timeout, progress).ConfigureAwait(false);
        progress?.Report(new(Phase.Verifying, release.Size, release.Size));
    }

    private static Release ReadRelease(string directory, string signingKey, out byte[] manifest)
    {
        string path = Path.Combine(directory, ManifestName);
        if (!IsDirectory(directory) || !IsFile(path)) throw new IOException("未找到远控客户端的签名发布记录。");
        using (var file = File.OpenRead(path))
        {
            if (file.Length is <= 0 or > MaxManifestBytes) throw new InvalidDataException("远控客户端发布记录的大小无效。");
            manifest = new byte[(int)file.Length];
            file.ReadExactly(manifest);
        }
        return VerifyRelease(manifest, signingKey);
    }

    private static Release VerifyRelease(byte[] manifest, string signingKey)
    {
        if (manifest.Length is <= 0 or > MaxManifestBytes)
            throw new InvalidDataException("远控客户端发布记录的大小无效。");
        Release? release;
        try { release = JsonSerializer.Deserialize<Release>(manifest, Json); }
        catch (JsonException ex) { throw new InvalidDataException("远控客户端发布记录格式无效。", ex); }
        if (release == null || !CommunityModulePackage.IsReleaseVersion(release.Version, out _) ||
            release.Size is <= 0 or > MaxExecutableBytes || release.Sha256 is not { Length: 64 } ||
            release.Sha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            release.Signature is not { Length: 88 } ||
            release.ReleaseNotes is { } notes &&
            (string.IsNullOrWhiteSpace(notes) || notes.Length > 1200 || notes.Any(c => char.IsControl(c) && c != '\n')))
            throw new InvalidDataException("远控客户端发布记录格式无效。");
        Span<byte> signature = stackalloc byte[64];
        using var key = ECDsa.Create();
        var publicKey = Convert.FromBase64String(signingKey);
        key.ImportSubjectPublicKeyInfo(publicKey, out var keyBytes);
        if (keyBytes != publicKey.Length || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
            !Convert.TryFromBase64String(release.Signature, signature, out int signatureBytes) ||
            signatureBytes != signature.Length || release.Signature != Convert.ToBase64String(signature) ||
            !key.VerifyData(Encoding.UTF8.GetBytes(release.SignaturePayload), signature,
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("远控客户端发布签名验证失败。");
        return release;
    }

    private static FileStream OpenExecutable(string directory, Release release)
    {
        string path = Path.Combine(directory, FileName);
        if (!IsFile(path)) throw new IOException("未找到远控客户端下载文件。");
        var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (source.Length == release.Size) return source;
        source.Dispose();
        throw new InvalidDataException("远控客户端文件大小与签名记录不一致。");
    }

    private static async Task VerifyExecutableAsync(Stream source, Release release, CancellationToken ct)
    {
        if (!CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(source, ct).ConfigureAwait(false),
                Convert.FromHexString(release.Sha256)))
            throw new InvalidDataException("远控客户端的 SHA-256 校验失败。");
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static bool IsDirectory(string path) => Attributes(path) is { } attributes &&
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static bool IsFile(string path) => Attributes(path) is { } attributes &&
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
}
