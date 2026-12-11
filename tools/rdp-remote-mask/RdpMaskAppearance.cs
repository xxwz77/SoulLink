using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.RdpRemoteMask;

internal sealed record RdpMaskAppearance(int Rgb, string Text, byte[]? Jpeg = null, int TextRgb = RdpMaskAppearance.DefaultColor)
{
    internal const byte Renew = 1, RenewFrontend = 5, LegacyConfigure = 6, Configure = 7;
    internal const byte RenewManual = 8;
    internal const byte RenewFrontendPaint = 9;
    internal const byte ConfigureCached = 10, CachedImageUnavailable = 11;
    internal const byte RenewTransportPaint = 12;
    internal const byte RenewFast = 16, RenewFastFrontend = 17, RenewFastManual = 18, Painting = 19;
    internal const int PendingPaintLimitMilliseconds = 10_000;
    internal const int DefaultColor = -1;
    internal const int MaximumTextLength = 160;
    internal const int MaximumImageBytes = 2 * 1024 * 1024;
    private const int HeaderLength = 16;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal readonly record struct Renewal(bool FrontendOnly, bool Manual, bool Repaint);

    internal static byte WriteRenewal(bool frontendOnly, bool manual, bool repaint) => frontendOnly
        ? repaint ? RenewFrontendPaint : RenewFrontend
        : manual ? RenewManual : repaint ? RenewTransportPaint : Renew;

    internal static Renewal? ReadRenewal(byte command, bool version2) => command switch
    {
        Renew => new(false, false, false),
        RenewFrontend => new(true, false, false),
        RenewManual => new(false, true, false),
        RenewFrontendPaint => new(version2, false, version2),
        RenewTransportPaint when version2 => new(false, false, true),
        _ => null
    };

    internal static byte WriteFastRenewal(bool frontendOnly, bool manual) =>
        frontendOnly ? RenewFastFrontend : manual ? RenewFastManual : RenewFast;

    internal static Renewal? ReadFastRenewal(byte command) => command switch
    {
        RenewFast => new(false, false, false),
        RenewFastFrontend => new(true, false, false),
        RenewFastManual => new(false, true, false),
        _ => null
    };

    internal Task WriteAsync(Stream stream, CancellationToken ct) => WriteAsync(stream, Configure, Jpeg, ct);

    internal Task WriteCachedAsync(Stream stream, string digest, CancellationToken ct)
    {
        if (digest.Length != SHA256.HashSizeInBytes * 2) throw new InvalidDataException("遮罩图片引用无效。");
        foreach (char character in digest)
            if (!char.IsAsciiHexDigitUpper(character)) throw new InvalidDataException("遮罩图片引用无效。");
        return WriteAsync(stream, ConfigureCached, Convert.FromHexString(digest), ct);
    }

    private async Task WriteAsync(Stream stream, byte command, byte[]? payload, CancellationToken ct)
    {
        var text = Utf8.GetBytes(Text);
        int imageLength = payload?.Length ?? 0;
        if (!ValidHeader(Rgb, TextRgb, text.Length, imageLength) || Text.Length > MaximumTextLength)
            throw new InvalidDataException("遮罩样式超出允许范围。");

        byte[] header = new byte[1 + HeaderLength];
        header[0] = command;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), Rgb);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(5), text.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(9), imageLength);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(13), TextRgb);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (text.Length > 0) await stream.WriteAsync(text, ct).ConfigureAwait(false);
        if (payload is { Length: > 0 } image) await stream.WriteAsync(image, ct).ConfigureAwait(false);
    }

    internal static Task<RdpMaskAppearance> ReadAsync(Stream stream, CancellationToken ct, bool legacy = false) =>
        ReadAsync(stream, ct, legacy, cached: false);

    internal static async Task<(RdpMaskAppearance Style, string Digest)> ReadCachedAsync(Stream stream, CancellationToken ct)
    {
        var request = await ReadAsync(stream, ct, legacy: false, cached: true).ConfigureAwait(false);
        return (request with { Jpeg = null }, Convert.ToHexString(request.Jpeg!));
    }

    private static async Task<RdpMaskAppearance> ReadAsync(Stream stream, CancellationToken ct, bool legacy, bool cached)
    {
        byte[] header = new byte[legacy ? HeaderLength - sizeof(int) : HeaderLength];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int rgb = BinaryPrimitives.ReadInt32LittleEndian(header);
        int textLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        int imageLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        int textRgb = legacy ? DefaultColor : BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
        if (!ValidHeader(rgb, textRgb, textLength, imageLength) || cached && imageLength != SHA256.HashSizeInBytes)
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
