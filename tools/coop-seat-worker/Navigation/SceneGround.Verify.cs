using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneGround
{
    internal static void Verify()
    {
        using var view = new SceneGround();
        var floor = new Scalar(72, 124, 83);
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, floor);
        // Deliberately outside any surveyed map. The current fix, camera and
        // active polyline are sufficient for the local display.
        WorldPoint here = new(-32501, 32503);
        WorldPoint At(double forward, double right = 0) => new(here.X - forward, here.Y - right);
        Point[] Route(double angle, long tick, params WorldPoint[] points) =>
            view.Project(frame, here, points, angle, tick);
        var front = Route(0, 100, here, At(6));
        if (view.Clipped || front.Length < 3 || front[0] != new Point(960, view.FeetY) ||
            front.Any(p => p.X != 960) || front[^1].Y != view.FeetY - (int)Math.Round(4 * SpanY * 6 / (Back + 6)) ||
            !front.SequenceEqual(Route(90, 150, here, At(0, 6))))
            throw new InvalidDataException("地面线未以脚底为起点，或未随世界镜头转向。");
        var bend = Route(0, 200, here, At(3), At(5, 1));
        if (bend.Length < 3 || bend[^1].X <= 960 || !bend.Contains(new Point(960, view.FeetY - 195)) ||
            Route(0, 250, here, At(4, -1))[^1].X >= 960 ||
            !front.SequenceEqual(Route(0, 300, here, At(6), here)) || !view.Clipped ||
            Route(180, 350, here, At(6), At(-2)).Length != 0)
            throw new InvalidDataException("地面弯线方向、折返裁切或镜头背面剔除错误。");
        var near = Route(0, 400, here, At(120));
        if (!view.Clipped || near.Length < 3 || !near.SequenceEqual(Route(0, 450, here, At(Reach))) ||
            view.Clipped || Route(0, 500, here, At(.1, 20)).Any(p => p.X >= Crop.Right))
            throw new InvalidDataException("地面预览距离或横向视野没有正确截断。");

        // Vary the distant view and introduce a one-sided wall. Neither may
        // change the central perspective or truncate the clear near lane.
        var sky = new Scalar(223, 80, 42);
        Cv2.Rectangle(frame, new Rect(0, 0, frame.Width, Crop.Y + 4 * 60), sky, -1);
        Cv2.Rectangle(frame, new Rect(Crop.X, Crop.Y, 500, 4 * 130), sky, -1);
        if (!near.SequenceEqual(Route(0, 550, here, At(120))))
            throw new InvalidDataException("远景或孤立侧墙影响了近景投影。");
        // Keep another strip of floor beyond the gap. The line must end on
        // the near side, including when a route loops back into the image.
        int verge = Crop.Y + 4 * 125;
        Cv2.Rectangle(frame, new Rect(Crop.X, verge - 140, Crop.Width, 140), sky, -1);
        var cut = Route(0, 600, here, At(6), At(4, 1));
        if (!view.Clipped || cut.Length < 2 || cut[^1].Y < verge || cut.Length >= front.Length ||
            !front.AsSpan(0, cut.Length).SequenceEqual(cut))
            throw new InvalidDataException("断面外的另一片地面不应重新接通导航线。");
        frame.SetTo(floor);
        if (!near.SequenceEqual(Route(90, 650, here, At(0, 120))) ||
            Route(double.NaN, 700, here, At(6)).Length != 0 ||
            Route(0, 750, here, new WorldPoint(double.NaN, 0)).Length != 0)
            throw new InvalidDataException("转向后沿用旧遮挡或无效定位留下了地面线。");

        frame.SetTo(Scalar.Black);
        if (Route(0, 800, here, At(6)).Length != 0)
            throw new InvalidDataException("黑屏仍在投影地面线。");
        frame.SetTo(floor);
        Cv2.Rectangle(frame, new Rect(944, Crop.Y + 85 * 4, 32, 65 * 4), Scalar.White, -1);
        var measured = Route(0, 900, here, At(6));
        if (measured.Length < 2 || measured[0].Y != Crop.Y + 4 * 150)
            throw new InvalidDataException("近景角色脚底位置未用于投影。");
        var slight = Route(5, 1025, here, At(6));
        var pan = Route(25, 1150, here, At(6));
        view.Reset();
        if (slight[^1].X is <= 915 or >= 960 || !pan.SequenceEqual(Route(25, 1250, here, At(6))))
            throw new InvalidDataException("小幅视角噪声未过滤，或快速转向仍沿用旧方向。");

        // Synthetic local slopes with and without camera pan. Require both
        // sides and compare the solved expansion to the known forward step.
        static double? Plane(double span, double pan = 0, bool oneSide = false)
        {
            Span<Flow> tracks = stackalloc Flow[24];
            for (int i = 0; i < tracks.Length; i++)
            {
                int row = i < 12 ? 100 : 144;
                double depth = Back * span / (span + row - DefaultFeet);
                double rate = 1 / (depth - 1);
                double dy = rate * (row - DefaultFeet + span) + pan;
                tracks[i] = new(rate, row, DefaultFeet - row + dy / rate, oneSide || i % 2 == 0);
            }
            return Fit(tracks, DefaultFeet, 1);
        }
        if (Plane(155) is not (> 154 and < 156) || Plane(95) is not (> 94 and < 96) ||
            Plane(122, 4) != null || Plane(145, oneSide: true) != null)
            throw new InvalidDataException("地面纵坡估计混入了镜头俯仰或单侧运动。");
    }
}
