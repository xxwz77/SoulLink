using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    internal static bool HasIceContours(Mat frame) => WaterCourse.PaleContours(frame);

    private enum WeakTerrain { None, Water, Ice, Snow }

    // A prediction is only a search prior. It never becomes a Pose, advances
    // the route cursor, or supplies evidence for an action or a landing.
    private sealed class WaterCourse(RouteSegment line, double radius, SeatMotion motion)
    {
        private readonly double bearing = TargetHeading(line.Start, line.End);
        private WorldPoint? origin;
        private WorldPoint last, estimate;
        private long since, stamp, projectedAt;
        private double speed, speedDeviation, rotation;
        private int intervals;
        private long painted;
        internal double Uncertainty { get; private set; }
        internal bool HasSpeed => intervals >= 2;
        private double heldChord;
        internal bool SameInput(double? chord) => HasSpeed && chord == heldChord;
        internal bool NearWater { get; set; }
        internal double TrimDegrees { get; private set; }
        private int turns, driftSign;
        private long driftSince, lastTurn;
        private double errorBeforeTurn;
        private bool waitingForTurn;

        internal void Draw(GameWindow.NavigationOverlay? overlay, WorldPoint prior, double? scale, RouteProjection? route)
        {
            if (overlay == null || scale is not (>= .34 and <= 1.72) || Environment.TickCount64 - painted < 145) return;
            painted = Environment.TickCount64;
            Point Pixel(WorldPoint p) => RouteProjection.Project(prior, p, scale.Value, rotation);
            if (route != null) route.Paint(overlay, prior, scale.Value, rotation, estimate: true);
            else overlay.Draw([Pixel(line.Start), Pixel(line.End)], [], [], ["estimate"], [], [], true);
        }

        internal void Reset()
        {
            origin = null;
            intervals = 0;
            speed = speedDeviation = Uncertainty = 0;
            ResetSteering();
        }

        private void ResetSteering()
        {
            turns = driftSign = 0;
            TrimDegrees = 0;
            waitingForTurn = false;
        }

        private bool Aligned(double? arrow) => arrow is double heading &&
            Math.Abs(SeatVision.AngleDifference(heading, bearing)) <= 8;

        internal void Observe(Pose pose, long now, bool forward, double mapRotation, double chord = 0)
        {
            if (!forward || pose.WaitMs != 0 || motion != pose.Motion || !Aligned(pose.Arrow) ||
                line.Offset(pose.Point) > Math.Min(line.Tolerance, 1.4) ||
                Math.Abs(SeatVision.AngleDifference(mapRotation, 0)) > 4)
            {
                Reset();
                return;
            }
            if (now - stamp > 480 || now <= stamp || chord != heldChord) Reset();
            heldChord = chord;
            ResetSteering();
            estimate = last = pose.Point;
            Uncertainty = 0;
            projectedAt = stamp = now;
            rotation = mapRotation;
            if (origin is WorldPoint from)
            {
                long dt = now - since;
                if (dt < 225 || dt < 460 && from.DistanceTo(last) < 1.35) return;
                double measured = 1000 * from.DistanceTo(last) / dt;
                if (dt > 760 || measured is < 2 or > 60 || !double.IsFinite(measured) ||
                    Math.Abs(SeatVision.AngleDifference(TargetHeading(from, last), bearing)) > 14 ||
                    intervals > 0 && Math.Abs(measured - speed) > speed * .35) Reset();
                else
                {
                    if (intervals != 0)
                        speedDeviation = Math.Max(Math.Abs(measured - speed), speedDeviation * .7);
                    speed = intervals++ == 0 ? measured : .6 * speed + .4 * measured;
                }
            }
            origin = last;
            since = now;
        }

        internal bool Predict(long now, double? arrow, SeatMotion current, out WorldPoint expected,
            bool ice = false, double coastSeconds = 0, bool snow = false, bool steer = false)
        {
            TrimDegrees = 0;
            expected = last;
            long elapsed = now - stamp;
            if (!HasSpeed || elapsed is <= 0 or > 8000 || now <= projectedAt ||
                steer && now - projectedAt > 450 || waitingForTurn && (!steer || ice || snow) ||
                current != motion || arrow is not double heading || !Aligned(heading + rotation))
                return false;
            double distance = elapsed * speed / 1000;
            double time = elapsed / 1000d;
            double uncertainty = 1.25 + speedDeviation * time + (snow ? .22 : ice ? .16 : .10) * distance + .35 * time;
            double maxDistance = snow ? 7 : ice ? 12 : 48;
            double maxUncertainty = snow ? 3.2 : ice ? 5 : 10;
            var foot = line.Project(last);
            // Leave braking room for speed changes and recognition latency.
            if (snow && elapsed > 800 || ice && elapsed > 1200 || distance > maxDistance || uncertainty > maxUncertainty ||
                distance + uncertainty + radius + Math.Max(3, speed * (.45 + coastSeconds)) >= foot.DistanceTo(line.End) ||
                (now - projectedAt) * speed / 1000 > 28)
                return false;
            // Integrate actual observed heading instead of snapping the
            // estimate onto the guide. Otherwise lateral error is invisible.
            var (sin, cos) = Math.SinCos((heading + rotation) * Math.PI / 180);
            double step = (now - projectedAt) * speed / 1000;
            var next = new WorldPoint(estimate.X - cos * step, estimate.Y - sin * step);
            if (line.Offset(next) > line.Tolerance) return false;
            if (steer && !ice && !snow && !TrackHeading(now, next, heading + rotation)) return false;
            projectedAt = now;
            Uncertainty = uncertainty;
            expected = estimate = next;
            return true;
        }

        // A verified chord is already held. Only a persistent heading error can
        // authorize a small trim. Never align to the predicted position alone.
        private bool TrackHeading(long now, WorldPoint next, double facing)
        {
            double error = SeatVision.AngleDifference(bearing, facing);
            if (waitingForTurn)
            {
                if (now - lastTurn < 160) return true;
                if (Math.Abs(error) > Math.Abs(errorBeforeTurn) - 2)
                    return now - lastTurn < 550;
                waitingForTurn = false;
            }
            if (Math.Abs(error) < 3 || turns > 0 && now - lastTurn < 650)
            {
                driftSign = 0;
                return true;
            }
            if (driftSign != Math.Sign(error))
            {
                driftSign = Math.Sign(error);
                driftSince = now;
                return true;
            }
            if (now - driftSince < 120 || turns >= 3) return true;
            var ahead = line.Ahead(next, RouteCourse.Lookahead(speed));
            double desired = SeatVision.AngleDifference(TargetHeading(next, ahead), facing);
            if (Math.Sign(desired) != driftSign || Math.Abs(desired) < 3) return true;
            TrimDegrees = Math.CopySign(Math.Min(5, Math.Min(Math.Abs(desired), Math.Abs(error))), error);
            turns++;
            lastTurn = now;
            errorBeforeTurn = error;
            waitingForTurn = true;
            driftSign = 0;
            return true;
        }

        internal bool Plausible(WorldPoint prior, WorldPoint fix, double uncertainty = 0) =>
            line.Offset(fix) <= 4.5 && fix.DistanceTo(prior) <= 2 + Math.Max(uncertainty, Uncertainty) &&
            fix.DistanceTo(line.End) <= last.DistanceTo(line.End) + 1;

        internal static WeakTerrain Classify(Mat frame, bool crossing, out bool veiled)
        {
            if (PaleContours(frame, out bool faint, out veiled)) return faint ? WeakTerrain.Snow : WeakTerrain.Ice;
            return OpenWater(frame, crossing) ? WeakTerrain.Water : WeakTerrain.None;
        }

        // Sample only the annulus, excluding the character and the HUD rim.
        // Blue-green, predominantly uniform terrain is positive evidence;
        // a missing feature match alone never authorizes continuing forward.
        internal static bool OpenWater(Mat frame, bool crossing = false)
        {
            var box = SeatVision.MiniMap;
            if (frame.Width < box.Right || frame.Height < box.Bottom || frame.Type() != MatType.CV_8UC3)
                return false;
            int count = 0, blue = 0;
            double sum = 0, squares = 0;
            for (int y = -88; y <= 88; y += 8)
            for (int x = -88; x <= 88; x += 8)
            {
                if (x*x + y*y is < 1024 or > 7744) continue;
                var p = frame.At<Vec3b>(box.Y + box.Height/2 + y, box.X + box.Width/2 + x);
                ++count;
                if (p.Item0 < 85 || p.Item0 - p.Item2 < 25 || p.Item1 - p.Item2 < 12 ||
                    p.Item0 + 12 < p.Item1) continue;
                ++blue;
                sum += p.Item1;
                squares += p.Item1 * p.Item1;
            }
            return blue >= count * (crossing ? .55 : .75) && sum/blue < 185 &&
                squares/blue - Math.Pow(sum/blue, 2) <= 24*24;
        }

        // A flat white panel or a uniform blue-white veil has no trustworthy
        // contour. Require faint local structure in several parts of the map.
        internal static bool PaleContours(Mat frame) => PaleContours(frame, out _, out _);

        private static bool PaleContours(Mat frame, out bool faint, out bool veiled)
        {
            var box = SeatVision.MiniMap;
            faint = veiled = false;
            if (frame.Width < box.Right || frame.Height < box.Bottom || frame.Type() != MatType.CV_8UC3) return false;
            int total = 0, pale = 0, faintEdges = 0, strongEdges = 0;
            Span<int> edges = stackalloc int[4];
            edges.Clear();
            for (int y = -68; y <= 68; y += 5)
            for (int x = -68; x <= 68; x += 5)
            {
                if (x*x + y*y is < 900 or > 4624) continue;
                int row = box.Y + box.Height/2 + y, col = box.X + box.Width/2 + x;
                var p = frame.At<Vec3b>(row, col);
                ++total;
                if (p.Item1 is < 145 or > 246 || p.Item0 < p.Item1 - 6 ||
                    p.Item0 - p.Item2 is < -4 or > 82 || p.Item2 < 100) continue;
                ++pale;
                int dx = Math.Abs(p.Item1 - frame.At<Vec3b>(row, col+4).Item1);
                int dy = Math.Abs(p.Item1 - frame.At<Vec3b>(row+4, col).Item1);
                int gradient = Math.Max(dx, dy);
                if (gradient is < 3 or > 32) continue;
                if (gradient <= 8) ++faintEdges;
                else ++strongEdges;
                edges[(x < 0 ? 1 : 0) + (y < 0 ? 2 : 0)]++;
            }
            int regions = 0;
            foreach (int count in edges) if (count >= 6) ++regions;
            faint = faintEdges > strongEdges * 2;
            veiled = regions < 3 && pale >= total * .88 && strongEdges < 12;
            return pale >= total * .65 && regions >= 3;
        }
    }

    private WaterCourse? WaterLeg(WorldPoint end, double radius, SeatMotion motion, WorldPoint? start)
    {
        if (_mapLayer != null || start == null) return null;
        var segment = _routeMap?.ActiveSegment ?? new RouteSegment(start.Value, end, 1.6);
        if (segment.End != end || segment.Start.DistanceTo(end) < 12) return null;
        return new WaterCourse(segment, radius, motion);
    }
}
