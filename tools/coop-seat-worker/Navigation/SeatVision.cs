using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal enum SeatMotion { Normal, Climbing, Flying }

internal sealed partial class SeatVision(string bgiRoot) : GameTemplates(bgiRoot)
{
    internal static readonly Rect MiniMap = new(62, 19, 212, 212);
    internal static readonly Point MiniMapCenter = new(MiniMap.X + MiniMap.Width / 2, MiniMap.Y + MiniMap.Height / 2);
    internal static readonly Rect TeleportButton = new(1440, 960, 100, 120);
    internal static readonly Rect MapPointList = new(1250, 90, 100, 916);

    // A map pin and a chooser row share the same icon. Require the white
    // label on its right, with empty margins above and below the label.
    // Refuse duplicate icons instead of guessing between two destinations.
    internal Point? TeleportChoice(Mat frame, string kind) => TeleportChoice(frame, kind, null, out _);

    internal Point? TeleportChoice(Mat frame, string kind, bool? layered, out bool ambiguous)
    {
        ambiguous = false;
        if (frame.Width != 1920 || frame.Height != 1080 || Slider(frame) == null) return null;
        string icon = kind == "Goddess" ? "StatueOfTheSeven.png" : "TeleportWaypoint.png";
        bool checkLayer = layered.HasValue && kind == "TeleportWaypoint";
        Point? first = null, second = null;
        if (!Scan(MapPointList.Top, MapPointList.Bottom))
        {
            ambiguous = true;
            return null;
        }
        if (first is not { } hit) return null;
        if (checkLayer)
        {
            var a = MenuLayer(hit);
            if (second is { } other)
            {
                var b = MenuLayer(other);
                if (!a.HasValue || !b.HasValue || a == b)
                {
                    ambiguous = true;
                    return null;
                }
                if (a != layered) hit = other;
            }
            else if (a.HasValue && a != layered)
            {
                ambiguous = true;
                return null;
            }
        }
        return new Point(hit.X + 86, hit.Y);

        bool Scan(int top, int bottom)
        {
            if (bottom - top < 40) return true;
            var strip = new Rect(MapPointList.X, top, MapPointList.Width, bottom - top);
            if (Find(frame, icon, strip, minimum: .83) is not { } p) return true;
            // A bare map pin can outscore a menu row. Split at its centre
            // so a nearby label still gets its own template match.
            bool row = ChoiceLabel(frame, p);
            if (row)
            {
                if (first == null) first = p;
                else if (checkLayer && second == null) second = p;
                else return false;
            }
            int gap = row ? 33 : 0;
            return Scan(top, p.Y - gap) && Scan(p.Y + gap, bottom);
        }

        bool? MenuLayer(Point p)
        {
            int White(int x, int y, int w, int h) => Pixels(frame, new Rect(p.X+x,p.Y+y,w,h),
                Scalar.All(188), Scalar.All(255));
            int upper = White(9,10,11,5), lower = White(9,17,11,4);
            if (upper >= 29 && lower >= 12 && White(12,15,4,2) < 6) return true;
            return upper + lower < 5 ? false : null;
        }
    }

    private static bool ChoiceLabel(Mat frame, Point icon)
    {
        if (Math.Abs(icon.X - 1299) > 12) return false;
        int Bright(int y, int height) => Pixels(frame, new Rect(icon.X + 25, icon.Y + y, 125, height),
            Scalar.All(202), Scalar.All(255));
        return Bright(-15, 30) >= 220 && Bright(-24, 7) < 80 && Bright(17, 7) < 80;
    }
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
        return Math.Abs(label.Value.Y - pin.Y) <= 20 && PlainTeleportCaption(frame, label.Value) ? label : null;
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
    internal Point? InteriorPan(Mat frame, ref (int X, int Y) move, bool retry, SeatMapDrag? drag = null)
    {
        double factor = SeatMapDrag.InteriorScale(move.X, move.Y, retry);
        for (int i = 0; i < 3; i++, factor *= 0.75)
        {
            int dx = (int)Math.Round(move.X * factor), dy = (int)Math.Round(move.Y * factor);
            if (PanStart(frame, dx, dy, retry, interior: true, drag: drag) is not { } start) continue;
            move = (dx, dy);
            return start;
        }
        return null;
    }

    internal Point? PanStart(Mat frame, int dx, int dy, bool retry, bool interior = false, SeatMapDrag? drag = null)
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
            if (drag != null && !drag.AllowsStart(x, y)) continue;
            if (Clear(x, y) && Clear(x + dx, y + dy)) return new Point(x, y);
        }
        return null;
    }

    // 1920x1080 normalized HUD. A dimmed icon retains the white key label.
    internal static bool HasActiveT(Mat frame) =>
        Pixels(frame, new(1476, 977, 48, 46), new(0, 75, 215), new(145, 195, 255)) >= 1100 &&
        Pixels(frame, new(1484, 984, 32, 32), new(155, 206, 220), Scalar.All(255)) >= 300 &&
        KeyCap(frame, 1485);

    // The key labels reappear while the transformation animation still locks
    // movement. The exit glyph itself lights up only after control is returned.
    internal bool CanLaunch(Mat frame) =>
        KeyCap(frame, 1292) && !KeyCap(frame, 1397) && HasTransformedControls(frame) &&
        Pixels(frame, new(1792, 960, 56, 56), Scalar.All(190), Scalar.All(255)) >= 500;

    // On lift-off the secondary mouse action disappears and the R slot moves
    // one position right. A lit Space ring alone is only input feedback.
    internal bool Lifted(Mat frame) => KeyCap(frame, 1397) && HasTransformedControls(frame);

    private bool HasTransformedControls(Mat frame) =>
        GroundControls(frame) && Find(frame, "key_space.png", MotionKeys, element: true, minimum: 0.80) != null;

    private static bool GroundControls(Mat frame) =>
        (KeyCap(frame, 1292) || KeyCap(frame, 1397)) && !KeyCap(frame, 1485) && KeyCap(frame, 1807);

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

    // The X/Space labels are shared by other movement modes. Check both
    // silhouettes above them on the same normalized frame, including the
    // dark gaps between each arrow and the figure. No map or pose heuristic.
    internal static bool ClimbIcons(Mat frame)
    {
        if (frame.Width < 1740 || frame.Height < 1020) return false;
        ReadOnlySpan<(int X, int Y)> down = [(1599,987),(1599,1001),(1616,974),(1614,992)];
        ReadOnlySpan<(int X, int Y)> up = [(1702,987),(1701,996),(1720,974),(1715,993)];
        ReadOnlySpan<(int X, int Y)> gaps = [(1588,985),(1606,991),(1609,1006),(1627,988),
            (1695,999),(1710,994),(1730,1006),(1710,979)];
        for (int dy = -2; dy <= 2; dy += 2)
        for (int dx = -2; dx <= 2; dx += 2)
        {
            if (Hits(frame, down, dx, dy) == 4 && Hits(frame, up, dx, dy) == 4 &&
                Hits(frame, gaps, dx, dy) <= 2) return true;
        }
        return false;

        static int Hits(Mat image, ReadOnlySpan<(int X, int Y)> points, int dx, int dy)
        {
            int hits = 0;
            foreach (var (x,y) in points)
            {
                int white = 0;
                for (int j = -1; j <= 1; ++j)
                for (int i = -1; i <= 1; ++i)
                {
                    var p = image.At<Vec3b>(y + dy + j, x + dx + i);
                    if (Math.Min(p.Item0, Math.Min(p.Item1,p.Item2)) >= 158) white++;
                }
                if (white >= 5) hits++;
            }
            return hits;
        }
    }

    // The bike's Space label sits at the left edge of MotionKeys, unlike
    // normal gliding. Match both white edges and the darker text between.
    internal static bool BikeJetPrompt(Mat frame)
    {
        if (frame.Width != GameWindow.Width || frame.Height != GameWindow.Height ||
            frame.Type() != MatType.CV_8UC3) return false;
        int White(int y, int h) => Pixels(frame, new Rect(MotionKeys.X, y, 55, h),
            Scalar.All(208), Scalar.All(255));
        return White(1027, 4) >= 185 && White(1048, 4) >= 185 &&
            White(1031, 17) is >= 430 and <= 745 && White(1054, 4) < 65;
    }

    public SeatMotion Motion(Mat frame)
    {
        bool space = Find(frame, "key_space.png", MotionKeys, element: true, minimum: 0.80) != null;
        // A transformed character can have Space on the ground. Its
        // skill bar and jump glyph are distinct from a glider or a wall.
        if (space && GroundControls(frame)) return SeatMotion.Normal;
        bool icons = ClimbIcons(frame);
        if (!space && !icons) return SeatMotion.Normal;
        bool x = Find(frame, "key_x.png", MotionKeys, element: true, minimum: 0.80) != null;
        if ((x || space) && icons) return SeatMotion.Climbing;
        return space && !x ? SeatMotion.Flying : SeatMotion.Normal;
    }

    public MapTransform? LocateMinimap(IMapFeatures features, Mat frame, WorldPoint expected)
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
        if (features.Locate(enlarged, mask, expected) is { } scaled)
            return scaled with { A = scaled.A * 2, B = scaled.B * 2 };
        if (!SeatNavigation.HasIceContours(frame)) return null;
        using var contrast = Cv2.CreateCLAHE(3, new Size(5, 5));
        contrast.Apply(gray, gray);
        return features.Locate(gray, _miniMapMask, expected);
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
