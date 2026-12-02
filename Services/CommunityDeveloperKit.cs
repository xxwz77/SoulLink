using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class CommunityDeveloperKit
{
    private const string ReceiptFile = ".sdk-release.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);
    private sealed record Installation(string Directory, Version Version, CommunitySdkRelease Release, DateTime InstalledAt);

    internal static string Root => Path.Combine(AppIdentity.DataDir, "第三方模块开发");

    internal static string? InstalledDirectory() => InstalledDirectory(Root, DesktopPlugins.CommunityPublicKey);

    internal static string? InstalledDirectory(string root, string signingKey) => Installations(root, signingKey).FirstOrDefault()?.Directory;

    internal static async Task<string> DownloadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (RemoteLink.DesktopPluginSession == null) throw new InvalidOperationException("请先登录 SoulLink 再下载开发资料。");
        using var account = CancellationTokenSource.CreateLinkedTokenSource(ct, RemoteLink.DesktopPluginAccountLifetime);
        return await DownloadAsync(Root, DesktopPlugins.CommunityPublicKey, RemoteLink.OpenDesktopPluginAsync, account.Token)
            .ConfigureAwait(false);
    }

    internal static async Task<string> DownloadAsync(string root, string signingKey,
        Func<string, CancellationToken, Task<HttpResponseMessage>> open, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        await DownloadGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            byte[] catalog;
            using (var response = await open(CommunitySdkRelease.CatalogPath, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                catalog = await DesktopPlugins.ReadBoundedAsync(response, CommunitySdkRelease.MaxCatalogBytes, token).ConfigureAwait(false);
            }
            var release = ReadRelease(catalog, signingKey);
            token.ThrowIfCancellationRequested();
            var cached = Installations(root, signingKey).FirstOrDefault(item =>
                item.Release.Version == release.Version && item.Release.Sha256 == release.Sha256);
            token.ThrowIfCancellationRequested();
            if (cached != null) return cached.Directory;

            byte[] bytes;
            using (var response = await open(release.DownloadPath, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                bytes = await DesktopPlugins.ReadBoundedAsync(response, (int)release.Size, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (bytes.Length != release.Size ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(release.Sha256)))
                throw new InvalidDataException("开发资料安装包的大小或 SHA-256 校验失败。");

            using var stream = new MemoryStream(bytes, writable: false);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            VerifyEntries(zip, release.Version);
            token.ThrowIfCancellationRequested();
            return await InstallAsync(root, release.Version, zip, catalog, token).ConfigureAwait(false);
        }
        finally { DownloadGate.Release(); }
    }

    private static CommunitySdkRelease ReadRelease(ReadOnlySpan<byte> bytes, string signingKey)
    {
        CommunitySdkRelease? release;
        try { release = JsonSerializer.Deserialize<CommunitySdkRelease>(bytes, Json); }
        catch (JsonException ex) { throw new InvalidDataException("开发资料清单格式无效。", ex); }
        if (release == null || !release.IsValid()) throw new InvalidDataException("开发资料清单格式无效。");

        using var key = ECDsa.Create();
        byte[] publicKey = Convert.FromBase64String(signingKey);
        key.ImportSubjectPublicKeyInfo(publicKey, out int read);
        if (read != publicKey.Length || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
            !key.VerifyData(Encoding.UTF8.GetBytes(release.SignaturePayload()), Convert.FromBase64String(release.Signature),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("开发资料的发布签名验证失败。");
        return release;
    }

    private static void VerifyEntries(ZipArchive zip, string version)
    {
        var expected = new HashSet<string>(CommunitySdkRelease.PackageEntries(version), StringComparer.Ordinal);
        if (zip.Entries.Count != expected.Count)
            throw new InvalidDataException("开发资料安装包缺少所需文件或含有多余内容。");
        long remaining = CommunitySdkRelease.MaxExpandedBytes;
        foreach (var entry in zip.Entries)
        {
            int unixType = (entry.ExternalAttributes >> 16) & 0xf000;
            if (!expected.Remove(entry.FullName) || entry.Length <= 0 || entry.Length > remaining ||
                unixType is not (0 or 0x8000) ||
                (entry.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("开发资料安装包包含不安全或无效的文件。");
            remaining -= entry.Length;
        }
    }

    private static async Task<string> InstallAsync(string root, string version, ZipArchive zip, byte[] catalog, CancellationToken ct)
    {
        Directory.CreateDirectory(root);
        if (!PlainDirectory(root)) throw new IOException("开发资料下载目录不能是符号链接或目录联接。");
        string stage = Path.Combine(root, ".download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            byte[] buffer = new byte[16 * 1024];
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string path = Path.Combine(stage, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var source = entry.Open();
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    buffer.Length, FileOptions.Asynchronous);
                for (long remaining = entry.Length; remaining > 0;)
                {
                    int count = (int)Math.Min(remaining, buffer.Length);
                    await source.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    remaining -= count;
                }
                if (await source.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
                    throw new InvalidDataException("开发资料安装包的解压长度不符。");
            }
            await File.WriteAllBytesAsync(Path.Combine(stage, ReceiptFile), catalog, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!PlainDirectory(root) || !PlainDirectory(stage)) throw new IOException("开发资料目录在下载期间发生变化。");

            string destination = Path.Combine(root, version);
            if (Attributes(destination) != null)
                destination = Path.Combine(root, version + "-" + Guid.NewGuid().ToString("N"));
            Directory.Move(stage, destination);
            return destination;
        }
        finally
        {
            try
            {
                if (PlainDirectory(root) && PlainDirectory(stage)) Directory.Delete(stage, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static Installation[] Installations(string root, string signingKey)
    {
        string[] directories;
        try
        {
            if (!PlainDirectory(root)) return [];
            directories = Directory.GetDirectories(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }

        var installed = new List<Installation>();
        foreach (string directory in directories)
        {
            string name = Path.GetFileName(directory);
            string versionName = name.Split('-', 2)[0];
            if (!CommunityModulePackage.IsReleaseVersion(versionName, out var version)
                || name != versionName && !Guid.TryParseExact(name[(versionName.Length + 1)..], "N", out _)) continue;
            try
            {
                if (!PlainDirectory(directory)) continue;
                string receipt = Path.Combine(directory, ReceiptFile);
                if (!PlainFile(receipt)) continue;
                using var file = File.OpenRead(receipt);
                if (file.Length is <= 0 or > CommunitySdkRelease.MaxCatalogBytes) continue;
                byte[] bytes = new byte[(int)file.Length];
                file.ReadExactly(bytes);
                var release = ReadRelease(bytes, signingKey);
                if (release.Version != versionName || !CommunitySdkRelease.PackageEntries(versionName).All(path => Present(directory, path)))
                    continue;
                installed.Add(new(directory, version, release, File.GetCreationTimeUtc(receipt)));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException) { }
        }
        return installed.OrderByDescending(item => item.Version).ThenByDescending(item => item.InstalledAt)
            .ThenBy(item => item.Directory, StringComparer.Ordinal).ToArray();
    }

    private static bool Present(string directory, string relativePath)
    {
        string file = Path.GetFullPath(relativePath, directory);
        for (string? parent = Path.GetDirectoryName(file); parent != null && !string.Equals(parent, directory, StringComparison.OrdinalIgnoreCase);
             parent = Path.GetDirectoryName(parent))
            if (!PlainDirectory(parent)) return false;
        return PlainFile(file);
    }

    private static bool PlainDirectory(string path) => Attributes(path) is { } attributes
        && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static bool PlainFile(string path) => Attributes(path) is { } attributes
        && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }
}
