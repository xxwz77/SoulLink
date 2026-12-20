using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneTracking
{
    private static bool Cut(Mat before, Mat after)
    {
        // Compare coarse tile means, insensitive to the motion of fine texture.
        var a = before.AsSpan<byte>();
        var b = after.AsSpan<byte>();
        int changes = 0;
        for (int y = 0; y < Height / 2; y += 60)
        for (int x = 0; x < Width / 2; x += 60)
        {
            int delta = 0;
            for (int j = y + 7; j < y + 60; j += 15)
            for (int i = j * (Width / 2) + x + 7, end = i + 60; i < end; i += 15)
                delta += b[i] - a[i];
            changes += Math.Abs(delta);
        }
        return changes > 16 * 9 * 16 * 44;
    }

    private bool Follow(Track track, Mat frame)
    {
        var r = track.Box;
        if (track.Entity is { Monster: true } && r.Height <= 17 && r.Width >= 6 * r.Height)
            return FollowBar(track, frame);

        var box = new Rect(r.Left / 2, r.Top / 2,
            (r.Right + 1) / 2 - r.Left / 2, (r.Bottom + 1) / 2 - r.Top / 2);
        using var a = new Mat(previous, box);
        using var b = new Mat(current, box);
        double difference = Cv2.Norm(a, b, NormTypes.L1);
        if (track.Entity is { IsUi: true })
            return difference < 14 * box.Width * box.Height && Detail(b);

        const int margin = 40;
        var area = new Rect(box.X - margin, box.Y - margin, box.Width + 2 * margin,
            box.Height + 2 * margin) & new Rect(0, 0, previous.Width, previous.Height);
        using var prior = new Mat(previous, area);
        using var now = new Mat(current, area);
        // Repeated capture. A flat patch alone cannot hold a missing track.
        if (difference == 0 && Detail(b)) return true;

        // Half-resolution pixel centers, relative to this object only. Never
        // substitute scene-wide pan or extrapolate a velocity across a gap.
        var outline = Array.ConvertAll(track.Face, p => new Point(
            (int)Math.Round((p.X - .5) / 2) - area.X, (int)Math.Round((p.Y - .5) / 2) - area.Y));
        using var inside = new Mat(area.Height, area.Width, MatType.CV_8UC1, Scalar.Black);
        Cv2.FillPoly(inside, [outline], Scalar.White);
        Cv2.Polylines(inside, [outline], true, Scalar.Black, 4);
        var corners = Cv2.GoodFeaturesToTrack(prior, 24, .005, 4, inside, 3, false, .04);
        // Flat faces can still have well constrained silhouette corners.
        var seeds = new Point2f[corners.Length + Math.Min(12, outline.Length)];
        corners.CopyTo(seeds, 0);
        for (int i = 0; i < seeds.Length - corners.Length; i++)
        {
            var p = outline[i * outline.Length / (seeds.Length - corners.Length)];
            seeds[corners.Length + i] = new(p.X, p.Y);
        }
        // On an almost uniform face the only textured pixels in a corner
        // window may be scenery. Track membership of its narrow luma range
        // instead, retaining the original images for independent validation.
        Mat source = prior, target = now;
        if (corners.Length < 4)
        {
            Cv2.MeanStdDev(prior, out Scalar mean, out Scalar deviation, inside);
            if (deviation.Val0 < 4)
            {
                var low = Scalar.All(mean.Val0 - 8);
                var high = Scalar.All(mean.Val0 + 8);
                Cv2.InRange(prior, low, high, flatBefore);
                Cv2.InRange(now, low, high, flatNow);
                int iterations = Math.Clamp(Math.Min(box.Width, box.Height) / 12, 1, 3);
                Cv2.MorphologyEx(flatBefore, flatBefore, MorphTypes.Open, null, iterations: iterations);
                Cv2.MorphologyEx(flatNow, flatNow, MorphTypes.Open, null, iterations: iterations);
                source = flatBefore;
                target = flatNow;
            }
        }
        var guess = difference > 12 * box.Width * box.Height && Math.Min(box.Width, box.Height) < 48
            ? MatchPatch(a, now, box, area) : default;
        var flags = guess == default ? OpticalFlowFlags.None : OpticalFlowFlags.UseInitialFlow;
        Point2f[] moved = flags == 0 ? [] : Array.ConvertAll(seeds,
            p => new Point2f(p.X + guess.X, p.Y + guess.Y));
        Cv2.CalcOpticalFlowPyrLK(source, target, seeds, ref moved, out var ok, out var error,
            new Size(13, 13), 2, flags: flags);
        Point2f[] back = flags == 0 ? [] : Array.ConvertAll(moved,
            p => new Point2f(p.X - guess.X, p.Y - guess.Y));
        Cv2.CalcOpticalFlowPyrLK(target, source, moved, ref back, out var valid, out var reverse,
            new Size(13, 13), 2, flags: flags);
        List<Point2f> from = [], to = [];
        for (int i = 0; i < seeds.Length; i++)
        {
            if (ok[i] == 0 || valid[i] == 0 || error[i] > 20 || reverse[i] > 20 ||
                seeds[i].DistanceTo(back[i]) > 1 || seeds[i].DistanceTo(moved[i]) > 36) continue;
            from.Add(seeds[i]);
            to.Add(moved[i]);
        }
        if (from.Count < 3) return false;
        using var src = Mat.FromArray(from.ToArray());
        using var dst = Mat.FromArray(to.ToArray());
        using var inliers = new Mat();
        using var model = Cv2.EstimateAffinePartial2D(src, dst, inliers,
            RobustEstimationAlgorithms.RANSAC, 1.3, 48, .99, 5);
        if (model == null || model.Empty() || Cv2.CountNonZero(inliers) < Math.Max(3, from.Count * .60))
            return false;
        model.GetArray(out double[] m);
        double scale = double.Hypot(m[0], m[3]);
        if (scale is < .82 or > 1.22 || Math.Abs(m[3]) > .26 || m[0] <= 0) return false;

        double left = prior.Width, top = prior.Height, right = 0, bottom = 0;
        for (int i = 0; i < from.Count; i++)
        {
            if (inliers.At<byte>(i) == 0) continue;
            left = Math.Min(left, from[i].X);
            right = Math.Max(right, from[i].X);
            top = Math.Min(top, from[i].Y);
            bottom = Math.Max(bottom, from[i].Y);
        }
        if (right - left < box.Width * .23 || bottom - top < box.Height * .23 ||
            !SameFace(prior, now, inside, box, area, m) ||
            corners.Length < 4 && !SameEdges(source, target, outline, m)) return false;

        var face = new Point2f[track.Face.Length];
        for (int i = 0; i < face.Length; i++)
        {
            var p = track.Face[i];
            double x = (p.X - .5) / 2 - area.X, y = (p.Y - .5) / 2 - area.Y;
            var q = new Point2f((float)(2 * (m[0] * x + m[1] * y + m[2] + area.X) + .5),
                (float)(2 * (m[3] * x + m[4] * y + m[5] + area.Y) + .5));
            if (!(q.X >= 0 && q.X <= Width - 1 && q.Y >= 0 && q.Y <= Height - 1)) return false;
            face[i] = q;
        }
        track.Project(face);
        return true;
    }

    private static bool Detail(Mat image)
    {
        Cv2.MinMaxLoc(image, out double min, out double max);
        return max - min >= 14;
    }

    // Fast pan can move a small item by its own width. An isolated correlation
    // peak only seeds LK. It never supplies an unverified display position.
    private static Point MatchPatch(Mat patch, Mat now, Rect box, Rect area)
    {
        using var scores = new Mat();
        Cv2.MatchTemplate(now, patch, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double peak, out _, out Point best);
        if (peak < .8) return default;
        var delta = new Point(best.X + area.X - box.X, best.Y + area.Y - box.Y);
        if (Math.Abs(delta.X) < 8 && Math.Abs(delta.Y) < 8) return default;
        Cv2.Rectangle(scores, new Rect(best.X - box.Width / 2, best.Y - box.Height / 2,
            box.Width, box.Height), Scalar.Black, -1);
        Cv2.MinMaxLoc(scores, out _, out double second);
        return peak - second > .07 ? delta : default;
    }

    // A weakly textured face relies on silhouette corners, whose windows
    // include background. Check contrast across multiple independent edges.
    private static bool SameEdges(Mat prior, Mat now, Point[] outline, double[] m)
    {
        int count = 0, agree = 0;
        var a = outline[^1];
        foreach (var b in outline)
        {
            double d = Math.Max(1, a.DistanceTo(b));
            double nx = 3 * (b.Y - a.Y) / d, ny = 3 * (a.X - b.X) / d;
            for (double f = .1; f < 1; f += .2)
            {
                double x = a.X + (b.X - a.X) * f, y = a.Y + (b.Y - a.Y) * f;
                double u = m[0] * x + m[1] * y + m[2], v = m[3] * x + m[4] * y + m[5];
                int p = At(prior, x + nx, y + ny) - At(prior, x - nx, y - ny);
                if (Math.Abs(p) < 14) continue;
                int q = At(now, u + nx, v + ny) - At(now, u - nx, v - ny);
                if (Math.Sign(p) * q >= 10) agree++;
                count++;
            }
            a = b;
        }
        return count >= 5 && agree >= count * .55;

        static int At(Mat img, double x, double y) => img.At<byte>(
            Math.Clamp((int)Math.Round(y), 0, img.Height - 1), Math.Clamp((int)Math.Round(x), 0, img.Width - 1));
    }

    // The background can produce reversible flow even after an occlusion.
    // Check pixels throughout the reprojected interior, independently of LK.
    private static bool SameFace(Mat prior, Mat now, Mat mask, Rect box, Rect area, double[] m)
    {
        int total = 0, agree = 0;
        for (int y = box.Y - area.Y; y < box.Bottom - area.Y; y += Math.Max(1, box.Height / 12))
        for (int x = box.X - area.X; x < box.Right - area.X; x += Math.Max(1, box.Width / 12))
        {
            if (mask.At<byte>(y, x) == 0) continue;
            total++;
            int u = (int)Math.Round(m[0] * x + m[1] * y + m[2]);
            int v = (int)Math.Round(m[3] * x + m[4] * y + m[5]);
            if ((uint)u < now.Width && (uint)v < now.Height &&
                Math.Abs(prior.At<byte>(y, x) - now.At<byte>(v, u)) <= 24) agree++;
        }
        return total >= 4 && agree >= total * .68;
    }

    // Named health gauges are sometimes just three pixels tall. A flow
    // window would mostly measure the moving scenery above and below them.
    private static bool FollowBar(Track track, Mat frame)
    {
        var entity = track.Entity!;
        var box = track.Box;
        int dx = entity.IsUi ? 4 : 68, dy = entity.IsUi ? 3 : 44;
        var area = new Rect(box.X - dx, box.Y - dy, box.Width + dx * 2, box.Height + dy * 2) & Screen;
        using var region = new Mat(frame, area);
        using var mask = new Mat();
        Cv2.InRange(region, new Scalar(13, 42, 195), new Scalar(163, 134, 255), mask);
        Rect? found = null;
        foreach (var line in Cv2.FindContoursAsArray(mask, RetrievalModes.External, ContourApproximationModes.ApproxSimple))
        {
            var r = Cv2.BoundingRect(line);
            if (Math.Abs(r.Height - box.Height) > 2 || Math.Abs(r.Width - box.Width) > box.Width * .18 ||
                Cv2.ContourArea(line) < r.Width * (r.Height - 1) * .8 || r.Height < 3) continue;
            if (found != null) return false;
            found = new Rect(area.X + r.X, area.Y + r.Y, r.Width, r.Height);
        }
        if (found == null) return false;
        if (!entity.IsUi) track.Entity = entity with { Bounds = found.Value };
        return true;
    }
}
