using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SoulLink.Services;

internal static class BgiJsInstall
{
    internal sealed record Receipt(string Owner, string ScriptId, string Version, string? BlockedThrough,
        Dictionary<string, string> ReleasedFiles, string? Folder = null);
    private const int MaxReceiptBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static Receipt Install(string bgiDirectory, string owner, BgiJsScript script, BgiJsVersion version,
        byte[] archive, string? blockedThrough, bool automatic, CancellationToken cancellationToken, string? installedFolder = null)
    {
        var bgi = new DirectoryInfo(bgiDirectory);
        BgiJsArchive.CheckPath(bgi);
        var user = CreateDirectory(bgi.FullName, "User");
        var scripts = CreateDirectory(user.FullName, "JsScript");
        var workspace = CreateDirectory(user.FullName, ".soullink-bgi-js");
        BgiJsArchive.ValidateName(script.Name);
        using var source = new MemoryStream(archive, writable: false);
        string name = installedFolder ?? BgiJsUpload.ResolveFolder(BgiJsUpload.RootFolder(source), script.Name);
        BgiJsUpload.ValidateFolder(name);
        using var installationLock = LockDirectory(workspace, name, out var work);
        string target = Path.Combine(scripts.FullName, name);
        string staging = Path.Combine(work.FullName, "staging");
        string backup = Path.Combine(work.FullName, "previous");

        RecoverBackup(backup, target, owner, script.Id);
        if (Path.Exists(staging)) DeleteTree(staging);
        // Only migrate a verified subscription. Never merge two copies or rename a manual installation.
        string previous = target;
        string legacy = Path.Combine(scripts.FullName, script.Name);
        // An interrupted pre-1.0.2 update can leave only the old workspace's backup.
        DirectoryInfo? legacyWork = null;
        using var legacyLock = installedFolder == null && !name.Equals(script.Name, StringComparison.OrdinalIgnoreCase)
            ? LockDirectory(workspace, script.Name, out legacyWork) : null;
        if (legacyWork != null)
            RecoverBackup(Path.Combine(legacyWork.FullName, "previous"), legacy, owner, script.Id);
        bool checkLegacy = legacyWork != null && Directory.Exists(legacy) &&
            Path.Exists(Path.Combine(legacy, BgiJsArchive.ReceiptFile));
        if (checkLegacy)
        {
            RequireReceipt(legacy, owner, script.Id);
            if (Path.Exists(target))
                throw new InvalidDataException($"「{script.Name}」和「{name}」均已存在，已保留两个目录，请先核对本地脚本。");
            previous = legacy;
        }
        bool existing = Path.Exists(target);
        if (existing && !Directory.Exists(target)) throw new InvalidDataException("脚本安装路径已被同名文件占用。");
        bool unmanaged = existing && !Path.Exists(Path.Combine(target, BgiJsArchive.ReceiptFile));
        if (unmanaged && (automatic || blockedThrough != null))
            throw new InvalidDataException("存在手动安装的同名脚本，已保留原文件。");
        Receipt? current = checkLegacy || (existing && !unmanaged) ? RequireReceipt(previous, owner, script.Id) : null;
        if (current != null && ((automatic &&
            (new Version(current.Version) >= new Version(version.Version) ||
             current.BlockedThrough is { } pin && new Version(pin) >= new Version(version.Version))) ||
            (current.Version == version.Version && current.BlockedThrough == blockedThrough)))
        {
            if (checkLegacy)
            {
                var metadata = BgiJsArchive.Inspect(source, cancellationToken);
                if (metadata.Name != script.Name || metadata.Version != version.Version)
                    throw new InvalidDataException("下载的脚本名称或版本与仓库不一致。");
                foreach (var _ in EnumerateFiles(legacy, cancellationToken)) { }
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(legacy, target);
            }
            return current with { Folder = name };
        }

        try
        {
            CreateDirectory(work.FullName, "staging");
            var manifest = BgiJsArchive.Extract(source, staging, cancellationToken);
            if (manifest.Name != script.Name || manifest.Version != version.Version)
                throw new InvalidDataException("下载的脚本名称或版本与仓库不一致。");
            var releasedFiles = EnumerateFiles(staging, cancellationToken)
                .ToDictionary(file => Relative(staging, file), Digest, StringComparer.OrdinalIgnoreCase);
            var receipt = new Receipt(owner, script.Id, version.Version, blockedThrough, releasedFiles, name);

            if (unmanaged)
            {
                // Adopt an existing manual copy only when every release file already matches.
                BgiJsArchive.CheckPath(new DirectoryInfo(target));
                var local = EnumerateFiles(target, cancellationToken).ToDictionary(
                    file => Relative(target, file), StringComparer.OrdinalIgnoreCase);
                if (!releasedFiles.All(item => local.TryGetValue(item.Key, out var file) && Digest(file) == item.Value))
                    throw new InvalidDataException("存在手动安装的同名脚本，已保留原文件。");
                string pendingReceipt = Path.Combine(staging, BgiJsArchive.ReceiptFile);
                WriteReceipt(pendingReceipt, receipt);
                cancellationToken.ThrowIfCancellationRequested();
                BgiJsArchive.CheckPath(new DirectoryInfo(target));
                File.Move(pendingReceipt, Path.Combine(target, BgiJsArchive.ReceiptFile));
                return receipt;
            }

            if (current != null)
                PreserveUserFiles(previous, staging, current, releasedFiles, cancellationToken);
            WriteReceipt(Path.Combine(staging, BgiJsArchive.ReceiptFile), receipt);
            cancellationToken.ThrowIfCancellationRequested();
            BgiJsArchive.CheckPath(scripts);
            if (current != null) Directory.Move(previous, backup);
            try { Directory.Move(staging, target); }
            catch
            {
                if (current != null && !Path.Exists(previous)) Directory.Move(backup, previous);
                throw;
            }
            TryDeleteTree(backup);
            return receipt;
        }
        finally { TryDeleteTree(staging); }
    }

    private static void RecoverBackup(string backup, string target, string owner, string scriptId)
    {
        if (!Path.Exists(backup)) return;
        RequireReceipt(backup, owner, scriptId);
        if (Path.Exists(target))
        {
            RequireReceipt(target, owner, scriptId);
            DeleteTree(backup);
        }
        else Directory.Move(backup, target);
    }

    private static FileStream LockDirectory(DirectoryInfo workspace, string name, out DirectoryInfo work)
    {
        string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())));
        work = CreateDirectory(workspace.FullName, key);
        string path = Path.Combine(work.FullName, "install.lock");
        if (Path.Exists(path)) BgiJsArchive.CheckPath(new FileInfo(path));
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static DirectoryInfo CreateDirectory(string parent, string leaf)
    {
        string path = Path.Combine(parent, leaf);
        if (Path.Exists(path)) BgiJsArchive.CheckPath(new DirectoryInfo(path));
        var result = Directory.CreateDirectory(path);
        BgiJsArchive.CheckPath(result);
        return result;
    }

    private static Receipt RequireReceipt(string directory, string owner, string id)
    {
        var path = new DirectoryInfo(directory);
        if (!path.Exists) throw new InvalidDataException("脚本安装路径已被同名文件占用。");
        BgiJsArchive.CheckPath(path);
        var receiptFile = new FileInfo(Path.Combine(directory, BgiJsArchive.ReceiptFile));
        if (!receiptFile.Exists) throw new InvalidDataException("存在手动安装的同名脚本，已保留原文件。");
        BgiJsArchive.CheckPath(receiptFile);
        if (receiptFile.Length is <= 0 or > MaxReceiptBytes)
            throw new InvalidDataException("已有脚本的安装记录无效。");
        using var stream = receiptFile.OpenRead();
        Receipt? receipt;
        try { receipt = JsonSerializer.Deserialize<Receipt>(stream, Json); }
        catch (JsonException error) { throw new InvalidDataException("已有脚本的安装记录无效。", error); }
        if (receipt is null || receipt.Owner != owner || receipt.ScriptId != id || receipt.ReleasedFiles == null ||
            !BgiJsArchive.TryVersion(receipt.Version, out _) ||
            (receipt.BlockedThrough != null && !BgiJsArchive.TryVersion(receipt.BlockedThrough, out _)))
            throw new InvalidDataException("同名脚本属于其他订阅，已保留原文件。");
        return receipt with { ReleasedFiles = new(receipt.ReleasedFiles, StringComparer.OrdinalIgnoreCase) };
    }

    private static void WriteReceipt(string file, Receipt receipt)
    {
        using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(output, receipt, Json);
        output.Flush(flushToDisk: true);
    }

    private static void PreserveUserFiles(string previous, string stage, Receipt old,
        Dictionary<string, string> newFiles, CancellationToken cancellationToken)
    {
        foreach (string file in EnumerateFiles(previous, cancellationToken))
        {
            string relative = Relative(previous, file);
            if (relative.Equals(BgiJsArchive.ReceiptFile, StringComparison.OrdinalIgnoreCase)) continue;
            bool wasReleased = old.ReleasedFiles.TryGetValue(relative, out var oldHash);
            if (wasReleased && Digest(file) == oldHash) continue;
            // Preserve local data and edits. Refuse a release that would replace them.
            if (newFiles.TryGetValue(relative, out var newHash) && oldHash != newHash)
                throw new InvalidDataException($"本地文件「{relative}」与新版本冲突，已保留原文件。");
            string destination = Path.Combine(stage, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: wasReleased);
        }
    }

    private static IEnumerable<string> EnumerateFiles(string directory, CancellationToken cancellationToken)
    {
        var folders = new Stack<DirectoryInfo>();
        folders.Push(new(directory));
        while (folders.TryPop(out var folder))
        {
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("脚本目录包含链接，无法安全更新。");
                if (item is DirectoryInfo child) folders.Push(child);
                else yield return item.FullName;
            }
        }
    }

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static string Digest(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static void TryDeleteTree(string directory)
    {
        try { if (Directory.Exists(directory)) DeleteTree(directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    private static void DeleteTree(string directory)
    {
        BgiJsArchive.CheckPath(new DirectoryInfo(directory));
        // Check descendants before any recursive delete. Paths are constructed under the install workspace.
        foreach (string _ in EnumerateFiles(directory, CancellationToken.None)) { }
        Directory.Delete(directory, recursive: true);
    }
}
