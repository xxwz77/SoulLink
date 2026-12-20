using System;
using SoulLink.Services;
using static System.Buffers.Binary.BinaryPrimitives;
using static SoulLink.Services.NativeRdpClipboardData;

var text = System.Text.Encoding.Unicode.GetBytes("剪贴板\r\n第二行 🐈");
if (ValidLength(UnicodeText, text, false) != text.Length ||
    ValidLength(UnicodeText, [..text, 0, 0, 5, 5], true) != text.Length ||
    ValidLength(UnicodeText, text, true) != -1 || ValidLength(UnicodeText, [1], false) != -1 ||
    ValidLength(UnicodeText, [0, 0xd8], false) != -1 || ValidLength(UnicodeText, [0, 0], false) != -1 ||
    ValidLength(UnicodeText, new byte[TextLimit + 2], false) != -1 || ValidLength(15, text, false) != -1)
    throw new InvalidOperationException("CF_UNICODETEXT length, termination or surrogate validation");
Console.WriteLine("PASS  Unicode text, multiline, surrogate pairs, termination, length and unsupported format");

static byte[] Dib(int length, int width, int height, ushort bits, int header = 40, uint compression = 0)
{
    var data = new byte[length];
    WriteInt32LittleEndian(data, header);
    WriteInt32LittleEndian(data.AsSpan(4), width);
    WriteInt32LittleEndian(data.AsSpan(8), height);
    WriteUInt16LittleEndian(data.AsSpan(12), 1);
    WriteUInt16LittleEndian(data.AsSpan(14), bits);
    WriteUInt32LittleEndian(data.AsSpan(16), compression);
    return data;
}

static void Check(string name, ReadOnlySpan<byte> data, int expected = 0)
{
    int actual = NativeRdpDib.ValidLength(data);
    if (actual != expected) throw new InvalidOperationException($"{name}: expected {expected}, got {actual}");
}

var rgb = Dib(64, 2, -2, 24);
Array.Fill(rgb, (byte)0xCC, 56, 8);
Check("top-down, DWORD stride, discard allocation tail", rgb, 56);
for (int n = 0; n < 56; n++) Check("truncated", rgb.AsSpan(0, n));
rgb[20] = 16;
Check("declared pixel bytes", rgb, 56);
rgb[20] = 24;
Check("declared size includes tail", rgb);
Check("bottom-up", Dib(64, 2, 3, 32), 64);
Check("RGB555", Dib(48, 3, 1, 16), 48);
Check("invalid width", Dib(64, -1, 1, 32));
Check("invalid height", Dib(64, 1, 0, 32));
Check("extreme dimensions", Dib(64, int.MaxValue, int.MinValue, 32));
Check("invalid bits", Dib(64, 1, 1, 12));
Check("unknown header", Dib(64, 1, 1, 24, 44));
Check("short V5", Dib(64, 1, 1, 24, 124));
Check("compressed", Dib(64, 1, 1, 24, compression: 5));
rgb[12] = 2;
rgb[20] = 0;
Check("invalid planes", rgb);

Check("monochrome", Dib(56, 33, 1, 1), 56);
Check("default palette", Dib(1068, 1, 1, 8), 1068);
var indexed = Dib(52, 3, 1, 4);
indexed[32] = 2;
indexed[48] = 0x10;
indexed[49] = 0x1F;
Check("short palette, ignore unused nibble", indexed, 52);
indexed[48] = 0x12;
Check("palette index out of range", indexed);
WriteUInt32LittleEndian(indexed.AsSpan(32), uint.MaxValue);
Check("oversized palette", indexed);

var fields = Dib(56, 2, 1, 16, compression: 3);
WriteUInt32LittleEndian(fields.AsSpan(40), 0xF800);
WriteUInt32LittleEndian(fields.AsSpan(44), 0x07E0);
WriteUInt32LittleEndian(fields.AsSpan(48), 0x001F);
Check("external RGB565 masks", fields, 56);
for (int n = 40; n < 56; n++) Check("short bitfields", fields.AsSpan(0, n));
fields[48] = 0x3F;
Check("overlapping masks", fields);
fields[48] = 0x15;
Check("discontiguous mask", fields);

var v5 = Dib(128, 1, -1, 32, 124, 3);
v5[42] = v5[45] = v5[48] = v5[55] = 0xFF;
Check("inline RGBA masks", v5, 128);
v5[112] = 124;
Check("profile reference", v5);
v5[0] = 108;
Check("V4 inline masks", v5, 112);

var limit = Dib(NativeRdpDib.MaxBytes + 1, (NativeRdpDib.MaxBytes - 40) / 4, 1, 32);
Check("limit", limit.AsSpan(0, NativeRdpDib.MaxBytes), NativeRdpDib.MaxBytes);
Check("oversized input", limit);
Console.WriteLine("Native RDP CF_DIB checks passed.");
