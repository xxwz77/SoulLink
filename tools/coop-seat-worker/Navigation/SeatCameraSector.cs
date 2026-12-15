using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Read the translucent camera field of view outside the player marker.
// A candidate needs two radial edges and a brighter interior across the annulus.
internal static class SeatCameraSector
{
    private const int AngleCount = 72;
    private const int DegreesPerAngle = 360 / AngleCount;
    private const int HalfSector = 45 / DegreesPerAngle;
    private static readonly int[] Radii = [24, 30, 37, 44, 51, 59, 67, 75];
    private static readonly Point[] Samples = MakeSamples();

    internal static double? Heading(Mat frame)
    {
        var map = SeatVision.MiniMap;
        int cx = map.X + map.Width / 2, cy = map.Y + map.Height / 2;
        if (frame.Type() != MatType.CV_8UC3 || frame.Width <= cx + Radii[^1] || frame.Height <= cy + Radii[^1])
            return null;

        Span<float> light = stackalloc float[AngleCount * Radii.Length];
        for (int i = 0; i < Samples.Length; i++)
        {
            var point = Samples[i];
            var pixel = frame.At<Vec3b>(cy + point.Y, cx + point.X);
            light[i] = (pixel.Item0 + 2 * pixel.Item1 + pixel.Item2) * .25f;
        }

        Span<float> scores = stackalloc float[AngleCount];
        int best = 0;
        for (int direction = 0; direction < AngleCount; direction++)
        {
            scores[direction] = Score(light, direction);
            if (scores[direction] > scores[best]) best = direction;
        }
        if (scores[best] < 7) return null;
        for (int i = 0; i < scores.Length; i++)
        {
            int separation = Math.Abs(i - best);
            if (Math.Min(separation, AngleCount - separation) > 4 && scores[best] - scores[i] < 2.25f)
                return null;
        }
        return best * DegreesPerAngle;
    }

    private static float Score(ReadOnlySpan<float> light, int direction)
    {
        int near = 0, far = 0;
        float total = 0;
        for (int radius = 0; radius < Radii.Length; radius++)
        {
            float left = .5f * (At(light, radius, direction - HalfSector + 1) + At(light, radius, direction - HalfSector + 2) -
                At(light, radius, direction - HalfSector - 1) - At(light, radius, direction - HalfSector - 2));
            float right = .5f * (At(light, radius, direction + HalfSector - 1) + At(light, radius, direction + HalfSector - 2) -
                At(light, radius, direction + HalfSector + 1) - At(light, radius, direction + HalfSector + 2));
            float middle = .5f * (At(light, radius, direction - 2) + At(light, radius, direction + 2));
            float outside = .5f * (At(light, radius, direction - HalfSector - 2) + At(light, radius, direction + HalfSector + 2));
            float edge = Math.Min(left, right);
            if (edge < 5 || middle < outside + 4) continue;
            if (radius < Radii.Length / 2) near++;
            else far++;
            total += Math.Min(edge, 28);
        }
        return near >= 2 && far >= 2 && near + far >= 5 ? total / Radii.Length : 0;
    }

    private static float At(ReadOnlySpan<float> light, int radius, int angle) =>
        light[radius * AngleCount + (angle + AngleCount) % AngleCount];

    private static Point[] MakeSamples()
    {
        var points = new Point[Radii.Length * AngleCount];
        for (int angle = 0; angle < AngleCount; angle++)
        {
            var (sin, cos) = Math.SinCos(angle * Math.Tau / AngleCount);
            for (int radius = 0; radius < Radii.Length; radius++)
                points[radius * AngleCount + angle] = new Point((int)Math.Round(Radii[radius] * cos),
                    (int)Math.Round(Radii[radius] * sin));
        }
        return points;
    }
}
