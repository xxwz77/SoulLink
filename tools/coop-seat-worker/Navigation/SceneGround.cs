using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Display only. The camera and visible extent never participate in navigation.
internal sealed partial class SceneGround : IDisposable
{
    // Same normal-zoom approximation as the 8b96 ObstacleScan.GroundProfile.
    // Its coordinates are in the 320 x 200 centre crop, not the minimap.
    private const int Width = 320, Height = 200, Center = Width / 2, DefaultFeet = 166;
    private const double Back = 4.5, Focal = 253, SpanY = 122, Reach = 12;
    private static readonly Rect Crop = new(320, 140, Width * 4, Height * 4);
    private readonly Mat _small = new(), _smooth = new(), _gray = new();
    private readonly List<Point> _line = new(96);
    private readonly int[] _limits = new int[Width / 8];
    private WorldPoint _here;
    private double _heading, _displayHeading, _span = SpanY;
    private int _feet;
    private long _stamp, _feetAt;

    internal int FeetY => Crop.Y + 4 * (_feet > 0 ? _feet : DefaultFeet);
    internal int SpanPixels => (int)Math.Round(4 * _span);
    internal double ViewHeading(double fallback) => _feet > 0 ? _displayHeading : fallback;
    internal bool Clipped { get; private set; }

    internal void Reset()
    {
        _feet = 0;
        _span = SpanY;
        _flowFeet = 0;
        _candidate = null;
        Array.Clear(_limits);
        Clipped = false;
    }

    public void Dispose()
    {
        _small.Dispose();
        _smooth.Dispose();
        _gray.Dispose();
        _reference.Dispose();
        _mask.Dispose();
    }

    internal Point[] Project(Mat frame, WorldPoint here, WorldPoint[] path, double heading, long now)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3 ||
            !double.IsFinite(heading) || !double.IsFinite(here.X) || !double.IsFinite(here.Y) ||
            path.Length < 2)
        {
            Reset();
            return [];
        }
        heading = Math.IEEERemainder(heading, 360);
        double turn = SeatVision.AngleDifference(heading, _displayHeading);
        if (_feet != 0 && (now - _stamp is <= 0 or > 350 || here.DistanceTo(_here) > 5 || Math.Abs(turn) > 8))
            Reset();

        using var crop = new Mat(frame, Crop);
        Cv2.Resize(crop, _small, new Size(Width, Height), interpolation: InterpolationFlags.Area);
        Cv2.CvtColor(_small, _gray, ColorConversionCodes.BGR2GRAY);
        int detected = FootRow(_gray.AsSpan<byte>());
        if (detected < 0)
        {
            Reset();
            return [];
        }
        // Retain a stable shoe line through individual strides. A missing leg
        // on a new view falls back to the normal third-person framing.
        if (detected > 0) _feetAt = now;
        int target = detected > 0 ? detected : DefaultFeet;
        // The sector reader quantizes the view to five degrees. Filter only
        // an isolated bin change. A real pan must not drag the old line.
        _displayHeading = _feet != 0 && Math.Abs(turn) <= 5
            ? _displayHeading + turn * Math.Clamp((now - _stamp) / 250d, .25, .65) : heading;
        if (_feet == 0) _feet = target;
        else if ((detected > 0 || now - _feetAt > 350) && Math.Abs(target - _feet) > 3)
            _feet += Math.Clamp((target - _feet) / 3, -3, 3);
        _here = here;
        _heading = heading;
        _stamp = now;
        Cv2.Blur(_small, _smooth, new Size(5, 5));
        FindLimits(_smooth.AsSpan<Vec3b>());
        var (sin, cos) = Math.SinCos(_displayHeading * Math.PI / 180);
        TrackPlane(sin, cos, detected > 0);
        return Trace(path, sin, cos);
    }

    // Follow a supported vertical silhouette down from the torso. Horizontal
    // seams and the far scene are deliberately excluded from the shoe fit.
    private static int FootRow(ReadOnlySpan<byte> gray)
    {
        int bottom = 0, torso = 0, filled = 0, visible = 0;
        for (int y = 85; y <= 190; y += 5)
        {
            int edges = 0, outside = 0;
            for (int row = y; row < y + 5; row++)
            for (int x = -60; x <= 60; x++)
            {
                if (Math.Abs(x) is > 12 and <= 35) continue;
                int i = row * Width + Center + x;
                if (y >= 140 && gray[i] is > 5 and < 250) visible++;
                int across = Math.Abs(gray[i - 2] - gray[i + 2]);
                if (across < 22 || across <= Math.Abs(gray[i - 2 * Width] - gray[i + 2 * Width])) continue;
                if (Math.Abs(x) <= 12) edges++;
                else outside++;
            }
            if (y >= 180) filled += edges;
            // Compare to the surrounding texture to avoid following blades
            // of grass, foliage or paving seams to the bottom of the image.
            if (edges < 7 || 2 * edges <= outside) continue;
            if (y < 125) torso++;
            else if (y <= 130 || y - bottom <= 6) bottom = y + 5;
        }
        // A torso filling the entire lower crop invalidates the normal zoom.
        if (filled >= 137 || visible < 100) return -1;
        return torso >= 3 && bottom >= 135 ? Math.Clamp(bottom, 140, 180) : 0;
    }

    // Scan from the feet outward. A coherent material break can shorten the
    // view. No boundary, especially a skyline, may move the perspective plane.
    private void FindLimits(ReadOnlySpan<Vec3b> pixels)
    {
        const int far = 76;
        Span<int> edges = stackalloc int[Width / 8];
        edges.Fill(far);
        for (int col = 1; col < edges.Length - 1; col++)
        {
            int x = 8 * col + 4;
            if (Math.Abs(x - Center) < 32) continue;
            for (int y = _feet - 9; y >= far; y -= 2)
            {
                int i = y * Width + x;
                var floor = pixels[i + 5 * Width];
                int step = Contrast(floor, pixels[i - 4 * Width]);
                if (step < 35 || Contrast(floor, pixels[i + 13 * Width]) > step * .55 ||
                    Contrast(floor, pixels[i - 11 * Width]) < step * .75) continue;
                edges[col] = y + 4;
                break;
            }
        }
        // The avatar occupies the middle. Interpolate only a verge observed
        // on both sides. A lone wall on the left cannot shorten the centre.
        int left = Median(edges[13], edges[14], edges[15]);
        int right = Median(edges[24], edges[25], edges[26]);
        for (int col = 1; col < edges.Length - 1; col++)
        {
            int limit = col is >= 16 and <= 23
                ? left > far && right > far && Math.Abs(left - right) <= 36
                    ? left + (right - left) * (col - 15) / 9 : far
                : Median(edges[col - 1], edges[col], edges[col + 1]);
            // Clip a newly exposed edge immediately. Open the view gradually
            // when the far side appears to reconnect on the next frame.
            _limits[col] = limit + Math.Max(0, (_limits[col] - limit) * 2 / 3 - 2);
        }
    }

    private static int Median(int a, int b, int c) =>
        Math.Clamp(c, Math.Min(a, b), Math.Max(a, b));

    // Prefer changes in colour over a uniform lighting change from a shadow.
    private static int Contrast(Vec3b a, Vec3b b)
    {
        int blue = a.Item0 - b.Item0, green = a.Item1 - b.Item1, red = a.Item2 - b.Item2;
        int high = Math.Max(blue, Math.Max(green, red)), low = Math.Min(blue, Math.Min(green, red));
        return Math.Max(high - low, Math.Max(high, -low) / 2);
    }

    private Point[] Trace(ReadOnlySpan<WorldPoint> path, double sin, double cos)
    {
        _line.Clear();
        Clipped = false;
        double remaining = Reach - _here.DistanceTo(path[0]);
        double previousX = 0, previousY = 0;
        for (int i = 1; i < path.Length; i++)
        {
            var a = path[i - 1];
            var b = path[i];
            double length = a.DistanceTo(b);
            if (!double.IsFinite(length) || !(remaining > 0))
            {
                Clipped = true;
                break;
            }
            if (length < 1e-6) continue;
            double ux = (b.X - a.X) / length, uy = (b.Y - a.Y) / length;
            if (ux * previousX + uy * previousY < -.5)
            {
                Clipped = true;
                break;
            }
            previousX = ux;
            previousY = uy;
            double visible = Math.Min(length, remaining);
            int steps = (int)Math.Ceiling(visible / .16);
            for (int j = _line.Count == 0 ? 0 : 1; j <= steps; j++)
            {
                double t = visible / length * j / steps;
                double dx = _here.X - a.X - (b.X - a.X) * t;
                double dy = _here.Y - a.Y - (b.Y - a.Y) * t;
                double forward = dx * cos + dy * sin;
                double side = dy * cos - dx * sin;
                // Never join across a hidden interval or draw a return leg
                // after the line passed behind the camera or over a verge.
                if (forward < -1e-6)
                {
                    if (_line.Count == 0 && i == 1 && forward >= -1) continue;
                    Clipped = true;
                    return Result();
                }
                double x = Center + Focal * side / (Back + forward);
                double y = _feet - _span * forward / (Back + forward);
                if (x is < 12 or >= Width - 12 || y < _limits[(int)x / 8])
                {
                    Clipped = true;
                    return Result();
                }
                var pixel = new Point(Crop.X + (int)Math.Round(4 * x), Crop.Y + (int)Math.Round(4 * y));
                if (_line.Count == 0 || _line[^1] != pixel) _line.Add(pixel);
            }
            remaining -= length;
            if (remaining < 0)
            {
                Clipped = true;
                break;
            }
        }
        return Result();
    }

    private Point[] Result() => _line.Count < 2 ? [] : _line.ToArray();
}
