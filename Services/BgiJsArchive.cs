using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SoulLink.Services;

internal sealed record BgiJsManifest(string Name, string Version, string Description, string Main);

internal static class BgiJsArchive
{
    internal const int MaxArchiveBytes = 32 * 1024 * 1024;
    private const int MaxExtractedBytes = 128 * 1024 * 1024;
    private const int MaxManifestBytes = 64 * 1024;
    private const int MaxEntries = 4096;
    internal const string ReceiptFile = ".soullink-js-release.json";

    private sealed record Entry(ZipArchiveEntry Zip, string Path, bool IsDirectory);

    internal static BgiJsManifest Inspect(Stream zip, CancellationToken cancellationToken = default)
        => Read(zip, null, cancellationToken);

    internal static BgiJsManifest Extract(Stream zip, string stagingPath, CancellationToken cancellationToken)
        => Read(zip, stagingPath, cancellationToken);

    internal static bool TryVersion(string? value, out Version version)
    {
        version = new Version();
        if (value is not { Length: >= 5 and <= 29 } || !Version.TryParse(value, out var parsed)
            || parsed.Build < 0 || parsed.Revision >= 0 || parsed.ToString(3) != value) return false;
        version = parsed;
        return true;
    }

    internal static void ValidateName(string name)
    {
        if (name.Length is <= 0 or > 80 || name.Contains('/') || name != name.Trim())
            throw new InvalidDataException("manifest.json 的脚本名称无效。");
        ValidateRelativePath(name);
    }

    internal static void PackDirectory(string path, Stream output, CancellationToken cancellationToken)
    {
        var root = new DirectoryInfo(path);
        CheckPath(root);
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            int count = 0;
            long total = 0;
            var directories = new Queue<DirectoryInfo>();
            directories.Enqueue(root);
            while (directories.TryDequeue(out var directory))
            {
                foreach (var item in directory.EnumerateFileSystemInfos())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++count > MaxEntries)
                        throw new InvalidDataException("脚本文件和目录数量过多。");
                    string relative = Path.GetRelativePath(root.FullName, item.FullName).Replace(Path.DirectorySeparatorChar, '/');
                    ValidateRelativePath(relative);
                    if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("脚本文件夹中包含链接目录或文件。");
                    if (item is DirectoryInfo child)
                    {
                        directories.Enqueue(child);
                        continue;
                    }
                    using var source = File.OpenRead(item.FullName);
                    if (source.Length > MaxExtractedBytes - total)
                        throw new InvalidDataException("脚本解压后不能超过 128 MB。");
                    long length = source.Length;
                    total += length;
                    using (var destination = archive.CreateEntry(relative, CompressionLevel.Fastest).Open())
                        Copy(source, destination, length, cancellationToken);
                    if (output.Length > MaxArchiveBytes) throw new InvalidDataException("脚本 ZIP 不能超过 32 MB。");
                }
            }
        }
        if (output.Length > MaxArchiveBytes) throw new InvalidDataException("脚本 ZIP 不能超过 32 MB。");
    }

    internal static void CheckPath(FileSystemInfo path)
    {
        for (FileSystemInfo? item = path; item != null; item = item is DirectoryInfo directory ? directory.Parent : ((FileInfo)item).Directory)
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("脚本路径包含链接目录或文件。");
        }
    }

    private static BgiJsManifest Read(Stream zip, string? destination, CancellationToken cancellationToken)
    {
        if (!zip.CanSeek || zip.Length is <= 0 or > MaxArchiveBytes)
            throw new InvalidDataException("脚本必须是 32 MB 以内的 ZIP 文件。");
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count is <= 0 or > MaxEntries)
            throw new InvalidDataException("脚本文件和目录数量无效。");

        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var item in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool directory = item.FullName.EndsWith('/');
            string path = directory ? item.FullName[..^1] : item.FullName;
            ValidateRelativePath(path);
            int fileType = (item.ExternalAttributes >> 16) & 0xf000;
            if (fileType is not (0 or 0x4000 or 0x8000) ||
                (item.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("脚本 ZIP 包含链接或特殊文件。");
            if (item.Length < 0 || item.Length > MaxExtractedBytes - total || (directory && item.Length != 0))
                throw new InvalidDataException("脚本解压内容无效或超过 128 MB。");
            total += item.Length;
            if (!entries.TryAdd(path, new(item, path, directory)))
                throw new InvalidDataException("脚本 ZIP 中有重复路径。");
        }

        Entry manifestEntry;
        string prefix = "";
        if (entries.TryGetValue("manifest.json", out var atRoot))
        {
            manifestEntry = atRoot;
        }
        else
        {
            var manifests = entries.Values.Where(item => item.Path.Split('/').Length == 2 &&
                item.Path.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (manifests.Length != 1) throw new InvalidDataException("ZIP 中应包含一个带 manifest.json 的 BGI 脚本。");
            manifestEntry = manifests[0];
            prefix = manifestEntry.Path[..(manifestEntry.Path.LastIndexOf('/') + 1)];
            if (entries.Values.Any(item => !item.Path.StartsWith(prefix, StringComparison.Ordinal)
                && !(item.IsDirectory && item.Path == prefix[..^1])))
                throw new InvalidDataException("ZIP 只能包含一个 BGI 脚本文件夹。");
        }
        if (manifestEntry.IsDirectory || manifestEntry.Zip.Length is <= 0 or > MaxManifestBytes)
            throw new InvalidDataException("脚本 manifest.json 无效。");

        foreach (var item in entries.Values)
        {
            string parent = item.Path;
            while (parent.LastIndexOf('/') is int slash && slash >= 0)
            {
                parent = parent[..slash];
                if (entries.TryGetValue(parent, out var existing) && (!existing.IsDirectory || existing.Path != parent))
                    throw new InvalidDataException("脚本 ZIP 存在冲突的文件与目录。");
            }
        }
        // Detect different spellings of an implicit directory, even on a case-sensitive server.
        var directoryPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in entries.Values)
        {
            string parent = item.IsDirectory ? item.Path : item.Path[..(item.Path.LastIndexOf('/') + 1)].TrimEnd('/');
            while (parent.Length > 0)
            {
                if (!directoryPaths.TryAdd(parent, parent) && directoryPaths[parent] != parent)
                    throw new InvalidDataException("脚本 ZIP 含有仅大小写不同的目录。");
                int slash = parent.LastIndexOf('/');
                parent = slash < 0 ? "" : parent[..slash];
            }
        }

        BgiJsManifest manifest = ReadManifest(manifestEntry, cancellationToken);
        if (!entries.TryGetValue(prefix + manifest.Main, out var main) || main.IsDirectory ||
            main.Path != prefix + manifest.Main)
            throw new InvalidDataException("找不到 manifest.json 指定的 JS 入口文件。");

        foreach (var entry in entries.Values.Where(entry => !entry.IsDirectory))
        {
            using var source = entry.Zip.Open();
            if (destination == null)
            {
                Copy(source, Stream.Null, entry.Zip.Length, cancellationToken);
                continue;
            }
            string local = Path.Combine(destination, entry.Path[prefix.Length..].Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            using var target = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Copy(source, target, entry.Zip.Length, cancellationToken);
        }
        return manifest;
    }

    private static BgiJsManifest ReadManifest(Entry entry, CancellationToken cancellationToken)
    {
        try
        {
            using var source = entry.Zip.Open();
            using var buffer = new MemoryStream((int)entry.Zip.Length);
            Copy(source, buffer, entry.Zip.Length, cancellationToken);
            var bytes = buffer.ToArray();
            ReadOnlyMemory<byte> json = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes[3..] : bytes;
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1))
                throw new InvalidDataException("脚本 manifest.json 格式无效。");
            string name = GetText("name");
            string version = GetText("version");
            string main = GetText("main");
            string description = GetText("description").Trim();
            ValidateName(name);
            ValidateRelativePath(main);
            if (!TryVersion(version, out _) || !main.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                description.Length > 2000 || description.Contains('\0'))
                throw new InvalidDataException("请检查 manifest.json 的三段版本号、JS 入口及说明。");
            return new(name, version, description, main);

            string GetText(string key) => root.TryGetProperty(key, out var property) &&
                property.ValueKind == JsonValueKind.String ? property.GetString()! : "";
        }
        catch (JsonException error) { throw new InvalidDataException("脚本 manifest.json 格式无效。", error); }
    }

    private static void ValidateRelativePath(string path)
    {
        if (path.Length is <= 0 or > 240 || path.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            path.Any(char.IsControl) || !path.IsNormalized())
            throw new InvalidDataException("脚本包中有 Windows 不支持的路径。");
        foreach (string segment in path.Split('/'))
        {
            if (segment.Length is <= 0 or > 100 || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.TrimStart() != segment || segment.Equals(ReceiptFile, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("脚本包中有无效或保留的路径。");
            string head = segment.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
            if (head is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (head.Length == 4 && (head.StartsWith("COM") || head.StartsWith("LPT"))
                    && "0123456789¹²³".Contains(head[3])))
                throw new InvalidDataException("脚本包中有 Windows 保留的文件名。");
        }
    }

    private static void Copy(Stream source, Stream destination, long length, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (length > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = source.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
                if (count == 0) throw new InvalidDataException("ZIP 文件内容不完整。");
                destination.Write(buffer, 0, count);
                length -= count;
            }
            if (source.ReadByte() != -1) throw new InvalidDataException("ZIP 文件内容超过声明大小。");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
