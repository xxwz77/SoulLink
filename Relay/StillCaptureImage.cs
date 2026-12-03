using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace SoulLink.Relay;

internal enum StillCaptureStatus { NoFrame, Ready, Blank, Protected, DesktopUnavailable, BackendUnavailable, EncodedBlank }

internal static class StillCaptureImage
{
    internal readonly record struct Pixels(byte[]? Bgra, int Width = 0, int Height = 0,
        StillCaptureStatus Status = StillCaptureStatus.NoFrame);

    internal readonly record struct Result(StillCaptureStatus Status, byte[]? Jpeg = null, int Width = 0, int Height = 0);

    private static readonly Lazy<ImageCodecInfo> JpegCodec = new(() => Array.Find(ImageCodecInfo.GetImageEncoders(),
        codec => codec.FormatID == ImageFormat.Jpeg.Guid) ?? throw new InvalidOperationException("找不到 JPEG 编码器"));

    internal static Result Capture(Func<Pixels> primary, Func<Pixels>? fallback, Func<bool> sameDesktop,
        int quality, CancellationToken ct, bool preferFallback = false)
    {
        var status = StillCaptureStatus.NoFrame;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var result = TryCapture(primary);
            if (result.Status is StillCaptureStatus.Protected or StillCaptureStatus.DesktopUnavailable) return result;
            if (preferFallback && fallback != null)
            {
                var preferred = TryCapture(fallback);
                if (preferred.Status is StillCaptureStatus.Ready or StillCaptureStatus.Protected or StillCaptureStatus.DesktopUnavailable)
                    return preferred;
                Remember(preferred.Status);
            }
            if (result.Status == StillCaptureStatus.Ready) return result;
            Remember(result.Status);
            if (result.Status == StillCaptureStatus.BackendUnavailable) break;
        }
        if (!preferFallback && fallback != null)
        {
            var alternative = TryCapture(fallback);
            if (alternative.Status is StillCaptureStatus.Ready or StillCaptureStatus.Protected or StillCaptureStatus.DesktopUnavailable)
                return alternative;
            Remember(alternative.Status);
        }
        return new(status);

        Result TryCapture(Func<Pixels> grab)
        {
            ct.ThrowIfCancellationRequested();
            if (!sameDesktop()) return new(StillCaptureStatus.DesktopUnavailable);
            var pixels = grab();
            ct.ThrowIfCancellationRequested();
            if (!sameDesktop()) return new(StillCaptureStatus.DesktopUnavailable);
            if (pixels.Status is StillCaptureStatus.Protected or StillCaptureStatus.DesktopUnavailable || pixels.Bgra == null)
                return new(pixels.Status);
            if (!HasValidSize(pixels.Bgra, pixels.Width, pixels.Height)) return new(StillCaptureStatus.NoFrame);
            if (!HasColor(pixels.Bgra)) return new(StillCaptureStatus.Blank);
            var jpeg = EncodeOpaqueJpeg(pixels.Bgra, pixels.Width, pixels.Height, Math.Clamp(quality, 30, 95));
            if (jpeg == null) return new(StillCaptureStatus.NoFrame);
            if (!HasJpegColor(jpeg))
            {
                // A real but very faint pixel can disappear in JPEG quantization. Retry without altering the pixels.
                ct.ThrowIfCancellationRequested();
                jpeg = EncodeOpaqueJpeg(pixels.Bgra, pixels.Width, pixels.Height, 100);
                if (jpeg == null || !HasJpegColor(jpeg)) return new(StillCaptureStatus.EncodedBlank);
            }
            ct.ThrowIfCancellationRequested();
            if (!sameDesktop()) return new(StillCaptureStatus.DesktopUnavailable);
            return new(StillCaptureStatus.Ready, jpeg, pixels.Width, pixels.Height);
        }

        void Remember(StillCaptureStatus observed)
        {
            if (observed == StillCaptureStatus.EncodedBlank || status == StillCaptureStatus.NoFrame ||
                observed == StillCaptureStatus.Blank && status != StillCaptureStatus.EncodedBlank) status = observed;
        }
    }

    internal static bool HasColor(byte[] bgra)
    {
        // The desktop is opaque. Ignore alpha and keep every nonzero RGB value, including isolated dark pixels.
        foreach (uint pixel in MemoryMarshal.Cast<byte, uint>(bgra.AsSpan()))
            if ((pixel & 0x00ff_ffff) != 0) return true;
        return false;
    }

    private static bool HasJpegColor(byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg, writable: false);
        using var bitmap = new Bitmap(stream);
        var bits = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var row = new byte[bitmap.Width * 4];
            for (int y = 0; y < bitmap.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(bits.Scan0, y * bits.Stride), row, 0, row.Length);
                if (HasColor(row)) return true;
            }
            return false;
        }
        finally { bitmap.UnlockBits(bits); }
    }

    internal static byte[]? EncodeOpaqueJpeg(byte[] bgra, int width, int height, int quality)
    {
        if (!HasValidSize(bgra, width, height)) return null;
        try
        {
            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            var bits = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                int rowBytes = width * 4;
                if (bits.Stride == rowBytes) Marshal.Copy(bgra, 0, bits.Scan0, bgra.Length);
                else for (int y = 0; y < height; y++)
                    Marshal.Copy(bgra, y * rowBytes, IntPtr.Add(bits.Scan0, y * bits.Stride), rowBytes);
            }
            finally { bitmap.UnlockBits(bits); }
            using var stream = new MemoryStream();
            using var options = new EncoderParameters(1);
            options.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
            bitmap.Save(stream, JpegCodec.Value, options);
            return stream.ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ExternalException) { return null; }
    }

    private static bool HasValidSize(byte[] bgra, int width, int height) =>
        width > 0 && height > 0 && (long)width * height == bgra.Length / 4 && bgra.Length % 4 == 0;
}
