using System.Buffers.Binary;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Match the complete text silhouette, regardless of screenshot padding, polarity or scale.
internal static class TextTemplate
{
    internal static double Score(Mat region, byte[] png, int minHeight, int maxHeight)
    {
        if (png.Length is < 33 or > 131072 || !png.AsSpan(0, 8).SequenceEqual((ReadOnlySpan<byte>)[137,80,78,71,13,10,26,10]) ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16)) is 0 or > 640 ||
            BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20)) is 0 or > 256 ||
            minHeight < 1 || maxHeight < minHeight || maxHeight > region.Height) return 0;
        using var source = Cv2.ImDecode(png, ImreadModes.Grayscale);
        if (source.Empty()) return 0;
        using var ink = Mask(source);
        using var live = Mask(region);
        var a = Cv2.BoundingRect(ink);
        var b = Cv2.BoundingRect(live);
        if (a.Width < 3 || a.Height < 5 || b.Height < minHeight || b.Height > maxHeight ||
            Math.Abs((double)a.Width * b.Height / a.Height - b.Width) > Math.Max(5, b.Width * 0.18)) return 0;
        using var glyphs = new Mat(ink, a);
        using var scaled = glyphs.Resize(b.Size, interpolation: InterpolationFlags.Linear);
        if (scaled.Mean().Val0 > 250 || live.Mean().Val0 < 0.1) return 0;
        using var scores = new Mat();
        Cv2.MatchTemplate(live, scaled, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double best);
        return double.IsFinite(best) ? best : 0;
    }

    private static Mat Mask(Mat gray)
    {
        using var smooth = gray.GaussianBlur(new Size(3, 3), 0.65);
        var mask = smooth.Threshold(0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        if (mask.Mean().Val0 > 127) Cv2.BitwiseNot(mask, mask);
        return mask;
    }
}
