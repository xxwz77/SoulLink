using System;
using System.IO;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace SoulLink.Services;

internal sealed record DesktopModuleChangelog(string Version, string? Text, bool IsInstalled);

internal static class DesktopModuleChangelogReader
{
    internal const string CommunityEntry = "CHANGELOG.md";
    internal const string OfficialResource = "SoulLink.Module.CHANGELOG.md";
    internal const int MaximumBytes = 64 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static string? ReadCommunity(byte[] package, string version)
    {
        using var archive = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        if (archive.GetEntry(CommunityEntry) is not { } entry) return null;
        ValidateLength(entry.Length);
        using var source = entry.Open();
        var bytes = new byte[(int)entry.Length];
        source.ReadExactly(bytes);
        if (source.ReadByte() != -1) throw new InvalidDataException("模块更新日志超过声明大小。");
        return ReadVersions(bytes, version);
    }

    internal static string? ReadOfficial(Stream assembly, string version)
    {
        try
        {
            using var pe = new PEReader(assembly, PEStreamOptions.LeaveOpen);
            var metadata = pe.GetMetadataReader();
            foreach (var handle in metadata.ManifestResources)
            {
                var resource = metadata.GetManifestResource(handle);
                if (!metadata.StringComparer.Equals(resource.Name, OfficialResource)) continue;
                var directory = pe.PEHeaders.CorHeader!.ResourcesDirectory;
                if (!resource.Implementation.IsNil || resource.Offset > (long)directory.Size - sizeof(int))
                    throw new InvalidDataException("模块更新日志资源无效。");

                var section = pe.GetSectionData(directory.RelativeVirtualAddress);
                if (section.Length < directory.Size)
                    throw new InvalidDataException("模块更新日志资源不完整。");
                int offset = (int)resource.Offset;
                int length = section.GetReader(offset, sizeof(int)).ReadInt32();
                ValidateLength(length);
                if (length > directory.Size - offset - sizeof(int))
                    throw new InvalidDataException("模块更新日志超过资源边界。");
                return ReadVersions(section.GetContent(offset + sizeof(int), length).AsSpan(), version);
            }
            return null;
        }
        catch (BadImageFormatException error)
        {
            throw new InvalidDataException("无法读取模块的更新日志资源。", error);
        }
    }

    private static void ValidateLength(long length)
    {
        if (length < 0 || length > MaximumBytes)
            throw new InvalidDataException("模块更新日志超过 64 KiB。");
    }

    private static string? ReadVersions(ReadOnlySpan<byte> bytes, string version)
    {
        string text;
        try { text = Utf8.GetString(bytes); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("模块更新日志必须使用 UTF-8。", error); }

        foreach (char character in text)
            if (char.IsControl(character) && character is not ('\r' or '\n' or '\t'))
                throw new InvalidDataException("模块更新日志包含无效字符。");

        Version limit = Version.Parse(version);
        using var lines = new StringReader(text.TrimStart('\uFEFF'));
        var selected = new StringBuilder();
        bool include = false;
        while (lines.ReadLine() is { } line)
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
                include = line.StartsWith("## v", StringComparison.Ordinal) &&
                    CommunityModulePackage.IsReleaseVersion(line[4..].TrimEnd(), out var entryVersion) && entryVersion <= limit;
            if (include) selected.AppendLine(line);
        }
        return selected.Length == 0 ? null : selected.ToString().TrimEnd();
    }
}
