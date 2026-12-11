using System;
using System.Buffers.Binary;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SoulLink.Services;

internal static class CoopRoleImage
{
    internal const int MaxPngBytes = 128 * 1024;
    private const int MaxSourceBytes = 8 * 1024 * 1024;
    private const int MaxWidth = 640;
    private const int MaxHeight = 256;

    internal static byte[] ReadFile(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is 0 or > MaxSourceBytes)
            throw new ArgumentException("请选择 8 MB 以内的游戏昵称截图。");

        BitmapSource bitmap;
        try { bitmap = Decode(stream); }
        catch (Exception error) when (IsImageError(error))
        {
            throw new ArgumentException("无法读取截图，请选择有效的 PNG、JPG 或 BMP 文件。", error);
        }

        return Encode(bitmap);
    }

    internal static BitmapSource? Preview(byte[]? png)
    {
        if (png is not { Length: >= 33 and <= MaxPngBytes } || !HasPngHeader(png)) return null;
        try
        {
            using var stream = new MemoryStream(png!, writable: false);
            return Decode(stream);
        }
        catch (Exception error) when (error is ArgumentException || IsImageError(error)) { return null; }
    }

    internal static byte[]? NormalizePng(byte[]? png) => Preview(png) is { } bitmap ? Encode(bitmap) : null;

    private static byte[] Encode(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var png = new MemoryStream();
        encoder.Save(png);
        if (png.Length > MaxPngBytes)
            throw new ArgumentException("截图编码后超过 128 KB，请只截取游戏昵称区域。");
        return png.ToArray();
    }

    internal static bool HasPngHeader(ReadOnlySpan<byte> png) => png.Length >= 33 &&
        png[..8].SequenceEqual((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]) &&
        BinaryPrimitives.ReadUInt32BigEndian(png.Slice(8, 4)) == 13 &&
        png.Slice(12, 4).SequenceEqual("IHDR"u8) &&
        BinaryPrimitives.ReadUInt32BigEndian(png.Slice(16, 4)) is > 0 and <= MaxWidth &&
        BinaryPrimitives.ReadUInt32BigEndian(png.Slice(20, 4)) is > 0 and <= MaxHeight;

    private static BitmapSource Decode(Stream stream)
    {
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder or BmpBitmapDecoder) || decoder.Frames.Count != 1)
            throw new FileFormatException();
        var frame = decoder.Frames[0];
        int width = frame.PixelWidth;
        int height = frame.PixelHeight;
        if (width is <= 0 or > MaxWidth || height is <= 0 or > MaxHeight)
            throw new ArgumentException("请只截取游戏昵称区域，图片宽度最多 640 像素、高度最多 256 像素。");
        var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        bitmap.CopyPixels(pixels, stride, 0);
        var snapshot = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        snapshot.Freeze();
        return snapshot;
    }

    private static bool IsImageError(Exception error) => error is IOException or NotSupportedException or
        InvalidOperationException or System.Runtime.InteropServices.COMException;
}
