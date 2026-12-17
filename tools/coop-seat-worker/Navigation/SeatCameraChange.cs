using OpenCvSharp;

namespace SoulLink.CoopSeat;

// A stationary turn changes the opening on the minimap without moving its
// terrain. Keep the original annulus for every stroke, including tiny trims
// that would barely change the previous frame.
internal sealed class SeatCameraChange
{
    private const int Angles = 144, Width = Angles / 4, Rings = 10;
    private const double Step = 360d / Angles;
    private static readonly Point[] Samples = BuildSamples();
    private readonly byte[] before = new byte[Angles * Rings];

    internal SeatCameraChange(Mat frame) => Sample(frame, before);

    private static Point[] BuildSamples()
    {
        var center = SeatVision.MiniMapCenter;
        var points = new Point[Angles * Rings];
        for (int a = 0; a < Angles; a++)
        {
            var (sin, cos) = Math.SinCos(a * Math.Tau / Angles);
            for (int i = 0; i < Rings; i++)
            {
                int radius = 24 + i * 5;
                points[a * Rings + i] = new(center.X + (int)Math.Round(radius * cos),
                    center.Y + (int)Math.Round(radius * sin));
            }
        }
        return points;
    }

    private static void Sample(Mat frame, Span<byte> light)
    {
        for (int i = 0; i < Samples.Length; i++)
        {
            var p = Samples[i];
            var pixel = frame.At<Vec3b>(p.Y, p.X);
            light[i] = (byte)((pixel.Item0 + 2 * pixel.Item1 + pixel.Item2) / 4);
        }
    }

    internal double? Heading(Mat frame, double original, double expected, out bool singleEdge)
    {
        singleEdge = false;
        Span<byte> now = stackalloc byte[Angles * Rings];
        Sample(frame, now);
        Span<int> rays = stackalloc int[Angles];
        Span<bool> obscured = stackalloc bool[Angles];
        Span<int> differences = stackalloc int[Rings];
        for (int a = 0; a < Angles; a++)
        {
            for (int i = 0; i < Rings; i++)
            {
                int n = a * Rings + i;
                differences[i] = now[n] - before[n];
            }
            // A change must extend over most radii. Discard isolated bright
            // markers and preserve the sign of the weaker, darkening wedge.
            differences.Sort();
            obscured[a] = differences[3] > 65 || differences[6] < -65 || differences[7] - differences[2] > 60;
            rays[a] = obscured[a] ? 0 : differences[3] > 0 ? differences[3] : Math.Min(0, differences[6]);
        }
        Span<int> sorted = stackalloc int[Angles];
        rays.CopyTo(sorted);
        sorted.Sort();
        int offset = sorted[Angles / 2];
        if (Math.Abs(offset) > 4) return null;
        // Stretch weak contrast above the noise floor, clipping strong edges
        // so they cannot dominate the two angular windows.
        for (int a = 0; a < Angles; a++)
        {
            int delta = rays[a] - offset;
            rays[a] = obscured[a] ? 0 : Math.Sign(delta) * Math.Clamp(Math.Abs(delta) - 3, 0, 5);
        }
        if (FindWedge(rays, obscured, -1) is not double old ||
            Math.Abs(SeatVision.AngleDifference(old, original)) > 20) return null;
        double? axis = FindWedge(rays, obscured, 1);
        if (axis == null)
        {
            axis = FromVisibleEdge(rays, obscured);
            singleEdge = axis != null;
        }
        if (axis is not double current ||
            Math.Abs(SeatVision.AngleDifference(current, expected)) > (singleEdge ? 18 : 28) ||
            Math.Abs(SeatVision.AngleDifference(current, old)) < 80) return null;
        return current;
    }

    // Search both directions from a radial edge into the bright region. A
    // 90-degree cone puts its axis 45 degrees inward. Only infer a missing
    // boundary if the samples at that boundary show actual interference.
    private static double? FromVisibleEdge(ReadOnlySpan<int> rays, ReadOnlySpan<bool> obscured)
    {
        double? result = null;
        for (int edge = 0; edge < Angles; edge++)
        for (int direction = -1; direction <= 1; direction += 2)
        {
            int Index(int offset) => (edge + direction * offset + Angles) % Angles;
            if (rays[edge] < 3 || rays[Index(-1)] > 1 || obscured[Index(-1)]) continue;
            int clear = 0, masked = 0, support = 0, spill = 0;
            for (int i = 0; i < 5; i++)
            {
                if (rays[Index(i)] >= 3 && rays[Index(-1 - i)] <= 1 && !obscured[Index(-1 - i)]) clear++;
                if (obscured[Index(Width - 1 - i)] && obscured[Index(Width + i)]) masked++;
            }
            if (clear < 4 || masked < 3) continue;
            for (int i = 0; i < Angles; i++)
            {
                if (rays[Index(i)] < 3) continue;
                if (i < Width) support++;
                else spill++;
            }
            if (support < 24 || spill > 4) continue;
            double axis = ((edge + direction * (Width - 1) * .5 + Angles) * Step) % 360;
            if (result is double other && Math.Abs(SeatVision.AngleDifference(axis, other)) > Step) return null;
            result = axis;
        }
        return result;
    }

    private static double? FindWedge(ReadOnlySpan<int> rays, ReadOnlySpan<bool> obscured, int sign)
    {
        int total = 0, sum = 0;
        for (int i = 0; i < Angles; i++)
        {
            int vote = Math.Max(0, sign * rays[i]);
            total += vote;
            if (i < Width) sum += vote;
        }
        int best = sum, start = 0;
        for (int i = 1; i < Angles; i++)
        {
            sum += Math.Max(0, sign * rays[(i + Width - 1) % Angles]) - Math.Max(0, sign * rays[i - 1]);
            if (sum > best) { best = sum; start = i; }
        }
        if (best < Width * 3 || total - best > 25) return null;
        // Both edges must be visible. Reject a broad lighting change or a
        // narrow icon that only lights the middle of the window.
        int left = 0, right = 0;
        for (int i = 0; i < 5; i++)
        {
            int outsideLeft = (start - 1 - i + Angles) % Angles;
            int outsideRight = (start + Width + i) % Angles;
            // A masked sample is unknown, not evidence for a dark exterior.
            if (!obscured[outsideLeft] && sign * rays[outsideLeft] <= 1 &&
                sign * rays[(start + i) % Angles] >= 2) left++;
            if (!obscured[outsideRight] && sign * rays[outsideRight] <= 1 &&
                sign * rays[(start + Width - 1 - i) % Angles] >= 2) right++;
        }
        if (left < 3 || right < 3) return null;
        return ((start + (Width - 1) * .5) * Step) % 360;
    }
}
