using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using SoulLink.ModuleSdk;

namespace SoulLink.Services;

internal static class CommunityModulePackage
{
    internal const string Format = "community-v1";
    internal const string MinimumHostVersion = "5.4.12";
    internal const string RepositoryPath = "/api/remote/desktop/plugins/";
    internal const int PackageLimit = 32 * 1024 * 1024;
    internal const int ExpandedLimit = 64 * 1024 * 1024;
    internal const int EntryLimit = 256;

    internal static bool IsReservedId(string id) => id is "mojan" or "route-update" or "route-upload"
        or "primary-session-remote" or "miyoushe" or "hoyolab" or "bgi-trusted-update"
        or "experimental" or "message-subscriptions" or "qq-bot" or "time-calibration";

    internal static bool IsReleaseVersion(string? value, out Version version)
    {
        if (value is { Length: > 0 and <= 29 } && Version.TryParse(value, out var parsed) &&
            parsed.Build is >= 0 and <= 999_999_999 && parsed.Major <= 999_999_999 && parsed.Minor <= 999_999_999 &&
            parsed.Revision < 0 && parsed.ToString(3) == value)
        {
            version = parsed;
            return true;
        }
        version = new Version();
        return false;
    }

    internal static string BundleMessage(string legacyFields) => string.Join('\n', Format, legacyFields);

    internal static ModulePackageManifest Inspect(byte[] bytes, string? destination = null)
    {
        if (bytes.Length is <= 0 or > PackageLimit) throw InvalidPackage();
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        if (zip.Entries.Count is < 2 or > EntryLimit) throw InvalidPackage();

        var paths = new Dictionary<string, (string Name, bool Directory, bool Explicit)>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            bool directory = entry.FullName.EndsWith('/');
            string name = directory ? entry.FullName[..^1] : entry.FullName;
            int unixType = (entry.ExternalAttributes >> 16) & 0xf000;
            if (!ModulePackageManifest.IsSafeRelativePath(name) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                unixType != 0 && unixType != (directory ? 0x4000 : 0x8000) ||
                !directory && (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0 ||
                entry.Length < 0 || entry.Length > ExpandedLimit - total || directory && entry.Length != 0)
                throw InvalidPackage();
            total += entry.Length;
            Register(name, directory, explicitEntry: true);
            for (int slash = name.LastIndexOf('/'); slash >= 0; slash = name.LastIndexOf('/'))
            {
                name = name[..slash];
                Register(name, directory: true, explicitEntry: false);
            }
            if (!directory) files.Add(entry.FullName, entry);
        }

        if (!files.TryGetValue(ModulePackageManifest.FileName, out var manifestEntry) ||
            manifestEntry.Length is <= 0 or > ModulePackageManifest.MaximumBytes)
            throw InvalidPackage();
        using var manifestStream = new MemoryStream(ReadEntry(manifestEntry), writable: false);
        var manifest = ModulePackageManifest.Read(manifestStream);
        if (!files.TryGetValue(manifest.EntryAssembly, out var assembly) || assembly.Length == 0 ||
            IsReservedId(manifest.Id) || !IsReleaseVersion(manifest.Version, out _) ||
            manifest.Name.Length > 64 || manifest.Description.Length > 240)
            throw InvalidPackage();
        if (manifest.Experimental)
            throw new InvalidDataException("社区模块 SDK v1 暂不支持标记为实验性的模块。");

        foreach (var (name, entry) in files)
        {
            if (destination == null)
            {
                CopyEntry(entry, Stream.Null);
                continue;
            }
            string output = Path.GetFullPath(name, destination);
            if (!output.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw InvalidPackage();
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            CopyEntry(entry, target);
        }
        return manifest;

        void Register(string name, bool directory, bool explicitEntry)
        {
            if (paths.TryGetValue(name, out var existing))
            {
                if (existing.Name != name || !existing.Directory || !directory || existing.Explicit && explicitEntry)
                    throw InvalidPackage();
                explicitEntry |= existing.Explicit;
            }
            paths[name] = (name, directory, explicitEntry);
        }
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var buffer = new MemoryStream((int)entry.Length);
        CopyEntry(entry, buffer);
        return buffer.ToArray();
    }

    private static void CopyEntry(ZipArchiveEntry entry, Stream target)
    {
        using var source = entry.Open();
        Span<byte> buffer = stackalloc byte[16 * 1024];
        long remaining = entry.Length;
        while (remaining > 0)
        {
            var chunk = buffer[..(int)Math.Min(remaining, buffer.Length)];
            source.ReadExactly(chunk);
            target.Write(chunk);
            remaining -= chunk.Length;
        }
        if (source.ReadByte() != -1) throw InvalidPackage();
    }

    private static InvalidDataException InvalidPackage() => new("社区模块包内容无效。");
}
