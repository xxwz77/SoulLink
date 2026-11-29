using System;
using System.IO;

namespace SoulLink.TaskEdit;

/// <summary>Writes one HLS MPEG-TS segment from complete Annex-B H.264 access units in decode order.</summary>
internal sealed class HlsTransportStream
{
    private const int PacketSize = 188;
    private const int PacketPayloadSize = PacketSize - 4;
    private const int ProgramMapPid = 0x1000;
    private const int VideoPid = 0x0100;
    private const long TimestampMask = (1L << 33) - 1;
    private const long ProgramClockInterval = 9_000;
    private const long DecodeLead = 9_000;
    private const long MaxClockGap = 5 * 90_000;

    private static readonly byte[] ProgramAssociation = WithCrc([
        0x00, 0xb0, 13, 0x00, 0x01, 0xc1, 0x00, 0x00,
        0x00, 0x01, (byte)(0xe0 | (ProgramMapPid >> 8)), (byte)(ProgramMapPid & 0xff)
    ]);
    private static readonly byte[] ProgramMap = WithCrc([
        0x02, 0xb0, 18, 0x00, 0x01, 0xc1, 0x00, 0x00,
        (byte)(0xe0 | (VideoPid >> 8)), (byte)(VideoPid & 0xff), 0xf0, 0x00,
        0x1b, (byte)(0xe0 | (VideoPid >> 8)), (byte)(VideoPid & 0xff), 0xf0, 0x00
    ]);

    private readonly MemoryStream _data = new();
    private int _associationCounter;
    private int _mapCounter;
    private int _videoCounter;
    private long? _lastClock;

    internal HlsTransportStream() { }

    internal HlsTransportStream(HlsTransportStream previous)
    {
        _associationCounter = previous._associationCounter;
        _mapCounter = previous._mapCounter;
        _videoCounter = previous._videoCounter;
    }

    internal void WriteFrame(byte[] annexB, long presentationTimestamp90Khz, bool keyFrame)
    {
        ArgumentNullException.ThrowIfNull(annexB);
        ArgumentOutOfRangeException.ThrowIfNegative(presentationTimestamp90Khz);
        if (annexB.Length == 0) throw new ArgumentException("Expected an Annex-B access unit.", nameof(annexB));
        if (!_lastClock.HasValue && !keyFrame) throw new InvalidOperationException("An HLS segment must begin with a key frame.");

        long clock = Math.Max(0, presentationTimestamp90Khz - DecodeLead);
        long previousClock = _lastClock ?? clock;
        bool clockDiscontinuity = clock < previousClock || clock - previousClock > MaxClockGap;
        if (!clockDiscontinuity)
        {
            // Idle streams can have sparse frames. Repeat the clock and tables between pictures.
            while (clock - previousClock > ProgramClockInterval)
            {
                previousClock += ProgramClockInterval;
                WriteTables();
                WriteClockPacket(previousClock);
                _lastClock = previousClock;
            }
        }

        bool writeClock = !_lastClock.HasValue || clockDiscontinuity || clock - previousClock >= ProgramClockInterval;
        if (writeClock)
        {
            WriteTables();
            _lastClock = clock;
        }

        ReadOnlySpan<byte> frame = annexB;
        int startCode = frame.IndexOf((ReadOnlySpan<byte>)[0x00, 0x00, 0x01]);
        int firstNal = startCode + 3;
        bool hasAud = startCode >= 0 && firstNal < frame.Length && (frame[firstNal] & 0x1f) == 9;
        Span<byte> header = stackalloc byte[20];
        long pesLength = 8L + (hasAud ? 0 : 6) + frame.Length;
        int packetLength = pesLength <= ushort.MaxValue ? (int)pesLength : 0;
        header[0] = 0x00;
        header[1] = 0x00;
        header[2] = 0x01;
        header[3] = 0xe0;
        header[4] = (byte)(packetLength >> 8);
        header[5] = (byte)packetLength;
        header[6] = 0x84; // Data alignment: the PES payload starts at the access unit boundary.
        header[7] = 0x80; // Only PTS is needed because the encoders do not reorder frames.
        header[8] = 5;
        WriteTimestamp(header[9..14], presentationTimestamp90Khz);
        if (!hasAud)
            ((ReadOnlySpan<byte>)[0x00, 0x00, 0x00, 0x01, 0x09, 0xf0]).CopyTo(header[14..]);

        byte flags = (byte)((keyFrame ? 0x40 : 0) | (writeClock ? 0x10 : 0) | (clockDiscontinuity ? 0x80 : 0));
        WriteVideoPackets(header[..(hasAud ? 14 : 20)], frame, flags, clock);
    }

    internal byte[] Finish() => _data.ToArray();

    private void WriteVideoPackets(ReadOnlySpan<byte> pesHeader, ReadOnlySpan<byte> frame, byte flags, long clock)
    {
        Span<byte> packet = stackalloc byte[PacketSize];
        bool firstPacket = true;
        do
        {
            int minimumAdaptation = (flags & 0x10) != 0 ? 8 : flags != 0 ? 2 : 0;
            int payloadCapacity = PacketPayloadSize - minimumAdaptation;
            int frameBytes = Math.Min(frame.Length, payloadCapacity - pesHeader.Length);
            int adaptationLength = PacketPayloadSize - pesHeader.Length - frameBytes;
            WritePacketHeader(packet, VideoPid, firstPacket, adaptationLength == 0 ? 0x10 : 0x30, _videoCounter++);
            WriteAdaptationField(packet.Slice(4, adaptationLength), flags, clock);
            Span<byte> payload = packet[(4 + adaptationLength)..];
            pesHeader.CopyTo(payload);
            frame[..frameBytes].CopyTo(payload[pesHeader.Length..]);
            _data.Write(packet);

            frame = frame[frameBytes..];
            pesHeader = default;
            flags = 0;
            firstPacket = false;
        } while (!frame.IsEmpty);
    }

    private void WriteTables()
    {
        WriteTable(0, ProgramAssociation, _associationCounter++);
        WriteTable(ProgramMapPid, ProgramMap, _mapCounter++);
    }

    private void WriteTable(int pid, ReadOnlySpan<byte> section, int counter)
    {
        Span<byte> packet = stackalloc byte[PacketSize];
        WritePacketHeader(packet, pid, true, 0x10, counter);
        packet[4] = 0; // Pointer to the PSI section.
        section.CopyTo(packet[5..]);
        packet[(5 + section.Length)..].Fill(0xff);
        _data.Write(packet);
    }

    private void WriteClockPacket(long clock)
    {
        Span<byte> packet = stackalloc byte[PacketSize];
        // Adaptation-only packets repeat the continuity counter of the preceding payload packet.
        WritePacketHeader(packet, VideoPid, false, 0x20, _videoCounter - 1);
        WriteAdaptationField(packet[4..], 0x10, clock);
        _data.Write(packet);
    }

    private static void WritePacketHeader(Span<byte> packet, int pid, bool unitStart, int adaptationControl, int counter)
    {
        packet[0] = 0x47;
        packet[1] = (byte)((unitStart ? 0x40 : 0) | (pid >> 8));
        packet[2] = (byte)pid;
        packet[3] = (byte)(adaptationControl | (counter & 0x0f));
    }

    private static void WriteAdaptationField(Span<byte> field, byte flags, long clock)
    {
        if (field.IsEmpty) return;
        field[0] = (byte)(field.Length - 1);
        if (field.Length == 1) return;
        field[1] = flags;
        field[2..].Fill(0xff);
        if ((flags & 0x10) == 0) return;

        // PCR uses the 90 kHz base with a zero 27 MHz extension.
        clock &= TimestampMask;
        field[2] = (byte)(clock >> 25);
        field[3] = (byte)(clock >> 17);
        field[4] = (byte)(clock >> 9);
        field[5] = (byte)(clock >> 1);
        field[6] = (byte)(((clock & 1) << 7) | 0x7e);
        field[7] = 0;
    }

    private static void WriteTimestamp(Span<byte> target, long timestamp)
    {
        timestamp &= TimestampMask;
        target[0] = (byte)(0x21 | ((timestamp >> 29) & 0x0e));
        target[1] = (byte)(timestamp >> 22);
        target[2] = (byte)(((timestamp >> 14) & 0xfe) | 1);
        target[3] = (byte)(timestamp >> 7);
        target[4] = (byte)(((timestamp << 1) & 0xfe) | 1);
    }

    private static byte[] WithCrc(byte[] section)
    {
        // CRC-32/MPEG-2 uses a non-reflected polynomial and no final XOR.
        uint crc = uint.MaxValue;
        foreach (byte value in section)
        {
            crc ^= (uint)value << 24;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc << 1) ^ ((crc & 0x80000000) == 0 ? 0u : 0x04c11db7u);
        }

        return [.. section, (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
    }
}
