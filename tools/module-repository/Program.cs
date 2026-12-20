using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoulLink.ModuleSdk;
using SoulLink.Services;

internal static partial class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["author-key", var privateKey, var publicKey]:
                    CreateKey(privateKey, publicKey);
                    break;
                case ["pack", var directory, var package, var authorKey]:
                    Pack(directory, package, authorKey);
                    break;
                case ["pack-soullink-rdp", var directory, var package, var authorKey]:
                    Pack(directory, package, authorKey, officialId: "soullink-rdp");
                    break;
                case ["pack-game-archive", var directory, var package, var authorKey]:
                    Pack(directory, package, authorKey, officialId: "game-archive");
                    break;
                case ["pack-bgi-task-edit", var directory, var package, var authorKey]:
                    Pack(directory, package, authorKey, officialId: "bgi-task-edit");
                    break;
                case ["pack-bgi-anomaly", var directory, var package, var authorKey]:
                    Pack(directory, package, authorKey, officialId: "bgi-anomaly");
                    break;
                case ["pack-game-automation", var directory, var package, var authorKey]:
                    Pack(directory, package, authorKey, officialId: "game-automation");
                    break;
                case ["pack-executor", var id, var directory, var package, var authorKey]
                    when id is "game-automation" or "executor-maps" or "gathering" or "coop-pots" or "coop-dogfood":
                    Pack(directory, package, authorKey, officialId: id, executor: true);
                    break;
                case ["pack-coop-dogfood", var directory, var package, var authorKey]:
                    Pack(directory, package, authorKey, officialId: "coop-dogfood");
                    break;
                case ["pack-nexus-bgi-holder", var directory, var package, var authorKey]:
                    Pack(directory, package, authorKey, officialId: "nexus-bgi-holder");
                    break;
                case ["inspect", var package]:
                    Inspect(package);
                    break;
                default:
                    Console.Error.WriteLine("""
                        author-key <private-key.pem> <public-key.spki-base64>
                        pack <module-output-directory> <package.zip> <author-private-key.pem>
                        pack-soullink-rdp <module-output-directory> <package.zip> <author-private-key.pem>
                        pack-game-archive <module-output-directory> <package.zip> <author-private-key.pem>
                        pack-bgi-task-edit <module-output-directory> <package.zip> <author-private-key.pem>
                        pack-bgi-anomaly <module-output-directory> <package.zip> <author-private-key.pem>
                        pack-game-automation <module-output-directory> <package.zip> <author-private-key.pem>
                        pack-executor <module-id> <module-output-directory> <package.zip> <author-private-key.pem>
                        pack-coop-dogfood <module-output-directory> <package.zip> <author-private-key.pem>
                        pack-nexus-bgi-holder <module-output-directory> <package.zip> <author-private-key.pem>
                        inspect <package.zip>
                        """);
                    return 2;
            }
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidDataException or InvalidOperationException or CryptographicException or JsonException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static void Pack(string directory, string package, string keyPath, string? officialId = null, bool executor = false)
    {
        string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string output = Path.GetFullPath(package);
        if (!IsOutsideDirectory(source, output) || !IsOutsideDirectory(source, Path.GetFullPath(keyPath)))
            throw new InvalidDataException("Keep the package and the author's private key outside the module output directory.");
        EnsureDirectory(source, create: false);
        using var signer = OpenSigner(keyPath);
        bool worker = officialId == "game-automation";
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entries = new List<CommunityModulePackage.SignedEntry>();
            long expandedSize = 0;
            foreach (var file in EnumerateModuleFiles(new(source)))
            {
                string name = Path.GetRelativePath(source, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (name is "SoulLink.ModuleSdk.dll" or "SoulLink.ModuleSdk.pdb") continue;
                if (!ModulePackageManifest.IsSafeRelativePath(name) || entries.Count >= CommunityModulePackage.EntryLimit - 1 ||
                    string.Equals(name, CommunityModulePackage.AuthorProofEntry, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The package contains too many files or an invalid file name.");
                using var input = file.OpenRead();
                long length = input.Length;
                expandedSize += length;
                if (expandedSize > (worker ? CommunityModulePackage.WorkerExpandedLimit : CommunityModulePackage.ExpandedLimit))
                    throw new InvalidDataException("The expanded package exceeds the size limit.");
                using var entry = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
                entries.Add(new(name, length, CopyAndHash(input, entry, length)));
            }
            byte[] proof = JsonSerializer.SerializeToUtf8Bytes(new
            {
                publicKey = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()),
                signature = Convert.ToBase64String(signer.SignData(CommunityModulePackage.AuthorMessage(entries),
                    HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            }, Json);
            using var signatureEntry = archive.CreateEntry(CommunityModulePackage.AuthorProofEntry).Open();
            signatureEntry.Write(proof);
        }
        byte[] bytes = buffer.ToArray();
        if (officialId != null)
        {
            if (bytes.Length > (worker ? CommunityModulePackage.WorkerPackageLimit : CommunityModulePackage.PackageLimit))
                throw new InvalidDataException($"The {officialId} package exceeds the size limit.");
            using var module = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            if (module.GetEntry("plugin.dll") is not { Length: > 0 } ||
                (worker ? !CommunityModulePackage.ValidWorkerArchive(module) : module.Entries.Any(entry => entry.FullName != "plugin.dll" &&
                    entry.FullName != CommunityModulePackage.AuthorProofEntry &&
                    !(officialId == "soullink-rdp" && entry.FullName.StartsWith("rdp-native-deferred-reviewed/", StringComparison.Ordinal)))))
                throw new InvalidDataException($"The {officialId} staging directory contains unexpected files.");
            var proof = module.GetEntry(CommunityModulePackage.AuthorProofEntry)!;
            var identity = CommunityModulePackage.VerifyAuthor(module, proof, "SoulLink");
            if (executor || officialId is "bgi-task-edit" or "game-archive" or "bgi-anomaly" or "game-automation" or "coop-dogfood" or "nexus-bgi-holder")
            {
                // Emit review input only. Repository signing and author binding are separate from author packaging.
                using var stream = module.GetEntry("plugin.dll")!.Open();
                using var dll = new MemoryStream();
                stream.CopyTo(dll);
                dll.Position = 0;
                using var pe = new PEReader(dll);
                var metadata = pe.GetMetadataReader();
                var assembly = metadata.GetAssemblyDefinition();
                var (expected, title, minimum, overview) = officialId switch
                {
                    "game-archive" => ("GameArchive", "游戏档案", "7.11.5", "按会话与 UID 导入并管理 GOOD、UIGF、库存变化和养成计划。在背包管理切换档案。"),
                    "bgi-anomaly" => ("BgiAnomaly", "异常识别", "7.2.3", "在「模块仓库 → BGI功能拓展 → 异常识别」单次分析游戏截图、查看建议或执行已保存的规则。轻量化BGI执行器长时间无法恢复时可按需调用。"),
                    "executor-maps" => ("ExecutorMaps", "地图资源", "7.6.0", "在侧栏「地图资源」选择会话，从绑定的本机 BetterGI 复制地图和传送点。相同地图只保存一份。"),
                    "coop-pots" => ("CoopPots", "联机罐子", "7.6.0", "在侧栏「联机罐子」配置角色和路线，选择单人调试或本机四人联机。执行时需要执行器和地图资源。"),
                    "gathering" => ("Gathering", "CD采集", "7.6.0", "在侧栏「CD采集」按会话导入 BetterGI 路线，设置冷却时间，运行到期任务。执行时需要执行器和地图资源。"),
                    "game-automation" when executor => ("GameAutomation", "执行器", "7.6.0", "提供游戏采集和路线导航。在 CD采集、联机罐子或联机狗粮中启动任务。请同时安装地图资源。"),
                    "coop-dogfood" when executor => ("CoopDogfood", "联机狗粮", "7.6.0", "在联机大厅的「SoulLink-联机狗粮」配置占位，并在「占位调试」按原文件验证。轻量任务需要执行器和地图资源，盗罐匹配另需联机罐子。"),
                    "game-automation" => ("GameAutomation", "轻量化BGI执行器", "7.2.3", "提供原神窗口采集、内置脚本、路线和识图资源。安装并启用后，在「联机大厅 → SoulLink-联机狗粮 → 角色与配置组」选择小号占位方式，可在「占位调试」验证路线，或在「联机盗罐」上线匹配。"),
                    "coop-dogfood" => ("CoopDogfood", "SoulLink-联机狗粮", "7.2.4", "在「联机大厅 → SoulLink-联机狗粮 → 角色与配置组」选择小号占位方式。在「占位调试」试跑，在「日志」筛选轻量执行器。无 BGI 配置组的独立小号需要主程序 7.2.8 及执行器 1.0.17。在「联机盗罐 → 角色配置」按会话设置原神位置、队伍、角色和路线，返回首页手动上线。支持公共厅、私人房和固定车队。保存后可在自动化中添加「联机罐子上线」。"),
                    "nexus-bgi-holder" => ("NexusBgiHolder", "茶包小号启动器", "7.7.0", "启用后，从左侧栏「茶包小号启动器」配对房间并绑定本机子账号。仅按已确认的连接配置启动，无需同时运行独立启动器。"),
                    _ => ("BgiTaskEdit", "BGI 任务编辑", "6.16.20", "按账号编辑 BetterGI 一条龙、配置组和拾取名单。启用后可从左侧栏和网页打开任务编辑器。")
                };
                if (metadata.GetString(assembly.Name) != $"SoulLink.{expected}.Plugin")
                    throw new InvalidDataException("Incorrect module entry assembly.");
                string version = assembly.Version.ToString(3);
                WriteAtomically(output, bytes, overwrite: false);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    id = officialId, name = title, version, minimumHostVersion = minimum,
                    category = executor ? "executor" : officialId == "game-archive" ? "soullink" : "bgi", description = overview,
                    author = identity.Name, authorFingerprint = identity.Fingerprint, size = bytes.Length,
                    sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                    downloadPath = CommunityModulePackage.RepositoryPath + "packages/" + officialId + "/" + version,
                }, Json));
                return;
            }
            WriteAtomically(output, bytes, overwrite: false);
            Console.WriteLine($"{officialId} {identity.Fingerprint}\n{output}");
            return;
        }
        var manifest = CommunityModulePackage.Inspect(bytes, out var author);
        if (author == null) throw new InvalidDataException("Set author in module.json before packaging a new module.");
        WriteAtomically(output, bytes, overwrite: false);
        Console.WriteLine($"{manifest.Id} {manifest.Version}\n{output}");
    }

    private static bool IsOutsideDirectory(string source, string path)
    {
        string relative = Path.GetRelativePath(source, path);
        return Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static IEnumerable<FileInfo> EnumerateModuleFiles(DirectoryInfo directory)
    {
        foreach (var item in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            EnsureOrdinaryPath(item);
            if (item is FileInfo file) yield return file;
            else if (item is DirectoryInfo child)
            {
                foreach (var descendant in EnumerateModuleFiles(child)) yield return descendant;
            }
        }
    }

    private static void Inspect(string path)
    {
        byte[] package = ReadBounded(path, CommunityModulePackage.PackageLimit);
        var manifest = CommunityModulePackage.Inspect(package, out var author);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(package));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            manifest, author, minimumHostVersion = CommunityModulePackage.RequiredHostVersion(manifest), size = package.Length, sha256,
        }, Json));
    }

    private static byte[] ReadBounded(string path, int maximum)
    {
        EnsureOrdinaryPath(new FileInfo(path));
        using var source = File.OpenRead(path);
        if (source.Length is <= 0 || source.Length > maximum)
            throw new InvalidDataException("A file exceeds the size limit or is empty.");
        var bytes = new byte[(int)source.Length];
        source.ReadExactly(bytes);
        if (source.ReadByte() != -1) throw new InvalidDataException("The file changed during reading.");
        return bytes;
    }

    private static string CopyAndHash(Stream source, Stream target, long remaining)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        CopyExactly(source, target, remaining, hash);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void CopyExactly(Stream source, Stream target, long remaining, IncrementalHash? hash = null)
    {
        Span<byte> buffer = stackalloc byte[16 * 1024];
        while (remaining > 0)
        {
            Span<byte> chunk = buffer[..(int)Math.Min(remaining, buffer.Length)];
            source.ReadExactly(chunk);
            target.Write(chunk);
            hash?.AppendData(chunk);
            remaining -= chunk.Length;
        }
        if (source.ReadByte() != -1) throw new InvalidDataException("A module file changed during packaging.");
    }

    private static void CreateKey(string privateKey, string publicKey)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        WriteNewFile(privateKey, Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()));
        WriteNewFile(publicKey, Encoding.ASCII.GetBytes(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())));
        Console.WriteLine(Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo())));
    }

    private static ECDsa OpenSigner(string keyPath)
    {
        var signer = ECDsa.Create();
        try
        {
            signer.ImportFromPem(Encoding.ASCII.GetString(ReadBounded(keyPath, 16 * 1024)));
            if (signer.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new InvalidDataException("The signing key must use P-256.");
            return signer;
        }
        catch
        {
            signer.Dispose();
            throw;
        }
    }

    private static void EnsureDirectory(string path, bool create)
    {
        var directory = new DirectoryInfo(path);
        if (directory.Parent is { } parent) EnsureDirectory(parent.FullName, create);
        if (create && !directory.Exists) directory.Create();
        EnsureOrdinaryPath(directory);
    }

    private static void EnsureOrdinaryPath(FileSystemInfo item)
    {
        if (!item.Exists || item.LinkTarget != null || (item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Expected a regular file or directory: {item.FullName}");
    }

    private static void WriteNewFile(string target, byte[] bytes)
    {
        using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static void WriteAtomically(string target, byte[] bytes, bool overwrite)
    {
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteNewFile(temporary, bytes);
            File.Move(temporary, target, overwrite);
        }
        finally { File.Delete(temporary); }
    }
}
