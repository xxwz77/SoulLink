using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneObstacles
{
    private readonly record struct Flow(Point2f Here, Point2f Before);
    private const int MarginX = 34, MarginY = 22;

    // Track backwards from the visible silhouette. The return trip rejects
    // newly exposed floor, motion blur and many repetitive tile matches.
    private static Flow[] Measure(Mat gray, Mat prior, List<Shape> shapes)
    {
        // Spend the feature budget only on the faces and their local supports.
        // A detailed skyline must not crowd out a weakly textured foreground.
        using var mask = new Mat(Height, Width, MatType.CV_8UC1, Scalar.Black);
        foreach (var shape in shapes)
        {
            var b = shape.Box;
            Cv2.Rectangle(mask, new Rect(b.X - MarginX, b.Y - MarginY,
                b.Width + 2 * MarginX, b.Height + 2 * MarginY), Scalar.White, -1);
        }
        Cv2.Rectangle(mask, new Rect(Width / 2 - 52, 0, 105, 60), Scalar.Black, -1);
        Cv2.Rectangle(mask, new Rect(Width / 2 - 32, 0, 65, Height), Scalar.Black, -1);
        var points = Cv2.GoodFeaturesToTrack(gray, 200, .0015, 3.5, mask, 3, false, .04);
        if (points.Length < 14) return [];
        Point2f[] old = [], back = [];
        Cv2.CalcOpticalFlowPyrLK(gray, prior, points, ref old, out var ok, out var errors, new Size(11, 11), 2);
        Cv2.CalcOpticalFlowPyrLK(prior, gray, old, ref back, out var valid, out var residual, new Size(11, 11), 2);
        List<Flow> reliable = [];
        for (int i = 0; i < points.Length; i++)
        {
            var p = points[i];
            var q = old[i];
            if (ok[i] != 0 && valid[i] != 0 && errors[i] <= 13 && residual[i] <= 13 &&
                p.DistanceTo(back[i]) <= .7 && p.DistanceTo(q) <= 22 &&
                Visible((int)p.X, (int)p.Y) && Visible((int)q.X, (int)q.Y))
                reliable.Add(new(p, q));
        }
        return reliable.ToArray();
    }

    private static Track? Foreground(Shape shape, Flow[] flow, long now, out Rect oldBox)
    {
        oldBox = default;
        var box = shape.Box;
        List<Flow> face = [], surround = [];
        using var polygon = Mat.FromArray(shape.Outline);
        foreach (var sample in flow)
        {
            var p = sample.Here;
            double dx = Math.Max(box.Left - p.X, p.X - box.Right);
            double dy = Math.Max(box.Top - p.Y, p.Y - box.Bottom);
            if (dx <= 2 && dy <= 2 && Cv2.PointPolygonTest(polygon, p, true) >= -1.5)
                face.Add(sample);
            else if (dx <= MarginX && dy <= MarginY && (dx >= 6 || dy >= 6))
                surround.Add(sample);
        }
        if (face.Count < 4 || surround.Count < 10) return null;

        // Remove the local floor/camera transform, including zoom, tilt and
        // rotation. Background support must extend down to the object's base.
        using var here = Mat.FromArray(surround.Select(f => f.Here).ToArray());
        using var before = Mat.FromArray(surround.Select(f => f.Before).ToArray());
        using var inliers = new Mat();
        using var motion = Cv2.EstimateAffine2D(here, before, inliers, RobustEstimationAlgorithms.RANSAC,
            1.1, 96, .99, 5);
        if (motion == null || motion.Empty() || Cv2.CountNonZero(inliers) < Math.Max(8, surround.Count * .6)) return null;
        int above = 0, below = 0;
        for (int i = 0; i < surround.Count; i++)
        {
            if (inliers.At<byte>(i) == 0) continue;
            var p = surround[i].Here;
            if (p.Y < box.Top + box.Height * .6) above++;
            if (p.Y >= box.Bottom - 3) below++;
        }
        if (above < 3 || below < 3) return null;
        motion.GetArray(out double[] a);
        if (Math.Abs(a[0] - 1) > .2 || Math.Abs(a[4] - 1) > .2 ||
            Math.Abs(a[1]) > .18 || Math.Abs(a[3]) > .18) return null;

        double deltaX = 0, deltaY = 0, length = 0, moveX = 0, moveY = 0;
        double x0 = Width, x1 = 0, y0 = Height, y1 = 0;
        int count = 0;
        foreach (var (p, q) in face)
        {
            double x = a[0] * p.X + a[1] * p.Y + a[2];
            double y = a[3] * p.X + a[4] * p.Y + a[5];
            double baseline = double.Hypot(p.X - x, p.Y - y);
            double shift = double.Hypot(q.X - x, q.Y - y);
            // Faster than its surroundings, not a static UI patch on a moving
            // background. With no camera baseline, object motion is ambiguous.
            if (!(baseline >= .4 && shift is >= 1.2 and <= 15 &&
                p.DistanceTo(q) > baseline + .8 && (q.X - p.X) * (x - p.X) + (q.Y - p.Y) * (y - p.Y) > 0))
                continue;
            deltaX += q.X - x;
            deltaY += q.Y - y;
            length += shift;
            moveX += q.X - p.X;
            moveY += q.Y - p.Y;
            x0 = Math.Min(x0, p.X);
            x1 = Math.Max(x1, p.X);
            y0 = Math.Min(y0, p.Y);
            y1 = Math.Max(y1, p.Y);
            count++;
        }
        if (count < 4 || count < face.Count * .55 || double.Hypot(deltaX, deltaY) < .85 * length ||
            x1 - x0 < box.Width * .35 || y1 - y0 < box.Height * .4) return null;
        oldBox = new(box.X + (int)Math.Round(moveX / count), box.Y + (int)Math.Round(moveY / count),
            box.Width, box.Height);
        double parallax = length / count;
        // Bounded quality score, not a calibrated probability or metric depth.
        double confidence = .44 + .23 * count / face.Count + .17 * Math.Min(1, count / 10d)
            + .12 * Math.Min(1, parallax / 4);
        return new(box, count, parallax, confidence, now, false);
    }
}
