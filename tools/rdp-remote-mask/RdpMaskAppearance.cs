using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.RdpRemoteMask;

internal sealed record RdpMaskAppearance(int Rgb, string Text, byte[]? Jpeg = null, int TextRgb = RdpMaskAppearance.DefaultColor)
{
    internal const byte LegacyConfigure = 6, Configure = 7;
    internal const int DefaultColor = -1;
    internal const int MaximumTextLength = 160;
    internal const int MaximumImageBytes = 2 * 1024 * 1024;
    private const int HeaderLength = 16;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal async Task WriteAsync(Stream stream, CancellationToken ct)
    {
        var text = Utf8.GetBytes(Text);
        int imageLength = Jpeg?.Length ?? 0;
        if (!ValidHeader(Rgb, TextRgb, text.Length, imageLength) || Text.Length > MaximumTextLength)
            throw new InvalidDataException("遮罩样式超出允许范围。");

        byte[] header = new byte[1 + HeaderLength];
        header[0] = Configure;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), Rgb);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(5), text.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(9), imageLength);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(13), TextRgb);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (text.Length > 0) await stream.WriteAsync(text, ct).ConfigureAwait(false);
        if (Jpeg is { Length: > 0 } image) await stream.WriteAsync(image, ct).ConfigureAwait(false);
    }

    internal static async Task<RdpMaskAppearance> ReadAsync(Stream stream, CancellationToken ct, bool legacy = false)
    {
        byte[] header = new byte[legacy ? HeaderLength - sizeof(int) : HeaderLength];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int rgb = BinaryPrimitives.ReadInt32LittleEndian(header);
        int textLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        int imageLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        int textRgb = legacy ? DefaultColor : BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
        if (!ValidHeader(rgb, textRgb, textLength, imageLength))
            throw new InvalidDataException("遮罩样式超出允许范围。");

        byte[] textBytes = new byte[textLength];
        await stream.ReadExactlyAsync(textBytes, ct).ConfigureAwait(false);
        string text;
        try { text = Utf8.GetString(textBytes); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("遮罩文字编码无效。", ex); }
        if (text.Length > MaximumTextLength) throw new InvalidDataException("遮罩文字超出允许范围。");

        byte[]? image = imageLength == 0 ? null : new byte[imageLength];
        if (image != null) await stream.ReadExactlyAsync(image, ct).ConfigureAwait(false);
        return new(rgb, text, image, textRgb);
    }

    private static bool ValidHeader(int color, int textColor, int textLength, int imageLength) =>
        color is >= DefaultColor and <= 0xFFFFFF && textColor is >= DefaultColor and <= 0xFFFFFF &&
        textLength is >= 0 and <= MaximumTextLength * 4 &&
        imageLength is >= 0 and <= MaximumImageBytes;
}
