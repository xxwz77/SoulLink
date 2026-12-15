using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyCameraHeading()
    {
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
