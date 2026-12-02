using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

/// <summary>Frames newline-terminated UTF-8 log text while keeping a restart-safe byte offset.</summary>
internal sealed class BgiLogReadCursor
{
    private const int MaxPendingBytes = 64 * 1024;
    private byte[]? _pending;
    private int _pendingLength;
    private bool _discardingLine;
    private long _offset;

    internal long Offset => Interlocked.Read(ref _offset);
    internal long CommittedOffset { get; private set; }
    internal long LastChunkOffset { get; private set; }
    internal ReadOnlyMemory<int> LastLineEnds { get; private set; }

    internal void Reset(long offset = 0)
    {
        Interlocked.Exchange(ref _offset, offset);
        CommittedOffset = offset;
        LastChunkOffset = offset;
        LastLineEnds = default;
        _pendingLength = 0;
        _discardingLine = false;
    }

    internal string Read(Stream source, Span<byte> buffer, int length)
    {
        LastLineEnds = default;
        source.Position = Offset;
        var input = buffer[..source.ReadAtLeast(buffer[..length], length, throwOnEndOfStream: false)];
        Interlocked.Add(ref _offset, input.Length);
        if (input.IsEmpty) return "";

        if (_discardingLine)
        {
            int end = input.IndexOf((byte)'\n');
            if (end < 0) return "";
            input = input[(end + 1)..];
            CommittedOffset = Offset - input.Length;
            _discardingLine = false;
        }

        int completeLength = input.LastIndexOf((byte)'\n') + 1;
        if (completeLength == 0)
        {
            if (_pendingLength + input.Length <= MaxPendingBytes)
            {
                if (!input.IsEmpty)
                {
                    _pending ??= new byte[MaxPendingBytes];
                    input.CopyTo(_pending.AsSpan(_pendingLength));
                    _pendingLength += input.Length;
                }
            }
            else
            {
                _pendingLength = 0;
                _discardingLine = true;
            }
            return "";
        }

        Span<byte> complete = input[..completeLength];
        string text;
        if (_pendingLength > 0)
        {
            // Join the bytes before decoding so split UTF-8 characters survive.
            var joined = new byte[_pendingLength + completeLength];
            _pending.AsSpan(0, _pendingLength).CopyTo(joined);
            complete.CopyTo(joined.AsSpan(_pendingLength));
            text = Decode(joined, CommittedOffset == 0);
        }
        else text = Decode(complete, CommittedOffset == 0);

        input = input[completeLength..];
        CommittedOffset = Offset - input.Length;
        _discardingLine = input.Length > MaxPendingBytes;
        _pendingLength = _discardingLine ? 0 : input.Length;
        if (_pendingLength > 0)
        {
            _pending ??= new byte[MaxPendingBytes];
            input.CopyTo(_pending);
        }
        return text;
    }

    private string Decode(ReadOnlySpan<byte> bytes, bool firstBlock)
    {
        LastChunkOffset = CommittedOffset;
        if (firstBlock && bytes.StartsWith(Encoding.UTF8.Preamble))
        {
            LastChunkOffset += Encoding.UTF8.Preamble.Length;
            bytes = bytes[Encoding.UTF8.Preamble.Length..];
        }
        var ends = new int[bytes.Count((byte)'\n')];
        int start = 0;
        for (int i = 0; i < ends.Length; i++)
        {
            start += bytes[start..].IndexOf((byte)'\n') + 1;
            ends[i] = start;
        }
        LastLineEnds = ends;
        return Encoding.UTF8.GetString(bytes);
    }
}

internal static class BgiLogFileIdentity
{
    private const int CheckBytes = 128;

    internal static string Read(FileStream stream)
    {
        var handle = stream.SafeFileHandle;
        const int fileIdInfo = 18;
        if (OperatingSystem.IsWindows() && GetFileInformationByHandleEx(handle, fileIdInfo, out var id, 24))
            return $"{id.Volume:X16}{id.Low:X16}{id.High:X16}";
        return $"{File.GetCreationTimeUtc(handle).Ticks:X16}";
    }

    // File IDs survive an in-place truncate. Sample the beginning and the end of the
    // consumed prefix to distinguish ordinary appends from truncate-and-rewrite.
    internal static string Fingerprint(FileStream stream, long offset)
    {
        if (offset <= 0) return "";
        int first = (int)Math.Min(CheckBytes, offset);
        int last = (int)Math.Min(CheckBytes, offset - first);
        Span<byte> sample = stackalloc byte[first + last];
        stream.Position = 0;
        if (stream.ReadAtLeast(sample[..first], first, throwOnEndOfStream: false) != first) return "";
        if (last > 0)
        {
            stream.Position = offset - last;
            if (stream.ReadAtLeast(sample[first..], last, throwOnEndOfStream: false) != last) return "";
        }
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(sample, hash);
        return Convert.ToHexString(hash[..16]);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileId(ulong Volume, ulong Low, ulong High);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileId info, uint bytes);
}
