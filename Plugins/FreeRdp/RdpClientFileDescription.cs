using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal static class RdpClientFileDescription
{
    private const int MaxAccountLength = 80;
    private const int RtVersion = 16;
    private const int VsVersionInfoId = 1;
    private const uint LoadAsDataFile = 0x02;
    private const uint LoadAsImageResource = 0x20;
    private const uint EnumerateLocalResources = 0x01;

    internal static bool TryApply(string executable, string? login)
    {
        string? description = FormatDescription(login);
        if (description == null) return false;
        string temporary = executable + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // An Authenticode signature on the embedded PE would be invalidated by a
            // resource change. The signed module archive is never written here.
            using (var file = File.OpenRead(executable))
            using (var pe = new PEReader(file))
            {
                if (pe.PEHeaders.PEHeader is not { CertificateTableDirectory.Size: 0 }) return false;
            }

            var resources = ReadVersionResources(executable, description);
            if (resources.Count == 0) return false;
            File.Copy(executable, temporary);
            if (!WriteVersionResources(temporary, resources) ||
                !string.Equals(FileVersionInfo.GetVersionInfo(temporary).FileDescription, description,
                    StringComparison.Ordinal))
                return false;
            File.Move(temporary, executable, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or BadImageFormatException or InvalidDataException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string? FormatDescription(string? login)
    {
        if (string.IsNullOrWhiteSpace(login)) return null;
        var account = new StringBuilder();
        foreach (Rune rune in SessionService.BareName(login.Trim()).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            if (account.Length + rune.Utf16SequenceLength > MaxAccountLength) break;
            account.Append(rune.ToString());
        }
        string name = account.ToString().Trim();
        return name.Length == 0 ? null : "SoulLink 远程画面 · " + name;
    }

    private static List<(ushort Language, byte[] Bytes)> ReadVersionResources(string executable, string description)
    {
        var resources = new List<(ushort, byte[])>();
        nint module = LoadLibraryEx(executable, 0, LoadAsDataFile | LoadAsImageResource);
        if (module == 0) return resources;
        try
        {
            var languages = new HashSet<ushort>();
            bool found = EnumResourceLanguagesEx(module, RtVersion, VsVersionInfoId, (_, _, _, language, _) =>
            {
                languages.Add(language);
                return true;
            }, 0, EnumerateLocalResources, 0);
            if (!found) return resources;

            foreach (ushort language in languages)
            {
                nint resource = FindResourceEx(module, RtVersion, VsVersionInfoId, language);
                if (resource == 0) throw InvalidVersionResource();
                uint size = SizeofResource(module, resource);
                nint data = LockResource(LoadResource(module, resource));
                if (data == 0 || size is < 8 or > ushort.MaxValue) throw InvalidVersionResource();
                var bytes = new byte[size];
                Marshal.Copy(data, bytes, 0, bytes.Length);
                resources.Add((language, ReplaceDescription(bytes, description)));
            }
            return resources;
        }
        finally { FreeLibrary(module); }
    }

    private static bool WriteVersionResources(string executable, List<(ushort Language, byte[] Bytes)> resources)
    {
        nint update = BeginUpdateResource(executable, deleteExistingResources: false);
        if (update == 0) return false;
        bool commit = false;
        try
        {
            foreach (var (language, data) in resources)
                if (!UpdateResource(update, RtVersion, VsVersionInfoId, language, data, (uint)data.Length)) return false;
            commit = true;
        }
        finally
        {
            if (!commit) EndUpdateResource(update, discard: true);
        }
        return EndUpdateResource(update, discard: false);
    }

    private static byte[] ReplaceDescription(byte[] bytes, string description)
    {
        var root = ReadBlock(bytes, 0, bytes.Length, 0);
        if (root.Key != "VS_VERSION_INFO") throw InvalidVersionResource();
        var value = Encoding.Unicode.GetBytes(description + '\0');
        bool replaced = false;
        foreach (var container in root.Children)
        {
            if (container.Key != "StringFileInfo") continue;
            foreach (var table in container.Children)
            {
                int index = table.Children.FindIndex(entry =>
                    entry.Key.Equals("FileDescription", StringComparison.OrdinalIgnoreCase));
                var entry = new VersionBlock("FileDescription", 1, value, []);
                if (index < 0) table.Children.Add(entry);
                else table.Children[index] = entry;
                replaced = true;
            }
        }
        if (!replaced) throw InvalidVersionResource();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WriteBlock(writer, root);
        return stream.ToArray();
    }

    // VERSIONINFO children are aligned to four bytes. Text value sizes count UTF-16 units.
    private sealed record VersionBlock(string Key, ushort Type, byte[] Value, List<VersionBlock> Children);

    private static VersionBlock ReadBlock(ReadOnlySpan<byte> bytes, int start, int limit, int depth)
    {
        if (depth > 8 || limit - start < 8) throw InvalidVersionResource();
        int length = BinaryPrimitives.ReadUInt16LittleEndian(bytes[start..]);
        int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(start + 2)..]);
        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(start + 4)..]);
        int end = start + length;
        if (length < 8 || end > limit || type > 1) throw InvalidVersionResource();
        int keyStart = start + 6;
        int position = keyStart;
        while (position + 2 <= end && BinaryPrimitives.ReadUInt16LittleEndian(bytes[position..]) != 0)
            position += 2;
        if (position + 2 > end) throw InvalidVersionResource();
        string key = Encoding.Unicode.GetString(bytes[keyStart..position]);
        int valueStart = Align(position + 2);
        int valueBytes = type == 1 ? valueLength * 2 : valueLength;
        if (valueBytes > 0 && valueStart + valueBytes > end) throw InvalidVersionResource();
        var value = valueBytes == 0 ? [] : bytes.Slice(valueStart, valueBytes).ToArray();
        var children = new List<VersionBlock>();
        for (int child = Align(valueStart + valueBytes); child < end;)
        {
            if (end - child <= 3 && bytes[child..end].IndexOfAnyExcept((byte)0) < 0) break;
            children.Add(ReadBlock(bytes, child, end, depth + 1));
            child = Align(child + BinaryPrimitives.ReadUInt16LittleEndian(bytes[child..]));
        }
        return new(key, type, value, children);
    }

    private static void WriteBlock(BinaryWriter writer, VersionBlock block)
    {
        var stream = writer.BaseStream;
        long start = stream.Position;
        writer.Write((ushort)0);
        writer.Write((ushort)(block.Value.Length / (block.Type == 1 ? 2 : 1)));
        writer.Write(block.Type);
        writer.Write(Encoding.Unicode.GetBytes(block.Key + '\0'));
        if (block.Value.Length > 0)
        {
            Pad(writer);
            writer.Write(block.Value);
        }
        foreach (var child in block.Children)
        {
            Pad(writer);
            WriteBlock(writer, child);
        }
        long end = stream.Position;
        if (end - start > ushort.MaxValue) throw InvalidVersionResource();
        stream.Position = start;
        writer.Write((ushort)(end - start));
        stream.Position = end;
    }

    private static int Align(int position) => (position + 3) & ~3;

    private static void Pad(BinaryWriter writer)
    {
        while ((writer.BaseStream.Position & 3) != 0) writer.Write((byte)0);
    }

    private static InvalidDataException InvalidVersionResource() => new("FreeRDP 版本资源无法识别。");

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool ResourceLanguage(nint module, nint type, nint name, ushort language, nint context);

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadLibraryEx(string file, nint reserved, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "EnumResourceLanguagesExW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumResourceLanguagesEx(nint module, nint type, nint name,
        ResourceLanguage callback, nint context, uint flags, ushort language);

    [DllImport("kernel32.dll", EntryPoint = "FindResourceExW", ExactSpelling = true)]
    private static extern nint FindResourceEx(nint module, nint type, nint name, ushort language);

    [DllImport("kernel32.dll")]
    private static extern uint SizeofResource(nint module, nint resource);

    [DllImport("kernel32.dll")]
    private static extern nint LoadResource(nint module, nint resource);

    [DllImport("kernel32.dll")]
    private static extern nint LockResource(nint resource);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint module);

    [DllImport("kernel32.dll", EntryPoint = "BeginUpdateResourceW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint BeginUpdateResource(string file, [MarshalAs(UnmanagedType.Bool)] bool deleteExistingResources);

    [DllImport("kernel32.dll", EntryPoint = "UpdateResourceW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateResource(nint update, nint type, nint name, ushort language, byte[] data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "EndUpdateResourceW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndUpdateResource(nint update, [MarshalAs(UnmanagedType.Bool)] bool discard);
}
