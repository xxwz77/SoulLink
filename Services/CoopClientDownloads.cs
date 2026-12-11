using System;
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
    private static readonly Uri Repository = new("https://github.com/xxwz77/SoulLink/releases/download/coop-client-v1.0.1/");
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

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

    internal static async Task SaveAsync(string destination, CancellationToken ct)
    {
        var manifest = await Http.GetByteArrayAsync(new Uri(Repository, "release.json"), ct).ConfigureAwait(false);
        if (manifest.Length > 4096 ||
            JsonSerializer.Deserialize<Release>(manifest, JsonSerializerOptions.Web) is not { } release ||
            !CommunityModulePackage.IsReleaseVersion(release.Version, out _) ||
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

        string staging = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var response = await Http.GetAsync(new Uri(Repository, FileName), HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            await using (var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            {
                byte[] buffer = new byte[65536];
                long remaining = release.Size;
                while (remaining > 0)
                {
                    int length = (int)Math.Min(remaining, buffer.Length);
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                    await file.WriteAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                    remaining -= length;
                }
                if (await stream.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
                    throw new InvalidDataException("下载文件超过签名声明大小。");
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
