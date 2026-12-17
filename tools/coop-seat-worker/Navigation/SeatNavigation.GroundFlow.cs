using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Store only the last measured crop, never an extrapolation or a whole game frame.
    private readonly GroundFlow _groundFlow = new();

    private sealed class GroundFlow : IDisposable
    {
        internal const int LimitMs = 300;
        internal const int BridgeMs = 1600;
        private Mat? reference;
        private MotionPrior? leg;
        private long at;

        public void Remember(Mat frame, MotionPrior current, long fix)
        {
            using var crop = new Mat(frame, SeatVision.MiniMap);
            crop.CopyTo(reference ??= new Mat());
            leg = current;
            at = fix;
        }

        public bool Supports(Mat frame, MotionPrior? current, long fix, WorldPoint from, WorldPoint predicted,
            double scale, double rotation)
        {
            if (reference == null || leg != current || fix != at || scale is not (>= .34 and <= 1.72)) return false;
            using var crop = new Mat(frame, SeatVision.MiniMap);
            var (sin, cos) = Math.SinCos(rotation * Math.PI / 180);
            double x = (predicted.X - from.X) / scale, y = (predicted.Y - from.Y) / scale;
            return Agrees(reference, crop, x*cos + y*sin, y*cos - x*sin);
        }

        // Track the moving terrain in a fixed annulus. All comparisons are to
        // the original fix. The arrow and fixed rim cannot vote for no motion.
        private static Mat Mask(Mat src)
        {
            var mask = new Mat(src.Size(), MatType.CV_8UC1, Scalar.Black);
            var center = new Point(src.Width / 2, src.Height / 2);
            Cv2.Circle(mask, center, 85, Scalar.White, -1);
            Cv2.Circle(mask, center, 25, Scalar.Black, -1);
            using var hi = new Mat();
            Cv2.InRange(src, Scalar.All(235), Scalar.All(255), hi);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(9,9));
            Cv2.Dilate(hi, hi, kernel);
            mask.SetTo(Scalar.Black, hi);
            return mask;
        }

        // The last absolute fix remains the origin, even across multiple missing
        // frames. Only keep a held chord alive. No turns, arrivals or key presses.
        internal WorldPoint? Track(Mat frame, MotionPrior current, long fix, long elapsed,
            WorldPoint from, WorldPoint goal, double scale, double rotation, double? arrow)
        {
            if (reference == null || leg != current || fix != at || elapsed is <= 0 or > BridgeMs ||
                scale is not (>= .34 and <= 1.72) || arrow is not double facing ||
                !double.IsFinite(facing) || !double.IsFinite(rotation) || from.DistanceTo(goal) < 10 ||
                Math.Abs(SeatVision.AngleDifference(TargetHeading(from, goal), facing)) > 14) return null;
            using var crop = new Mat(frame, SeatVision.MiniMap);
            if (!TryFlow(reference, crop, null, out var shift)) return null;
            var (sin, cos) = Math.SinCos(rotation * Math.PI / 180);
            var point = new WorldPoint(from.X + (shift.X*cos - shift.Y*sin)*scale,
                from.Y + (shift.X*sin + shift.Y*cos)*scale);
            double travel = from.DistanceTo(point);
            if (travel < Math.Max(.16, elapsed * .0013) || travel > Math.Min(8, 1 + elapsed * .012) ||
                point.DistanceTo(goal) < 8 || new RouteSegment(from, goal, 1.6).Offset(point) > 1.6 ||
                Math.Abs(SeatVision.AngleDifference(TargetHeading(from, point), facing)) > 22) return null;
            return point;
        }

        internal static bool Agrees(Mat first, Mat next, double dx, double dy) =>
            TryFlow(first, next, new Point2d(dx, dy), out _);

        private static bool TryFlow(Mat first, Mat next, Point2d? expected, out Point2d shift)
        {
            shift = default;
            using var a = new Mat();
            using var b = new Mat();
            Cv2.CvtColor(first, a, ColorConversionCodes.BGR2GRAY);
            Cv2.CvtColor(next, b, ColorConversionCodes.BGR2GRAY);
            using var before = Mask(first);
            using var after = Mask(next);
            var old = Cv2.GoodFeaturesToTrack(a, 80, .015, 8, before, 3, false, .04);
            if (old.Length < 12) return false;
            Point2f[] moved = [], back = [];
            Cv2.CalcOpticalFlowPyrLK(a, b, old, ref moved, out var ok, out var error, new Size(15,15), 2);
            Cv2.CalcOpticalFlowPyrLK(b, a, moved, ref back, out var reverse, out var residual, new Size(15,15), 2);
            Span<double> xs = stackalloc double[old.Length], ys = stackalloc double[old.Length];
            Span<int> sectors = stackalloc int[old.Length];
            int usable = 0;
            for (int i = 0; i < old.Length; i++)
            {
                var p = moved[i];
                if (ok[i] == 0 || reverse[i] == 0 || error[i] >= 14 || residual[i] >= 14 ||
                    old[i].DistanceTo(back[i]) >= .7 || !(p.X >= 0 && p.X < b.Width && p.Y >= 0 && p.Y < b.Height) ||
                    after.At<byte>((int)p.Y,(int)p.X) == 0) continue;
                xs[usable] = p.X - old[i].X;
                ys[usable] = p.Y - old[i].Y;
                sectors[usable++] = 1 << ((old[i].X > a.Width/2 ? 1 : 0) + (old[i].Y > a.Height/2 ? 2 : 0));
            }
            if (usable < 12) return false;
            static double Median(Span<double> values)
            {
                Span<double> sorted = stackalloc double[values.Length];
                values.CopyTo(sorted);
                sorted.Sort();
                return sorted[sorted.Length / 2];
            }
            double dx = expected?.X ?? Median(xs[..usable]), dy = expected?.Y ?? Median(ys[..usable]);
            double step = double.Hypot(dx, dy);
            if (!double.IsFinite(step) || step < (expected.HasValue ? .35 : .12) || step > 10) return false;
            int votes = 0, quadrants = 0;
            double along = 0, side = 0;
            double tolerance = expected.HasValue ? .7 + .25 * step : .45 + .09 * step;
            for (int i = 0; i < usable; ++i)
            {
                double x = xs[i], y = ys[i];
                if ((x-dx)*(x-dx) + (y-dy)*(y-dy) > tolerance*tolerance) continue;
                votes++;
                along += x*dx + y*dy;
                side += x*dy - y*dx;
                quadrants |= sectors[i];
            }
            shift = new(dx, dy);
            return votes >= 12 && votes*4 >= usable*3 && votes*3 >= old.Length &&
                System.Numerics.BitOperations.PopCount((uint)quadrants) >= 3 &&
                along >= .45 * votes * step * step && Math.Abs(side) <= .38 * along;
        }

        public void Dispose()
        {
            reference?.Dispose();
            reference = null;
            leg = null;
        }
    }
}
