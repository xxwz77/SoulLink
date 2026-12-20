using OpenCvSharp;

namespace SoulLink.CoopSeat;

// A light, low-saturation floor on the minimap is only a reason to recheck
// the scene. It says nothing about a door's current state or walkability.
internal static class SceneMapPassage
{
    internal static bool Visible(Mat frame, double mapHeading)
    {
        if (!double.IsFinite(mapHeading) || frame.Type() != MatType.CV_8UC3 ||
            frame.Width < SeatVision.MiniMap.Right || frame.Height < SeatVision.MiniMap.Bottom)
            return false;

        var center = SeatVision.MiniMapCenter;
        var (sin, cos) = Math.SinCos((mapHeading % 360) * Math.PI / 180);
        Vec3b Sample(int depth, int side) => frame.At<Vec3b>(
            center.Y + (int)Math.Round(depth * sin + side * cos),
            center.X + (int)Math.Round(depth * cos - side * sin));

        // Start beyond the player arrow. Require a strip of floor across
        // the whole lookahead, allowing isolated thin seams in the drawing.
        const int start = 18, step = 2, rows = 26;
        Span<int> floor = stackalloc int[rows];
        int darkest = 255, missing = 0;
        for (int i = 0; i < rows; i++)
        {
            int count = 0, sum = 0;
            for (int side = -4; side <= 4; side += 2)
            {
                var p = Sample(start + step * i, side);
                int light = Light(p);
                int high = Math.Max(p.Item0, Math.Max(p.Item1, p.Item2));
                int low = Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
                if (light is < 130 or > 218 || high - low >= 45) continue;
                sum += light;
                count++;
            }
            floor[i] = count >= 3 ? sum / count : 0;
            if (floor[i] == 0)
            {
                if (++missing > 3 || (i > 0 && floor[i - 1] == 0)) return false;
            }
            else darkest = Math.Min(darkest, floor[i]);
        }

        // Both flanks must repeatedly dip below even the dimmest floor.
        // Stay inside the 90-degree camera wedge so its edges alone cannot
        // supply the contrast. The passage may widen into an open room.
        int bounded = 0;
        for (int i = 0; i < rows; i++)
        {
            if (floor[i] == 0) continue;
            int depth = start + step * i;
            int limit = Math.Min(darkest - 1, floor[i] - 22);
            bool left = false, right = false;
            for (int side = 10; side <= Math.Min(34, depth * 3 / 4); side += 2)
            {
                left |= Light(Sample(depth, -side)) <= limit;
                right |= Light(Sample(depth, side)) <= limit;
                if (!left || !right) continue;
                if (++bounded >= 11) return true;
                break;
            }
        }
        return false;
    }

    private static int Light(Vec3b p) => (p.Item0 + 2 * p.Item1 + p.Item2) / 4;

    internal static void Verify()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(150));
        var center = SeatVision.MiniMapCenter;
        if (Visible(frame, 0)) throw new InvalidDataException("空白小地图误判为通道。");
        Cv2.Circle(frame, center + new Point(42, 0), 14, Scalar.All(200), -1);
        if (Visible(frame, 0)) throw new InvalidDataException("小地图孤立图标误判为通道。");

        var background = Scalar.All(65);
        frame.SetTo(background);
        Cv2.FillConvexPoly(frame, [center, center + new Point(70, 70), center + new Point(70, -70)], Scalar.All(160));
        if (Visible(frame, 0)) throw new InvalidDataException("相机扇形误判为小地图通道。");
        frame.SetTo(background);
        Cv2.Line(frame, center, center + new Point(-25, -75), new Scalar(182, 172, 161), 16);
        if (!Visible(frame, -108) || !Visible(frame, 252) || Visible(frame, 72) || Visible(frame, double.NaN))
            throw new InvalidDataException("小地图通道方向校验失败。");
        Cv2.Line(frame, center + new Point(-28, -41), center + new Point(3, -41), background, 8);
        if (Visible(frame, -108)) throw new InvalidDataException("小地图通道已中断。");
    }
}
