using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoulLink.Services;

internal static class CommunityDeveloperKitCheck
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<int> RunAsync()
    {
        var data = Directory.CreateTempSubdirectory("SoulLink-DeveloperKit-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", data.FullName);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var wrongSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string key = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
        string root = CommunityDeveloperKit.Root;
        try
        {
            Require(root == Path.Combine(data.FullName, "第三方模块开发") &&
                CommunityDeveloperKit.InstalledDirectory() == null && !Directory.Exists(root),
                "首次读取为只读，不创建 SDK 目录");

            const string originalVersion = "1.2.3";
            const string newVersion = "1.10.0";
            byte[] package = Archive(originalVersion);
            var signed = Sign(signer, originalVersion, package);
            var requests = new List<string>();
            HttpStatusCode status = HttpStatusCode.OK;
            CancellationTokenSource cancelPackage = null;

            Task<HttpResponseMessage> Open(string path, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                requests.Add(path);
                if (path == CommunitySdkRelease.CatalogPath)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(signed, Json))
                    });
                if (path != CommunitySdkRelease.PackagePath(signed.Version))
                    throw new InvalidOperationException("请求了未约定的开发资料路径");
                cancelPackage?.Cancel();
                return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(package) });
            }

            Task<string> Download(CancellationToken ct = default) => CommunityDeveloperKit.DownloadAsync(root, key, Open, ct);
            string OpenOffline() => CommunityDeveloperKit.InstalledDirectory(root, key);

            string original = await Download();
            Require(requests.SequenceEqual([CommunitySdkRelease.CatalogPath, CommunitySdkRelease.PackagePath(originalVersion)])
                && original == Path.Combine(root, originalVersion)
                && CommunitySdkRelease.PackageEntries(originalVersion).All(entry => File.Exists(Path.Combine(original, entry))),
                "显式获取从独立清单下载，完整发布教程、示例、软件包和工具");
            requests.Clear();
            Require(OpenOffline() == original && requests.Count == 0 && CommunityDeveloperKit.InstalledDirectory() == null,
                "离线读取可用本地版，并且只接受指定签名信任体系");

            string readme = Path.Combine(original, "README.md");
            File.WriteAllText(readme, "用户补充的开发笔记");
            signed = Sign(signer, originalVersion, package);
            Require(await Download() == original && requests.SequenceEqual([CommunitySdkRelease.CatalogPath])
                && File.ReadAllText(readme) == "用户补充的开发笔记", "重复获取复用同一版本并保留用户修改");

            package = Archive(newVersion);
            signed = Sign(wrongSigner, newVersion, package);
            requests.Clear();
            await RejectAsync<InvalidDataException>(async () => await Download());
            Require(OpenOffline() == original && requests.SequenceEqual([CommunitySdkRelease.CatalogPath]), "无效签名不会发起安装包请求");

            signed = Sign(signer, newVersion, package);
            status = HttpStatusCode.ServiceUnavailable;
            await RejectAsync<HttpRequestException>(async () => await Download());
            status = HttpStatusCode.OK;
            Require(OpenOffline() == original && Directory.GetDirectories(root).SequenceEqual([original]), "下载失败保留旧版本和目录状态");

            package[^1] ^= 1;
            await RejectAsync<InvalidDataException>(async () => await Download());
            Require(OpenOffline() == original, "拒绝大小相同但 SHA-256 不匹配的安装包");
            package = Archive(newVersion, invalidEntry: true);
            signed = Sign(signer, newVersion, package);
            await RejectAsync<InvalidDataException>(async () => await Download());
            Require(OpenOffline() == original && Directory.GetDirectories(root).SequenceEqual([original]),
                "拒绝签名正确但包含越界路径的 ZIP，文件树未被污染");

            package = Archive(newVersion);
            signed = Sign(signer, newVersion, package);
            using (var cancel = new CancellationTokenSource())
            {
                cancelPackage = cancel;
                await RejectAsync<OperationCanceledException>(async () => await Download(cancel.Token));
                cancelPackage = null;
            }
            Require(OpenOffline() == original && Directory.GetDirectories(root).SequenceEqual([original]), "取消下载保持已有内容");

            string occupied = Directory.CreateDirectory(Path.Combine(root, newVersion)).FullName;
            string userNotes = Path.Combine(occupied, "自己的例子.cs");
            File.WriteAllText(userNotes, "保持原样");
            string newer = await Download();
            Require(newer != occupied && OpenOffline() == newer && File.Exists(userNotes) && File.Exists(readme),
                "重试原子发布新版，同名文件夹和旧版用户文件均保留");

            File.WriteAllText(Path.Combine(newer, ".sdk-release.json"), "{}");
            Require(OpenOffline() == original, "本地新版凭据损坏时离线回退到有效旧版");
            string recovered = await Download();
            Require(recovered != newer && recovered != occupied && OpenOffline() == recovered
                && Directory.Exists(newer) && Directory.Exists(original) && File.Exists(userNotes),
                "重新下载恢复损坏的版本，同时保留原目录");
            return 0;
        }
        finally { data.Delete(recursive: true); }
    }

    private static byte[] Archive(string version, bool invalidEntry = false)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            string[] entries = CommunitySdkRelease.PackageEntries(version);
            if (invalidEntry) entries[^1] = "../tools/SoulLink.ModuleSdk.dll";
            foreach (string name in entries)
            {
                using var file = new StreamWriter(zip.CreateEntry(name).Open());
                file.Write("SDK 测试内容 " + name);
            }
        }
        return bytes.ToArray();
    }

    private static CommunitySdkRelease Sign(ECDsa key, string version, byte[] bytes)
    {
        var release = new CommunitySdkRelease(version, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            CommunitySdkRelease.PackagePath(version), "");
        byte[] signature = key.SignData(Encoding.UTF8.GetBytes(release.SignaturePayload()), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return release with { Signature = Convert.ToBase64String(signature) };
    }

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("坏的 SDK 下载被接受");
    }

    private static void Require(bool value, string description)
    {
        if (!value) throw new InvalidOperationException(description);
        Console.WriteLine("OK " + description);
    }
}
