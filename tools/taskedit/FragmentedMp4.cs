using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SoulLink.TaskEdit;

// Single H.264 video track in the ISO BMFF byte-stream format used by MSE.
internal static class FragmentedMp4
{
    internal const int Timescale = H264ArrivalClock.Timescale;
    private const uint TrackId = 1;

    internal readonly record struct Sample(byte[] Data, uint Duration, bool Key);

    internal static byte[] Initialization(AvcAccessUnit avc)
    {
        using var stream = new MemoryStream(1024);
        var w = new Boxes(stream);
        w.Box("ftyp", () =>
        {
            w.Bytes("isom"u8);
            w.U32(0x200);
            w.Bytes("isomiso6avc1mp41"u8);
        });
        w.Box("moov", () =>
        {
            w.Full("mvhd", 0, 0, () =>
            {
                w.Zeros(8);
                w.U32(1000);
                w.U32(0);
                w.U32(0x10000);
                w.U16(0x100);
                w.Zeros(10);
                w.IdentityMatrix();
                w.Zeros(24);
                w.U32(TrackId + 1);
            });
            w.Box("trak", () =>
            {
                w.Full("tkhd", 0, 3, () =>
                {
                    w.Zeros(8);
                    w.U32(TrackId);
                    w.Zeros(24);
                    w.IdentityMatrix();
                    w.U32((uint)avc.Width << 16);
                    w.U32((uint)avc.Height << 16);
                });
                w.Box("mdia", () => WriteMedia(w, avc));
            });
            w.Box("mvex", () => w.Full("trex", 0, 0, () =>
            {
                w.U32(TrackId);
                w.U32(1);
                w.Zeros(12);
            }));
        });
        return stream.ToArray();
    }

    private static void WriteMedia(Boxes w, AvcAccessUnit avc)
    {
        w.Full("mdhd", 0, 0, () =>
        {
            w.Zeros(8);
            w.U32(Timescale);
            w.U32(0);
            w.U16(0x55C4); // und
            w.U16(0);
        });
        w.Full("hdlr", 0, 0, () =>
        {
            w.U32(0);
            w.Bytes("vide"u8);
            w.Zeros(12);
            w.Bytes("Video\0"u8);
        });
        w.Box("minf", () =>
        {
            w.Full("vmhd", 0, 1, () => w.Zeros(8));
            w.Box("dinf", () => w.Full("dref", 0, 0, () =>
            {
                w.U32(1);
                w.Full("url ", 0, 1, () => { });
            }));
            w.Box("stbl", () =>
            {
                w.Full("stsd", 0, 0, () =>
                {
                    w.U32(1);
                    w.Box("avc1", () => WriteAvcSampleEntry(w, avc));
                });
                w.Full("stts", 0, 0, () => w.U32(0));
                w.Full("stsc", 0, 0, () => w.U32(0));
                w.Full("stsz", 0, 0, () => w.Zeros(8));
                w.Full("stco", 0, 0, () => w.U32(0));
            });
        });
    }

    private static void WriteAvcSampleEntry(Boxes w, AvcAccessUnit avc)
    {
        w.Zeros(6);
        w.U16(1); // data_reference_index
        w.Zeros(16);
        w.U16(avc.Width);
        w.U16(avc.Height);
        w.U32(0x480000);
        w.U32(0x480000);
        w.U32(0);
        w.U16(1);
        w.Zeros(32);
        w.U16(0x18);
        w.U16(0xFFFF);
        w.Box("avcC", () =>
        {
            w.U8(1);
            w.Bytes(avc.Sps.AsSpan(1, 3));
            w.U8(0xFF); // Four-byte NAL sizes.
            w.U8(0xE1);
            w.U16(avc.Sps.Length);
            w.Bytes(avc.Sps);
            w.U8(1);
            w.U16(avc.Pps.Length);
            w.Bytes(avc.Pps);
            if (AvcAccessUnit.HasExtendedProfile(avc.Sps[1]))
            {
                w.U8(0xFC | avc.Chroma);
                w.U8(0xF8 | avc.LumaBitsMinus8);
                w.U8(0xF8 | avc.ChromaBitsMinus8);
                w.U8(0);
            }
        });
    }

    // The caller streams sample data immediately after this moof and mdat header.
    internal static byte[] FragmentHeader(uint sequence, ulong decodeTime, IReadOnlyList<Sample> samples, int payloadBytes)
    {
        using var stream = new MemoryStream(104 + 12 * samples.Count);
        var w = new Boxes(stream);
        long dataOffsetAddress = 0;
        w.Box("moof", () =>
        {
            w.Full("mfhd", 0, 0, () => w.U32(sequence));
            w.Box("traf", () =>
            {
                w.Full("tfhd", 0, 0x020000, () => w.U32(TrackId)); // default-base-is-moof
                w.Full("tfdt", 1, 0, () => w.U64(decodeTime));
                w.Full("trun", 0, 0x000701, () =>
                {
                    w.U32((uint)samples.Count);
                    dataOffsetAddress = stream.Position;
                    w.U32(0);
                    foreach (Sample sample in samples)
                    {
                        w.U32(sample.Duration);
                        w.U32((uint)sample.Data.Length);
                        w.U32(sample.Key ? 0x02000000u : 0x01010000u);
                    }
                });
            });
        });
        w.PatchU32(dataOffsetAddress, (uint)stream.Length + 8);
        w.U32((uint)payloadBytes + 8);
        w.Bytes("mdat"u8);
        return stream.ToArray();
    }

    private sealed class Boxes(MemoryStream stream)
    {
        internal void Box(string name, Action content)
        {
            long start = stream.Position;
            Span<byte> type = stackalloc byte[4];
            Encoding.ASCII.GetBytes(name, type);
            U32(0);
            Bytes(type);
            content();
            PatchU32(start, (uint)(stream.Position - start));
        }

        internal void Full(string name, uint version, uint flags, Action content) => Box(name, () =>
        {
            U32((version << 24) | flags);
            content();
        });

        internal void PatchU32(long address, uint value)
        {
            long position = stream.Position;
            stream.Position = address;
            U32(value);
            stream.Position = position;
        }

        internal void IdentityMatrix()
        {
            U32(0x10000);
            Zeros(12);
            U32(0x10000);
            Zeros(12);
            U32(0x40000000);
        }

        internal void Bytes(ReadOnlySpan<byte> value) => stream.Write(value);

        internal void Zeros(int count)
        {
            Span<byte> bytes = stackalloc byte[count];
            bytes.Clear();
            Bytes(bytes);
        }

        internal void U8(int value) => stream.WriteByte((byte)value);

        internal void U16(int value)
        {
            Span<byte> bytes = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)value);
            Bytes(bytes);
        }

        internal void U32(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            Bytes(bytes);
        }

        internal void U64(ulong value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
            Bytes(bytes);
        }
    }
}
