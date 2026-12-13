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

    // Both tracking and teleport show an F prompt. Require the pin and the action text.
    internal bool CanTeleport(IGameFrame game, Mat frame)
    {
        if (Find(frame, "GoTeleport.png", TeleportButton, minimum: 0.82) is null) return false;
        var action = new Rect(1600, 971, 174, 80);
        if (GameVision.Match(frame, _teleportLabel, action, 0.82) != null) return true;
        return string.Concat(game.ReadText(frame, action).Select(word => word.Text)).Replace(" ", "") == "传送";
    }

    public bool IsMain(Mat frame) => _hud.Visible(frame);

    // Keep both ends outside the quest list and map controls. Once the map follows
    // a held drag, the terrain under the initial contact follows the pointer too.
    internal Point? PanStart(Mat frame, int dx, int dy, bool retry)
    {
        int left = 445 + Math.Max(0, -dx), right = 1755 - Math.Max(0, dx);
        int top = 150 + Math.Max(0, -dy), bottom = 930 - Math.Max(0, dy);
        if (left > right || top > bottom) return null;
        using var bright = new Mat();
        bool Clear(int x, int y)
        {
            var area = new Rect(x - 42, y - 42, 84, 84);
            using var patch = new Mat(frame, area);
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

    public static double? CameraHeading(Mat frame)
    {
        using var mini = new Mat(frame, MiniMap);
        mini.GetArray(out Vec3b[] pixels);
        return ConeDirection(pixels, mini.Width, mini.Height);
    }

    internal static double? ConeDirection(Vec3b[] pixels, int width, int height)
    {
        // A white, fading 90-degree overlay brightens all three channels towards white.
        // Radial opacity follows OldTeaBag CameraOrientationCalculator (ef708ad8).
        // Compare that model on both edges instead of mistaking bright shorelines for the cone.
        if (width < 140 || height < 140 || pixels.Length != width * height) return null;
        Span<double> edges = stackalloc double[360];
        for (int angle = 0; angle < 360; ++angle)
        {
            var (sin, cos) = Math.SinCos(angle * (Math.PI / 180));
            double sum = 0;
            for (int r = 22; r <= 68; r += 2)
            {
                double x = width / 2 + cos * r, y = height / 2 + sin * r;
                var before = pixels[(int)Math.Round(y - 2 * cos) * width + (int)Math.Round(x + 2 * sin)];
                var after = pixels[(int)Math.Round(y + 2 * cos) * width + (int)Math.Round(x - 2 * sin)];
                int delta = after.Item0 + after.Item1 + after.Item2 - before.Item0 - before.Item1 - before.Item2;
                if (Math.Abs(delta) < 18) continue;
                var (dark, light) = delta > 0 ? (before, after) : (after, before);
                double alpha = (118 - 1.43 * r) / 255;
                double error = Math.Abs(light.Item0 - dark.Item0 - (255 - dark.Item0) * alpha)
                             + Math.Abs(light.Item1 - dark.Item1 - (255 - dark.Item1) * alpha)
                             + Math.Abs(light.Item2 - dark.Item2 - (255 - dark.Item2) * alpha);
                sum += Math.Sign(delta) * Math.Max(0, 1 - error / Math.Min(54, Math.Abs(delta)));
            }
            edges[angle] = sum;
        }

        Span<double> scores = stackalloc double[360];
        int best = 0;
        for (int angle = 0; angle < 360; ++angle)
        {
            double left = 0, right = 0;
            for (int d = -2; d <= 2; d++)
            {
                left += edges[(angle + 315 + d) % 360];
                right -= edges[(angle + 45 + d) % 360];
            }
            scores[angle] = Math.Min(left, right) < 4 ? 0 : Math.Min(left, right) + 0.25 * Math.Max(left, right);
            if (scores[angle] > scores[best]) best = angle;
        }
        double competitor = 0;
        for (int i = 0; i < 360; ++i)
            if (Math.Abs(AngleDifference(i, best)) > 15)
                competitor = Math.Max(competitor, scores[i]);
        return scores[best] >= 13 && scores[best] > 1.25 * competitor ? best : null;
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
