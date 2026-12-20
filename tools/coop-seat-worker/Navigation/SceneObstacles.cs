using OpenCvSharp;

namespace SoulLink.CoopSeat;

// All screen coordinates refer to the clean 1920x1080 input. Gaps are fractions
// of the same projected strip as Coverage, not proof that either side is safe.
internal sealed record SceneObstacle(Point[] Contour, Rect Bounds, double Coverage,
    double LeftGap, double RightGap, double Confidence)
{
    internal bool OnPath => Coverage > 0;
    internal int Support { get; init; }
    internal double Parallax { get; init; } // residual pixels at 1:5 scale
}

// Per navigation run. No camera/input control, map writes or capture of its own.
internal sealed partial class SceneObstacles : IDisposable
{
    private const int Scale = 5, Width = 240, Height = 136;
    private static readonly Rect Crop = new(360, 250, Width * Scale, Height * Scale);
    private Mat? previous;
    private long last;
    private Track[] tracks = [];
    private sealed record Track(Rect Box, int Support, double Parallax, double Confidence, long At, bool Confirmed);
    private sealed record Shape(Point[] Outline, Rect Box, int Left, int Right);

    internal void Reset()
    {
        previous?.Dispose();
        previous = null;
        tracks = [];
        last = 0;
    }

    public void Dispose() => Reset();

    internal SceneObstacle[] Observe(Mat frame, Point[] path, long now, int feetY = 804, int spanPixels = 488)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3)
        {
            Reset();
            return [];
        }
        if (feetY is < 700 or > 900) feetY = 804;
        if (spanPixels is < 300 or > 700) spanPixels = 488;
        using var roi = new Mat(frame, Crop);
        using var small = new Mat();
        using var gray = new Mat();
        Cv2.Resize(roi, small, new Size(Width, Height), interpolation: InterpolationFlags.Area);
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
        var result = new List<(Shape Shape, Track Track)>();
        if (previous != null && now - last is > 0 and <= 480)
        {
            bool aiming = CenterReticle(frame);
            Flow[]? flow = null;
            var shapes = Shapes(gray, feetY, spanPixels);
            if (aiming) shapes.RemoveAll(s => s.Box.Left < Width / 2);
            foreach (var shape in shapes)
            {
                var box = shape.Box;
                if (result.Any(r => Matches(r.Shape.Box, box))) continue;
                // A short pause can retain an already measured object only when
                // the same outline and its actual pixels are still present.
                var held = tracks.FirstOrDefault(t => t.Confirmed && now - t.At <= 340 && Matches(t.Box, box));
                if (held != null)
                {
                    using var a = new Mat(previous, box);
                    using var b = new Mat(gray, box);
                    if (Cv2.Norm(a, b, NormTypes.L1) / Area(box) < 2.5)
                    {
                        result.Add((shape, held with { Box = box }));
                        continue;
                    }
                }

                flow ??= Measure(gray, previous, shapes);
                if (Foreground(shape, flow, now, out var oldBox) is not { } seen) continue;
                // Require two consecutive baselines. A scene cut, a single
                // moving spark or a stale observation cannot start a warning.
                bool confirmed = tracks.Any(t => Matches(t.Box, oldBox));
                result.Add((shape, seen with { Confirmed = confirmed }));
            }
        }
        gray.CopyTo(previous ??= new Mat());
        last = now;
        tracks = result.Select(r => r.Track).ToArray();
        result.RemoveAll(r => !r.Track.Confirmed);
        if (result.Count == 0) return [];
        return result.Select(r => Describe(r.Shape, r.Track, result, path, feetY, spanPixels))
            .OrderByDescending(o => o.Coverage).ThenByDescending(o => o.Bounds.Bottom).ToArray();
    }

    private static int Area(Rect r) => r.Width * r.Height;
    private static bool Matches(Rect a, Rect b) =>
        Area(a & b) >= .66 * Math.Max(Area(a), Area(b));

    private static int ScreenX(int x) => Crop.X + x * Scale + Scale / 2;
    private static int ScreenY(int y) => Crop.Y + y * Scale + Scale / 2;

    // Over-the-shoulder views move the actor to the left of the normal body
    // mask. A small neutral reticle can only suppress evidence, never add it.
    private static bool CenterReticle(Mat frame)
    {
        int core = 0, ring = 0;
        for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
        {
            var c = frame.At<Vec3b>(540 + dy, 960 + dx);
            if (Math.Min(c.Item0, Math.Min(c.Item1, c.Item2)) < 195) return false;
            core += c.Item1;
            if (dx != 0 || dy != 0) ring += frame.At<Vec3b>(540 + 8 * dy, 960 + 8 * dx).Item1;
        }
        return core / 9 - ring / 8 > 22;
    }

    private static SceneObstacle Describe(Shape shape, Track evidence,
        List<(Shape Shape, Track Track)> all, Point[] path, int feetY, int spanPixels)
    {
        var contour = Array.ConvertAll(shape.Outline, p => new Point(ScreenX(p.X), ScreenY(p.Y)));
        int foot = ScreenY(shape.Box.Bottom - 1);
        // A conservative local strip, widening towards the camera. The
        // reference line supplies its axis only, never an absolute width.
        double half = 325 * Math.Clamp(1 - (feetY - foot) / (double)spanPixels, .3, 1);
        double center = Axis(path, foot);
        double left = center - half, right = center + half;
        double start = ScreenX(shape.Left), end = ScreenX(shape.Right);
        double coverage = Math.Max(0, Math.Min(right, end) - Math.Max(left, start));
        foreach (var (other, _) in all)
        {
            if (other == shape || Math.Abs(other.Box.Bottom - shape.Box.Bottom) > 16) continue;
            if (other.Left < shape.Left) left = Math.Max(left, ScreenX(other.Right));
            if (other.Right > shape.Right) right = Math.Min(right, ScreenX(other.Left));
        }
        double Ratio(double pixels) => Math.Clamp(pixels / (2 * half), 0, 1);
        return new(contour, Cv2.BoundingRect(contour), Ratio(coverage), Ratio(start - left),
            Ratio(right - end), evidence.Confidence) { Support = evidence.Support, Parallax = evidence.Parallax };
    }

    private static double Axis(Point[] path, int y)
    {
        if (path.Length == 0) return 960;
        for (int i = 1; i < path.Length; i++)
        {
            var a = path[i - 1];
            var b = path[i];
            if (a.Y >= y && b.Y <= y && a.Y != b.Y)
                return a.X + (b.X - a.X) * ((double)(a.Y - y) / (a.Y - b.Y));
        }
        return path.MinBy(p => Math.Abs(p.Y - y)).X;
    }

    // The crop already omits minimap, party, buttons and bottom HUD. Keep
    // the avatar, sweeping cloak and hovering companion out of both images.
    private static bool Visible(int x, int y) =>
        x >= 4 && x < Width - 4 && y >= 4 && y < Height - 4 &&
        Math.Abs(x - Width / 2) > (y < 60 ? 52 : y < 108 ? 32 : 21);

    private static List<Shape> Shapes(Mat gray, int feetY, int spanPixels)
    {
        using var edges = new Mat();
        Cv2.GaussianBlur(gray, edges, new Size(3, 3), .7);
        Cv2.Canny(edges, edges, 26, 62);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(edges, edges, MorphTypes.Close, kernel);
        var lines = Cv2.FindContoursAsArray(edges, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        List<Shape> shapes = [];
        var pixels = gray.AsSpan<byte>();
        foreach (var line in lines)
        {
            if (line.Length < 4) continue;
            var box = Cv2.BoundingRect(line);
            int w = box.Width, h = box.Height;
            // Only trace a bounded face contacting the lower part of the view.
            // Never close a shape across an actor, a UI mask or the crop.
            int foot = ScreenY(box.Bottom - 1);
            if (w < 10 || h < 10 || w > h * 3.6 || h > w * 6 || box.Bottom is < 76 or > 124 ||
                foot < feetY - .38 * spanPixels || foot > feetY + 28 ||
                box.Left < 5 || box.Right > Width - 5 || box.Top < 5 ||
                box.Left < Width / 2 && box.Right > Width / 2 ||
                Cv2.ContourArea(line) < .46 * w * h || line.Length > (w + h) * 4) continue;
            if (!HasFace(pixels, line, box, out int left, out int right)) continue;
            var outline = Cv2.ApproxPolyDP(line, 1.1, true);
            if (outline.Length is >= 4 and <= 36) shapes.Add(new(outline, box, left, right));
        }
        // Prefer the outer silhouette over a second trace of its inside edge.
        return shapes.OrderByDescending(s => Area(s.Box)).Take(10).ToList();
    }

    private static bool HasFace(ReadOnlySpan<byte> gray, Point[] line, Rect box, out int left, out int right)
    {
        Span<int> lo = stackalloc int[Height], hi = stackalloc int[Height], bottom = stackalloc int[Width];
        lo.Fill(Width);
        hi.Fill(-1);
        bottom.Fill(-1);
        left = Width;
        right = -1;
        // CHAIN_APPROX_SIMPLE stores the ends of each 8-connected run.
        // Expand only plausible components, without a second raster mask.
        var p = line[^1];
        foreach (var end in line)
        {
            int sx = Math.Sign(end.X - p.X), sy = Math.Sign(end.Y - p.Y);
            int count = Math.Max(Math.Abs(end.X - p.X), Math.Abs(end.Y - p.Y));
            for (int i = 0; i < count; i++)
            {
                if (!Visible(p.X, p.Y)) return false;
                lo[p.Y] = Math.Min(lo[p.Y], p.X);
                hi[p.Y] = Math.Max(hi[p.Y], p.X);
                bottom[p.X] = Math.Max(bottom[p.X], p.Y);
                p = new(p.X + sx, p.Y + sy);
            }
            if (p != end) return false;
        }
        int sides = 0, baseHits = 0;
        for (int y = box.Top + 1; y < box.Bottom; y++)
        {
            int a = lo[y], b = hi[y];
            if (y >= box.Bottom - box.Height / 3)
            {
                left = Math.Min(left, a);
                right = Math.Max(right, b);
            }
            if (b - a >= box.Width * .38 && Math.Abs(a - lo[y - 1]) <= 2 && Math.Abs(b - hi[y - 1]) <= 2 &&
                Math.Abs(gray[y * Width + a - 2] - gray[y * Width + a + 2]) >= 13 &&
                Math.Abs(gray[y * Width + b - 2] - gray[y * Width + b + 2]) >= 13) sides++;
        }
        for (int x = box.Left; x < box.Right; x++)
        {
            int y = bottom[x];
            if (y >= box.Bottom - Math.Max(3, box.Height / 5) &&
                Math.Abs(gray[(y - 2) * Width + x] - gray[(y + 3) * Width + x]) >= 14) baseHits++;
        }
        return sides >= box.Height * .42 && baseHits >= box.Width * .35 && right - left >= 7;
    }
}
