using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Store only the last measured crop, never an extrapolation or a whole game frame.
    private readonly GroundFlow _groundFlow = new();

    private sealed class GroundFlow : IDisposable
    {
        internal const int LimitMs = 300;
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

        internal static bool Agrees(Mat first, Mat next, double dx, double dy)
        {
            double step = Math.Sqrt(dx*dx + dy*dy);
            if (!(step is >= .35 and <= 10)) return false;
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
            int votes = 0, usable = 0, quadrants = 0;
            double along = 0, side = 0;
            double tolerance = .7 + .25 * step;
            for (int i = 0; i < old.Length; i++)
            {
                var p = moved[i];
                if (ok[i] == 0 || reverse[i] == 0 || error[i] >= 14 || residual[i] >= 14 ||
                    old[i].DistanceTo(back[i]) >= .7 || !(p.X >= 0 && p.X < b.Width && p.Y >= 0 && p.Y < b.Height) ||
                    after.At<byte>((int)p.Y,(int)p.X) == 0) continue;
                usable++;
                double x = p.X - old[i].X, y = p.Y - old[i].Y;
                if ((x-dx)*(x-dx) + (y-dy)*(y-dy) > tolerance*tolerance) continue;
                votes++;
                along += x*dx + y*dy;
                side += x*dy - y*dx;
                quadrants |= 1 << ((old[i].X > a.Width/2 ? 1 : 0) + (old[i].Y > a.Height/2 ? 2 : 0));
            }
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
