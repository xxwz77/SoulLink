using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Use the same BGR probes for zoom and pan. Sample only the central terrain
// so that moving the slider or opening a map label cannot dominate the result.
internal static class TeleportMotion
{
    internal static Vec3b[]? Sample(Mat? frame, bool lowContrast = false)
    {
        if (frame == null || frame.Empty() || frame.Width < 200 || frame.Height < 200 ||
            frame.Type() != MatType.CV_8UC3) return null;

        int columns = lowContrast ? 8 : 4, rows = lowContrast ? 6 : 3;
        var result = new Vec3b[columns * rows];
        for (int row = 0; row < rows; row++)
        {
            double v = lowContrast ? .22 + row * (.56 / 5) : (28 + row * 22) / 100.0;
            int y = (int)(frame.Height * v);
            for (int col = 0; col < columns; col++)
            {
                double u = lowContrast ? .20 + col * (.60 / 7) : (col + 1) / 5.0;
                result[row * columns + col] = frame.At<Vec3b>(y, (int)(frame.Width * u));
            }
        }
        return result;
    }

    internal static int Threshold(int ground, bool underground) =>
        underground ? Math.Max(1, (int)(ground / 3.04)) : ground;

    internal static bool Flat(Vec3b[] samples, int range)
    {
        if (samples.Length == 0) return false;
        for (int channel = 0; channel < 3; channel++)
        {
            int lo = 255, hi = 0;
            foreach (var pixel in samples)
            {
                int value = channel == 0 ? pixel.Item0 : channel == 1 ? pixel.Item1 : pixel.Item2;
                lo = Math.Min(lo, value);
                hi = Math.Max(hi, value);
                if (hi - lo > range) return false;
            }
        }
        return true;
    }

    internal static int CloseCount(Vec3b[] a, Vec3b[] b, int threshold)
    {
        if (a.Length != b.Length) throw new ArgumentException("地图采样网格不一致。");
        int count = 0;
        for (int index = 0; index < a.Length; index++)
        {
            var left = a[index];
            var right = b[index];
            int diff = Math.Max(Math.Abs(left.Item0 - right.Item0), Math.Abs(left.Item1 - right.Item1));
            if (diff <= threshold && Math.Abs(left.Item2 - right.Item2) <= threshold) count++;
        }
        return count;
    }
}
