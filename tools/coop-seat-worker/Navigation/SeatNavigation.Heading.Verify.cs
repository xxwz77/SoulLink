using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyObscuredCameraEdges(Mat frame)
    {
        var random = new Random(66);
        int accepted = 0, total = 0;
        void Wedge(int axis, int halfWidth, int light) =>
            Cv2.Ellipse(frame, SeatVision.MiniMapCenter, new Size(76, 76), axis, -halfWidth, halfWidth,
                Scalar.All(light), -1);
        void Streaks(int count, int dx, int dy, int width)
        {
            for (int i = 0; i < count; i++)
            {
                int x = random.Next(95, 241), y = random.Next(50, 200);
                Cv2.Line(frame, new Point(x, y), new Point(x + dx, y + dy), Scalar.All(235), width);
            }
        }
        for (int origin = 0; origin < 360; origin += 5)
        {
            frame.SetTo(Scalar.All(100));
            Wedge(origin, 45, 120);
            var change = new SeatCameraChange(frame);
            foreach (int turn in new[] { -160, -125, 110, 145 })
            foreach (int side in new[] { -1, 1 })
            {
                total++;
                int axis = origin + turn;
                frame.SetTo(Scalar.All(100));
                Wedge(axis, 45, 120);
                Wedge(axis + side * 45, 19, 240);
                Streaks(40, 4, -3, 1);
                if (change.Heading(frame, origin, axis + 10, out _) is double heading)
                {
                    if (Math.Abs(SeatVision.AngleDifference(heading, axis)) > 5)
                        throw new InvalidDataException($"扇形遮挡时误判方向 {origin}/{turn}/{side}");
                    accepted++;
                }
                Wedge(axis - side * 45, 19, 240);
                if (change.Heading(frame, origin, axis + 10, out _) != null)
                    throw new InvalidDataException("扇形两侧都被遮挡时仍然确认了方向。");
                frame.SetTo(Scalar.All(100));
                Streaks(90, 12, -8, 2);
                if (change.Heading(frame, origin, axis + 10, out _) != null)
                    throw new InvalidDataException("错误地将干扰条纹识别为扇形。");
            }
        }
        if (accepted < total * .8) throw new InvalidDataException("单侧遮挡时方向恢复不足。");
        Console.WriteLine($"Camera edge simulation: {accepted}/{total} within 5 degrees, no false fixes.");
    }

    private static void VerifyCameraHeading()
    {
        foreach (double turn in new[] { -180d, -151, -121, 121, 151, 180 })
        {
            var camera = new ArrowReference();
            double actual = 0, remaining = turn;
            for (int i = 0; i < 2; i++)
            {
                camera.Reset(actual);
                int counts = camera.Plan(LargeTurnStroke(remaining), hall: true);
                if (Math.Abs(counts) >= 1440) throw new InvalidDataException("分段转向仍然被截断。");
                actual += counts / 10.65;
                remaining = SeatVision.AngleDifference(turn, actual);
            }
            if (Math.Abs(remaining) > .1 || LargeTurnStroke(turn, turn) != 0 ||
                LargeTurnStroke(turn, turn / 2) != 0 || LargeTurnStroke(5, turn) != 0)
                throw new InvalidDataException("大角度转向余角或不收敛保护错误。");
        }
        const int centerX = 168, centerY = 125;
        using var sample = new Mat(240, 290, MatType.CV_8UC3);
        foreach (int degrees in Enumerable.Range(0, 24).Select(i => 15 * i))
        {
            Render(sample, degrees);
            Require(SeatCameraSector.Heading(sample) is double camera && Near(camera, degrees, 10), $"sector sweep {degrees}");
            DrawArrow(sample, degrees + 90);
            Require(SeatArrow.Heading(sample) is double actor && Near(actor, degrees + 90, 5), $"actor arrow {degrees}");
            Require(SeatCameraSector.Heading(sample) is double arrowIndependent && Near(arrowIndependent, degrees, 10),
                $"sector independent of avatar mark {degrees}");
        }

        Render(sample, null);
        Require(SeatCameraSector.Heading(sample) == null, "bare terrain");
        Render(sample, 170, halfSector: 90);
        Require(SeatCameraSector.Heading(sample) == null, "single edge crossing the annulus");
        Render(sample, 93, contrast: 3);
        Require(SeatCameraSector.Heading(sample) == null, "low-confidence pale view");
        Render(sample, 213);
        Cv2.Circle(sample, new Point(centerX, centerY), 74, new Scalar(225, 209, 176), 49);
        Require(SeatCameraSector.Heading(sample) == null, "large overlay destroys outer-sector evidence");

        foreach (int origin in new[] { 0, 73, 185, 355 })
        {
            Render(sample, origin, contrast: 13);
            DrawArrow(sample, origin + 70);
            var baseline = new SeatCameraChange(sample);
            Require(baseline.Heading(sample, origin, origin + 100, out _) == null, "unchanged minimap");
            foreach (int delta in new[] { -175, -112, 100, 155, 180 })
            {
                Render(sample, origin + delta, contrast: 13);
                DrawArrow(sample, origin + 70);
                Require(baseline.Heading(sample, origin, origin + delta + 15, out bool inferred) is double turn &&
                    !inferred && Near(turn, origin + delta, 4), "signed difference, stationary arrow");
                Require(baseline.Heading(sample, origin, origin + delta + 60, out _) == null, "unexpected turn");
                Require(baseline.Heading(sample, origin + 60, origin + delta, out _) == null, "wrong baseline");
            }
            Render(sample, null);
            Require(baseline.Heading(sample, origin, origin + 100, out _) == null, "missing bright wedge");
            Render(sample, origin + 100, contrast: 13, halfSector: 75);
            Require(baseline.Heading(sample, origin, origin + 100, out _) == null, "broad light change");
            foreach (int side in new[] { -1, 1 })
            {
                int direction = origin + 145;
                Render(sample, direction, contrast: 18);
                CoverEdge(sample, direction + side * 45);
                Require(baseline.Heading(sample, origin, direction + 10, out bool partial) is double recovered &&
                    partial && Near(recovered, direction, 4), $"one radial edge {origin} {side}");
                Require(baseline.Heading(sample, origin, direction + 25, out _) == null, "single edge off course");
                CoverEdge(sample, direction - side * 45);
                Require(baseline.Heading(sample, origin, direction, out _) == null, "both edges covered");
            }
        }

        VerifyObscuredCameraEdges(sample);
        var position = new WorldPoint(20, 20);
        var tracker = new ArrowReference();
        tracker.ObserveCamera(position, 30, .55, 0, 10);
        tracker.ObserveCamera(position, 31, .55, 0, 130);
        Require(tracker.Forward == null && tracker.Plan(20) == 0, "unanchored sector cannot authorize mouse motion");

        Prepare(355);
        Require(tracker.Plan(45, now: 320) > 0 && tracker.NeedsConfirmation, "turn from validated heading");
        tracker.ObserveCamera(position, 36, .55, 0, 470);
        Require(tracker.NeedsConfirmation, "single frame cannot confirm");
        tracker.ObserveCamera(position, 39, .55, 0, 590);
        Require(!tracker.NeedsConfirmation && tracker.Forward is double measured && Near(measured, 39, .01), "wrap-around turn confirmed");

        Prepare(20);
        Require(tracker.Plan(45, now: 320) > 0, "second plan");
        tracker.ObserveCamera(position, 65, .70, 0, 465);
        tracker.ObserveCamera(position, 66, .70, 0, 590);
        Require(tracker.NeedsConfirmation && tracker.Plan(-25, now: 600) == 0, "zoom cannot confirm a turn or stack another mouse command");
        tracker.ForgetCamera();
        tracker.ObserveCamera(position, 65, .55, 0, 690);
        tracker.ObserveCamera(position, 66, .55, 0, 820);
        Require(tracker.NeedsConfirmation, "tracking gap invalidates visual turn anchor");

        Prepare(0);
        Require(tracker.Plan(45, now: 320) > 0, "map rotation plan");
        tracker.ObserveCamera(position, 20, .55, 25, 460);
        tracker.ObserveCamera(position, 20, .55, 25, 590);
        Require(tracker.NeedsConfirmation, "map rotation cannot masquerade as a turn");
        tracker.Reset(0);
        Require(tracker.Plan(45, now: 320) > 0, "no sector baseline plan");
        tracker.ObserveCamera(position, 45, .55, 0, 460);
        tracker.ObserveCamera(position, 46, .55, 0, 590);
        Require(tracker.NeedsConfirmation, "near prediction alone is insufficient");
        tracker.Interrupt();
        Require(!tracker.Observe(new(22, 20), 359, 600) && tracker.Observe(new(18.5, 20), 0, 770) &&
            !tracker.NeedsConfirmation && tracker.Forward == 0, "two actor arrows and real W travel recover prediction");

        Prepare(45);
        Require(tracker.Plan(-40, now: 320) < 0, "signed direction plan");
        tracker.ObserveCamera(position, 85, .55, 0, 460);
        tracker.ObserveCamera(position, 86, .55, 0, 590);
        Require(tracker.NeedsConfirmation, "opposite turn cannot confirm");
        Render(sample, 120);
        for (int i = 0; i < 100; i++) _ = SeatCameraSector.Heading(sample);
        const int iterations = 1500;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++) _ = SeatCameraSector.Heading(sample);
        Console.WriteLine($"Camera direction: 24 orientations, conflicts, occlusion and zoom passed. " +
            $"Existing-frame analysis {stopwatch.Elapsed.TotalMilliseconds * 1000 / iterations:F1} µs/sample.");

        void Prepare(double bearing)
        {
            tracker.Reset(bearing);
            tracker.ObserveCamera(position, bearing, .55, 0, 70);
            tracker.ObserveCamera(position, bearing, .55, 0, 195);
        }

        static bool Near(double a, double b, double limit) => Math.Abs(SeatVision.AngleDifference(a, b)) <= limit;

        static void Require(bool result, string desc)
        {
            if (!result) throw new InvalidDataException($"镜头方向离线校验失败 · {desc}");
        }

        static void Render(Mat frame, double? angle, double contrast = 35, double halfSector = 45)
        {
            for (int y = 0; y < frame.Rows; y++)
            for (int x = 0; x < frame.Cols; x++)
            {
                double heading = Math.Atan2(y - centerY, x - centerX) * 180 / Math.PI;
                double radius = Math.Sqrt((x - centerX) * (x - centerX) + (y - centerY) * (y - centerY));
                double texture = 103 + 6 * Math.Sin(x * .27 + y * .13) + 5 * Math.Cos(x * .16 - y * .22);
                double wedge = angle is double direction && Near(heading, direction, halfSector) && radius <= 78
                    ? contrast * (1 - radius / 210) : 0;
                byte light = (byte)(texture + wedge);
                frame.Set(y, x, new Vec3b((byte)(light + 5), light, (byte)(light - 5)));
            }
        }

        static void CoverEdge(Mat frame, double edge)
        {
            Cv2.Ellipse(frame, new Point(centerX, centerY), new Size(76, 76), edge, -19, 19,
                Scalar.All(235), -1);
        }

        static void DrawArrow(Mat frame, double angle)
        {
            var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
            Point Vertex(double x, double y) => new((int)Math.Round(167.5 + x * cos - y * sin),
                (int)Math.Round(124.5 + x * sin + y * cos));
            Cv2.FillPoly(frame, new[] { new[] { Vertex(11, 0), Vertex(-9, 10), Vertex(-5, 0), Vertex(-9, -10) } },
                new Scalar(250, 220, 25));
        }
    }
}
