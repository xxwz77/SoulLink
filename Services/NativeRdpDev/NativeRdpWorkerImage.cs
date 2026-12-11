#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class NativeRdpWorkerImage
{
    private const uint DirectoryBit = 0x80000000;
    private const int BufferSize = 64 * 1024;
    private sealed record Patch(long Offset, byte[] Bytes);
    private sealed record VersionBlock(string Key, ushort Type, byte[] Value, List<VersionBlock> Children);

    internal static async Task<(byte[] Digest, bool Personalized)> DeriveAsync(FileStream source, Stream? destination, string imageName,
        string login, EnduranceSlot slot, CancellationToken ct)
    {
        source.Position = 0;
        List<Patch> patches;
        try
        {
            patches = ReadPatches(source, Path.GetFileNameWithoutExtension(imageName), $"SoulLinkRDP·{login}",
                $"SoulLinkRDP·{slot}");
        }
        catch (Exception error) when (error is InvalidDataException or BadImageFormatException or
            ArgumentOutOfRangeException or OverflowException)
        {
            patches = [];
        }
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            source.Position = 0;
            foreach (var patch in patches)
            {
                await CopyThroughAsync(patch.Offset).ConfigureAwait(false);
                source.Position += patch.Bytes.Length;
                await WriteAsync(patch.Bytes).ConfigureAwait(false);
            }
            await CopyThroughAsync(source.Length).ConfigureAwait(false);
            return (digest.GetHashAndReset(), patches.Count > 0);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        async Task CopyThroughAsync(long end)
        {
            while (source.Position < end)
            {
                int count = (int)Math.Min(end - source.Position, BufferSize);
                await source.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                await WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
            }
        }

        async ValueTask WriteAsync(ReadOnlyMemory<byte> data)
        {
            digest.AppendData(data.Span);
            if (destination != null) await destination.WriteAsync(data, ct).ConfigureAwait(false);
        }
    }

    private static List<Patch> ReadPatches(FileStream source, params string[] descriptions)
    {
        using var pe = new PEReader(source, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        if (headers.PEHeader is not { CertificateTableDirectory.Size: 0, CheckSum: 0 } header)
            throw new InvalidDataException("RDP worker requires an unsigned apphost with a default PE checksum.");
        var directory = header.ResourceTableDirectory;
        if (directory.Size <= 0 || !headers.TryGetDirectoryOffset(directory, out int resourceOffset))
            throw InvalidVersion();
        var resource = pe.GetSectionData(directory.RelativeVirtualAddress).GetContent(0, directory.Size).AsSpan();
        int type = FindDirectory(resource, 0, 16); // RT_VERSION
        int version = FindDirectory(resource, type, 1); // VS_VERSION_INFO
        var languages = DirectoryEntries(resource, version);
        var patches = new List<Patch>();
        for (int i = 0; i < languages.Length; i += 8)
        {
            uint leaf = BinaryPrimitives.ReadUInt32LittleEndian(languages[(i + 4)..]);
            if (leaf > resource.Length - 16) throw InvalidVersion();
            var data = resource[(int)leaf..];
            int offset = checked(BinaryPrimitives.ReadInt32LittleEndian(data) - directory.RelativeVirtualAddress);
            int size = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
            if (offset < 0 || size is <= 0 or > ushort.MaxValue || size > resource.Length - offset)
                throw InvalidVersion();
            patches.Add(new(resourceOffset + (long)offset, RewriteVersion(resource.Slice(offset, size), descriptions)));
        }
        patches.Sort((left, right) => left.Offset.CompareTo(right.Offset));
        if (patches.Count == 0) throw InvalidVersion();
        for (int i = 1; i < patches.Count; i++)
            if (patches[i].Offset < patches[i - 1].Offset + patches[i - 1].Bytes.Length) throw InvalidVersion();
        return patches;
    }

    private static ReadOnlySpan<byte> DirectoryEntries(ReadOnlySpan<byte> resource, int offset)
    {
        if (offset < 0 || offset > resource.Length - 16) throw InvalidVersion();
        int count = BinaryPrimitives.ReadUInt16LittleEndian(resource[(offset + 12)..]) +
            BinaryPrimitives.ReadUInt16LittleEndian(resource[(offset + 14)..]);
        if (count > (resource.Length - offset - 16) / 8) throw InvalidVersion();
        return resource.Slice(offset + 16, count * 8);
    }

    private static int FindDirectory(ReadOnlySpan<byte> resource, int offset, uint id)
    {
        var entries = DirectoryEntries(resource, offset);
        for (int i = 0; i < entries.Length; i += 8)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(entries[i..]) != id) continue;
            uint child = BinaryPrimitives.ReadUInt32LittleEndian(entries[(i + 4)..]);
            if ((child & DirectoryBit) != 0) return (int)(child & ~DirectoryBit);
            break;
        }
        throw InvalidVersion();
    }

    private static byte[] RewriteVersion(ReadOnlySpan<byte> source, string[] descriptions)
    {
        var root = ReadBlock(source, 0);
        if (root.Key != "VS_VERSION_INFO") throw InvalidVersion();
        var tables = root.Children.Find(child => child.Key == "StringFileInfo")?.Children;
        if (tables is not { Count: > 0 }) throw InvalidVersion();
        foreach (var description in descriptions)
        {
            byte[] value = Encoding.Unicode.GetBytes(description + '\0');
            foreach (var table in tables)
            {
                // Keep the worker's vendor and version information within the original resource allocation.
                table.Children.RemoveAll(child => child.Key is not ("CompanyName" or "FileVersion" or
                    "ProductName" or "ProductVersion"));
                table.Children.Add(new("FileDescription", 1, value, []));
            }
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            WriteBlock(writer, root);
            if (stream.Length > source.Length) continue;
            var bytes = new byte[source.Length];
            stream.GetBuffer().AsSpan(0, (int)stream.Length).CopyTo(bytes);
            return bytes;
        }
        throw InvalidVersion();
    }

    // VERSIONINFO blocks are aligned to four bytes and text lengths count UTF-16 units.
    private static VersionBlock ReadBlock(ReadOnlySpan<byte> bytes, int depth)
    {
        if (depth > 8 || bytes.Length < 8) throw InvalidVersion();
        int length = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]);
        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
        if (length < 8 || length > bytes.Length || type > 1) throw InvalidVersion();
        bytes = bytes[..length];
        int keyEnd = 6;
        while (keyEnd + 2 <= length && BinaryPrimitives.ReadUInt16LittleEndian(bytes[keyEnd..]) != 0) keyEnd += 2;
        if (keyEnd + 2 > length) throw InvalidVersion();
        int valueStart = Align(keyEnd + 2);
        int valueBytes = type == 1 ? valueLength * 2 : valueLength;
        if (valueBytes > 0 && valueStart + valueBytes > length) throw InvalidVersion();
        byte[] value = valueBytes == 0 ? [] : bytes.Slice(valueStart, valueBytes).ToArray();
        var children = new List<VersionBlock>();
        for (int child = Align(valueStart + valueBytes); child < length;)
        {
            if (length - child <= 3 && bytes[child..].IndexOfAnyExcept((byte)0) < 0) break;
            children.Add(ReadBlock(bytes[child..], depth + 1));
            child = Align(child + BinaryPrimitives.ReadUInt16LittleEndian(bytes[child..]));
        }
        return new(Encoding.Unicode.GetString(bytes[6..keyEnd]), type, value, children);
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
            Pad();
            writer.Write(block.Value);
        }
        foreach (var child in block.Children)
        {
            Pad();
            WriteBlock(writer, child);
        }
        long end = stream.Position;
        if (end - start > ushort.MaxValue) throw InvalidVersion();
        stream.Position = start;
        writer.Write((ushort)(end - start));
        stream.Position = end;

        void Pad()
        {
            while ((stream.Position & 3) != 0) writer.Write((byte)0);
        }
    }

    private static int Align(int position) => (position + 3) & ~3;
    private static InvalidDataException InvalidVersion() => new("RDP worker version resource could not be read or updated.");
}
#endif
