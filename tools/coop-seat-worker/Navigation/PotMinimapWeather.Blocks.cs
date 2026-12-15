using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class PotMinimapWeather
{
    // Both images are already north-up and at the same scale. Translating
    // each search ROI by the tile offset makes every peak a vote on the
    // same centre coordinates. No per-tile angle or circle fit is needed.
    internal static bool MatchBlocks(Mat high, Mat data, Mat mask, Mat scores, out Point target)
    {
        target = default;
        int width = data.Width, height = data.Height;
        int side = Math.Min(width, height) * 2 / 5;
        if (side < 12 || high.Width < width || high.Height < height) return false;
        Span<Point> peaks = stackalloc Point[4];
        int count = 0;
        using var weakest = new Mat();
        for (int i = 0; i < 4; i++)
        {
            int left = (i % 2) * (width / 2) + width / 20;
            int top = (i / 2) * (height / 2) + height / 20;
            var block = new Rect(left, top, side, side);
            using var visible = new Mat(mask, block);
            if (Cv2.CountNonZero(visible) < side * side * .25) continue;
            using var tile = new Mat(data, block);
            Cv2.MeanStdDev(tile, out _, out var deviation, visible);
            if (deviation.Val0 < 2) continue;

            using var area = new Mat(high, new Rect(left, top,
                high.Width - width + side, high.Height - height + side));
            using var result = new Mat();
            Cv2.MatchTemplate(area, tile, result, TemplateMatchModes.CCoeffNormed, visible);
            Cv2.PatchNaNs(result, -1);
            Cv2.MinMaxLoc(result, out _, out double score, out _, out var peak);
            if (!double.IsFinite(score) || score is < .32 or > 1.005) continue;
            peaks[count++] = peak;
            if (count == 1)
            {
                result.CopyTo(scores);
                result.CopyTo(weakest);
            }
            else
            {
                Cv2.Add(scores, result, scores);
                Cv2.Min(result, weakest, weakest);
            }
        }

        if (count < 2) return false;
        // Suppress one occluded quadrant while retaining competing peaks
        // for the ordinary ambiguity test and the layer checks in Find.
        if (count == 4) Cv2.AddWeighted(scores, 1, weakest, -.65, 0, scores);
        scores.ConvertTo(scores, MatType.CV_32FC1, 1d / (count == 4 ? 3.35 : count));
        Cv2.MinMaxLoc(scores, out _, out double best, out _, out target);
        int support = 0;
        for (int i = 0; i < count; i++)
            if (peaks[i].DistanceTo(target) <= 2) support++;
        return support >= 3 || support == 2 && best >= (count == 2 ? .69 : .54);
    }
}
