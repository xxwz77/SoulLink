using System;
using System.Numerics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace SoulLink.Services;

internal static class NativeRdpDib
{
    internal const int MaxBytes = 16 * 1024 * 1024;

    // Packed CF_DIB starts at the info header. GlobalSize can include unused trailing bytes.
    internal static int ValidLength(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 40 or > MaxBytes) return 0;
        int header = ReadInt32LittleEndian(data);
        if (header is not (40 or 108 or 124) || header > data.Length) return 0;

        int width = ReadInt32LittleEndian(data[4..]);
        long rows = Math.Abs((long)ReadInt32LittleEndian(data[8..]));
        int bits = ReadUInt16LittleEndian(data[14..]);
        uint compression = ReadUInt32LittleEndian(data[16..]);
        if (width <= 0 || rows == 0 || ReadUInt16LittleEndian(data[12..]) != 1 ||
            bits is not (1 or 4 or 8 or 16 or 24 or 32) || compression is not (0 or 3)) return 0;

        // V5 profile offsets would refer to data outside the image, possibly a linked file.
        if (header == 124 && (ReadUInt32LittleEndian(data[56..]) is 0x4C494E4B or 0x4D424544 ||
                              ReadUInt64LittleEndian(data[112..]) != 0)) return 0;

        int offset = header;
        if (compression == 3) // BI_BITFIELDS: RGB masks follow a 40-byte header, or live inside V4/V5.
        {
            if (bits is not (16 or 32)) return 0;
            if (header == 40) offset += 12;
            if (data.Length < offset) return 0;
            uint used = 0;
            for (int i = 40; i < (header == 40 ? 52 : 56); i += 4)
            {
                uint mask = ReadUInt32LittleEndian(data[i..]);
                if (i == 52 && mask == 0) continue; // optional alpha
                if (mask == 0 || (mask & used) != 0 || (bits == 16 && mask > ushort.MaxValue)) return 0;
                uint shifted = mask >> BitOperations.TrailingZeroCount(mask);
                if ((shifted & (shifted + 1L)) != 0) return 0;
                used |= mask;
            }
        }

        uint colors = ReadUInt32LittleEndian(data[32..]);
        uint maxColors = bits <= 8 ? 1u << bits : 256;
        if (colors == 0 && bits <= 8) colors = maxColors;
        if (colors > maxColors || ReadUInt32LittleEndian(data[36..]) > colors) return 0;
        offset += (int)colors * 4;

        long stride = ((long)width * bits + 31) / 32 * 4;
        if (rows > (data.Length - offset) / stride) return 0;
        int pixels = (int)(rows * stride);
        uint declared = ReadUInt32LittleEndian(data[20..]);
        if (declared != 0 && declared != pixels) return 0;

        // Only shortened indexed palettes need a per-pixel check. Ignore padding bits and bytes.
        if (bits <= 8 && colors < maxColors)
        {
            for (int row = offset; row < offset + pixels; row += (int)stride)
            {
                for (int bit = 0; bit < width * bits; bit += bits)
                {
                    int value = data[row + bit / 8] >> (8 - bits - bit % 8);
                    if ((value & (maxColors - 1)) >= colors) return 0;
                }
            }
        }
        return offset + pixels;
    }
}
