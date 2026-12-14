using System.Numerics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Match only the cyan silhouette in the centre of the normalized minimap.
internal static class SeatArrow
{
    private const int Side = 27;
    private const int Words = (Side * Side + 63) / 64;
    private const int Step = 5;
    private static readonly (ulong[] Bits, int Count)[] Shapes = Enumerable.Range(0, 360 / Step)
        .Select(i => Shape(i * Step)).ToArray();

    private static (ulong[], int) Shape(int degrees)
    {
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        var bits = new ulong[Words];
        int count = 0;
        for (int i = 0; i < Side * Side; i++)
        {
            double x = i % Side - 12.5, y = i / Side - 12.5;
            double ahead = x * cos + y * sin, across = Math.Abs(y * cos - x * sin);
            if (ahead > 11.5 - 1.9 * across || ahead < -5.2 - 0.38 * across) continue;
            bits[i / 64] |= 1UL << (i % 64);
            count++;
        }
        return (bits, count);
    }

    internal static double? Heading(Mat frame)
    {
        var map = SeatVision.MiniMap;
        int left = map.X + map.Width / 2 - Side / 2, top = map.Y + map.Height / 2 - Side / 2;
        if (frame.Width < left + Side || frame.Height < top + Side || frame.Type() != MatType.CV_8UC3) return null;
        Span<ulong> mask = stackalloc ulong[Words];
        mask.Clear();
        int count = 0;
        for (int i = 0; i < Side * Side; i++)
        {
            var p = frame.At<Vec3b>(top + i / Side, left + i % Side);
            if (p.Item0 < 210 || p.Item1 < 180 || p.Item2 > 85) continue;
            mask[i / 64] |= 1UL << (i % 64);
            count++;
        }
        if (count < 120 || count > 350) return null;
        Span<double> scores = stackalloc double[360 / Step];
        int best = 0;
        for (int i = 0; i < Shapes.Length; i++)
        {
            var (bits, area) = Shapes[i];
            int overlap = 0;
            for (int j = 0; j < Words; j++)
                overlap += BitOperations.PopCount(bits[j] & mask[j]);
            scores[i] = 2.0 * overlap / (area + count);
            if (scores[i] > scores[best]) best = i;
        }
        if (scores[best] < 0.8) return null;
        // Reject ambiguous rear corners, without penalizing adjacent angles.
        for (int i = 0; i < scores.Length; i++)
            if (Math.Abs(SeatVision.AngleDifference(i * Step, best * Step)) > 25 &&
                scores[best] - scores[i] < 0.025) return null;
        return best * Step;
    }
}
