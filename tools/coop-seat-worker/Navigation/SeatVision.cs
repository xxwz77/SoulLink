using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal enum SeatMotion { Normal, Climbing, Flying }

internal sealed class SeatVision(string bgiRoot) : GameTemplates(bgiRoot)
{
    internal static readonly Rect MiniMap = new(62, 19, 212, 212);
    internal static readonly Rect TeleportButton = new(1440, 960, 100, 120);
    internal static readonly Rect MapPointList = new(1270, 100, 66, 880);
    private static readonly Rect MotionKeys = new(1570, 1010, 200, 70);

    private readonly Mat _miniMapMask = CreateMiniMapMask();

    private readonly GameHud _hud = new();
    private readonly Mat _teleportLabel = GameVision.Load("RecognitionObject", "TeleportLabel.png");

    internal bool CanTeleport(IGameFrame game, Mat frame) => FindTeleportAction(game, frame) != null;

    // The tracking action has a similar pin. Click only the independently
    // recognized label on the same row in the normalized game client.
    internal Point? FindTeleportAction(IGameFrame game, Mat frame)
    {
        if (Find(frame, "GoTeleport.png", TeleportButton, minimum: 0.82) is not { } pin) return null;
        var area = new Rect(1600, 971, 174, 80);
        var label = GameVision.Match(frame, _teleportLabel, area, 0.82);
        if (label == null)
        {
            var words = game.ReadText(frame, area);
            if (string.Concat(words.Select(w => w.Text)).Replace(" ", "") != "传送" ||
                words.Any(w => w.Width <= 0 || w.Height <= 0 || w.X < area.X || w.Y < area.Y ||
                    w.X + w.Width > area.Right || w.Y + w.Height > area.Bottom)) return null;
            label = new Point((words.Min(w => w.X) + words.Max(w => w.X + w.Width)) / 2,
                (words.Min(w => w.Y) + words.Max(w => w.Y + w.Height)) / 2);
        }
        return Math.Abs(label.Value.Y - pin.Y) <= 20 ? label : null;
    }

    internal Point? WaypointBesidePlayer(Mat frame, Point projected)
    {
        // The cyan player arrow can obscure the left edge of an unlocked waypoint.
        // Check the visible half, its blue core and the adjacent arrow separately.
        var area = new Rect(projected.X - 21, projected.Y - 31, 43, 63);
        if (MapMarker(frame, area, statue: false, locked: false, playerOverlap: true) is not { } hit ||
            Math.Abs(hit.X - projected.X) > 5 || Math.Abs(hit.Y - projected.Y) > 6)
            return null;

        using var arrow = new Mat(frame, new Rect(hit.X - 20, hit.Y - 14, 15, 26));
        using var mask = new Mat();
        Cv2.InRange(arrow, new Scalar(190, 168, 0), new Scalar(255, 255, 75), mask);
        if (Cv2.CountNonZero(mask) < 80) return null;

        using var core = new Mat(frame, new Rect(hit.X, hit.Y - 9, 7, 12));
        using var hsv = core.CvtColor(ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(96, 100, 110), new Scalar(120, 255, 255), mask);
        return Cv2.CountNonZero(mask) >= 15 ? hit : null;
    }

    internal static bool WaypointSelectionRing(Mat frame, Point projected)
    {
        if (projected.X is < 80 or > 1370 || projected.Y is < 100 or > 985) return false;

        for (int dy = -8; dy <= 8; dy++)
        for (int dx = -5; dx <= 5; dx++)
        {
            Point center = new(projected.X + dx, projected.Y + dy);
            if (!HasWhiteDot(frame, center)) continue;

            // Compare the pale ring to both sides of its edge on each ray.
            // This also identifies the ring over snow and the cyan player arrow.
            int hits = 0, quadrantHits = 0;
            for (int i = 0; i < 48; i++)
            {
                var (sin, cos) = Math.SinCos(i * Math.PI / 24);
                Vec3b Pixel(int radius) => frame.At<Vec3b>(center.Y + (int)Math.Round(radius * sin),
                    center.X + (int)Math.Round(radius * cos));
                int surround = Math.Max(Brightness(Pixel(25)), Brightness(Pixel(39)));
                for (int radius = 29; radius <= 34; radius++)
                {
                    var pixel = Pixel(radius);
                    int light = Brightness(pixel);
                    if (pixel.Item1 < 172 || light < 180 || light - surround < 8) continue;
                    hits++;
                    quadrantHits++;
                    break;
                }
                if (i % 12 != 11) continue;
                if (quadrantHits < 7) break;
                quadrantHits = 0;
                if (i == 47 && hits >= 36) return true;
            }
        }
        return false;

        static int Brightness(Vec3b pixel) => (pixel.Item0 + 2 * pixel.Item1 + pixel.Item2) / 4;
    }

    private static bool HasWhiteDot(Mat frame, Point center)
    {
        int white = 0;
        for (int y = center.Y - 2; y <= center.Y + 2; y++)
        for (int x = center.X - 2; x <= center.X + 2; x++)
        {
            var pixel = frame.At<Vec3b>(y, x);
            if (pixel.Item0 >= 188 && pixel.Item1 >= 204 && pixel.Item2 >= 208 &&
                Math.Abs(pixel.Item0 - pixel.Item2) < 42)
                white++;
        }
        return white >= 19;
    }

    public bool IsMain(Mat frame) => _hud.Visible(frame);

    // Keep both ends outside the quest list and map controls. Once the map follows
    // a held drag, the terrain under the initial contact follows the pointer too.
    internal Point? InteriorPan(Mat frame, ref (int X, int Y) move, bool retry)
    {
        double factor = Math.Min(1, (retry ? 730 : 1020) / Math.Max(1, double.Hypot(move.X, move.Y)));
        for (int i = 0; i < 3; i++, factor *= 0.75)
        {
            int dx = (int)Math.Round(move.X * factor), dy = (int)Math.Round(move.Y * factor);
            if (PanStart(frame, dx, dy, retry, interior: true) is not { } start) continue;
            move = (dx, dy);
            return start;
        }
        return null;
    }

    internal Point? PanStart(Mat frame, int dx, int dy, bool retry, bool interior = false)
    {
        int left = 445 + Math.Max(0, -dx), right = 1755 - Math.Max(0, dx);
        int top = 150 + Math.Max(0, -dy), bottom = 930 - Math.Max(0, dy);
        if (interior) { right -= 155; top += 40; bottom -= 110; }
        if (left > right || top > bottom) return null;
        using var bright = new Mat();
        bool Clear(int x, int y)
        {
            var area = new Rect(x - 42, y - 42, 84, 84);
            using var patch = new Mat(frame, area);
            if (interior)
            {
                // Dimmed markers on snowy terrain can pass a white-pixel check.
                using var center = new Mat(patch, new Rect(14, 14, 56, 56));
                Cv2.MeanStdDev(center, out _, out Scalar deviation);
                if (Math.Max(deviation.Val0, Math.Max(deviation.Val1, deviation.Val2)) > 28) return false;
            }
            Cv2.InRange(patch, Scalar.All(186), Scalar.All(255), bright);
            if (Cv2.CountNonZero(bright) > 90) return false;
            return Find(frame, "TeleportWaypoint.png", area, minimum: 0.61) == null &&
                Find(frame, "StatueOfTheSeven.png", area, minimum: 0.64) == null;
        }
        // Prefer a central contact. Retry on a different strip if the map didn't move.
        ReadOnlySpan<int> order = retry ? [4, 0, 3, 1, 2] : [2, 1, 3, 0, 4];
        foreach (int row in order)
        foreach (int column in order)
        {
            int x = left + (right - left) * column / 4, y = top + (bottom - top) * row / 4;
            if (Clear(x, y) && Clear(x + dx, y + dy)) return new Point(x, y);
        }
        return null;
    }

    // 1920x1080 normalized HUD. A dimmed icon retains the white key label.
    internal static bool HasActiveT(Mat frame) =>
        Pixels(frame, new(1476, 977, 48, 46), new(0, 75, 215), new(145, 195, 255)) >= 1100 &&
        Pixels(frame, new(1484, 984, 32, 32), new(155, 206, 220), Scalar.All(255)) >= 300 &&
        KeyCap(frame, 1485);

    internal bool HasTransformedControls(Mat frame) =>
        KeyCap(frame, 1292) && !KeyCap(frame, 1485) && Motion(frame) == SeatMotion.Flying;

    private static bool KeyCap(Mat frame, int x) =>
        Pixels(frame, new(x, 1027, 28, 25), Scalar.All(200), Scalar.All(255)) >= 500;

    private static int Pixels(Mat frame, Rect roi, Scalar lower, Scalar upper)
    {
        if (frame.Width < roi.Right || frame.Height < roi.Bottom) return 0;
        using var area = new Mat(frame, roi);
        using var mask = new Mat();
        Cv2.InRange(area, lower, upper, mask);
        return Cv2.CountNonZero(mask);
    }

    public SeatMotion Motion(Mat frame)
    {
        if (Find(frame, "key_space.png", MotionKeys, element: true, minimum: 0.80) is null)
            return SeatMotion.Normal;
        return Find(frame, "key_x.png", MotionKeys, element: true, minimum: 0.80) is null ? SeatMotion.Flying : SeatMotion.Climbing;
    }

    public MapTransform? LocateMinimap(SeatMapFeatures features, Mat frame, WorldPoint expected)
    {
        using var mini = new Mat(frame, MiniMap);
        using var gray = new Mat();
        Cv2.CvtColor(mini, gray, ColorConversionCodes.BGR2GRAY);
        if (features.Locate(gray, _miniMapMask, expected) is { } native)
            return native;

        // Inspect sparse map textures at the atlas resolution before giving up on the frame.
        using var enlarged = new Mat();
        using var mask = new Mat();
        var doubled = new Size(gray.Width * 2, gray.Height * 2);
        Cv2.Resize(gray, enlarged, doubled, interpolation: InterpolationFlags.Cubic);
        Cv2.Resize(_miniMapMask, mask, doubled, interpolation: InterpolationFlags.Nearest);
        return features.Locate(enlarged, mask, expected) is { } scaled
            ? scaled with { A = scaled.A * 2, B = scaled.B * 2 }
            : null;
    }

    public static double AngleDifference(double target, double actual) => Math.IEEERemainder(target - actual, 360);

    private static Mat CreateMiniMapMask()
    {
        var mask = new Mat(MiniMap.Height, MiniMap.Width, MatType.CV_8UC1, Scalar.Black);
        var center = new Point(MiniMap.Width / 2, MiniMap.Height / 2);
        Cv2.Circle(mask, center, 97, Scalar.White, -1);
        Cv2.Circle(mask, center, 19, Scalar.Black, -1);
        return mask;
    }

    public override void Dispose()
    {
        base.Dispose();
        _miniMapMask.Dispose();
        _hud.Dispose();
        _teleportLabel.Dispose();
    }
}
