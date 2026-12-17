namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static double ChordHeading(double axis, string first, string? second) =>
        axis + (SeatMovement.ChordOf(first + second) ?? throw new InvalidDataException("移动组合键无效。"));

    private static WorldPoint ProjectMotion(WorldPoint from, double heading, double length)
    {
        var (sin, cos) = Math.SinCos(heading * Math.PI / 180);
        return new(from.X - length * cos, from.Y - length * sin);
    }

    private sealed partial class RouteCourse
    {
        internal int AdditionalPassed { get; private set; }

        // A single pair of measured fixes can bracket several short ordinary
        // points. Prove each crossing in order on the same measured chord.
        // Never carry evidence between camera frames or over a mandatory step.
        internal int Crossed(WorldPoint from, WorldPoint here, double arrow)
        {
            double travel = from.DistanceTo(here);
            if (map == null || ScriptedEntry || travel is < .8 or > MaxStep || !double.IsFinite(arrow)) return 0;
            double heading = TargetHeading(from, here);
            if (Math.Abs(SeatVision.AngleDifference(heading, arrow)) > 32) return 0;
            var chord = new RouteSegment(from, here, Segment.Tolerance);
            var current = Segment;
            var (foot, along) = Segment.Locate(from);
            if (foot.DistanceTo(from) > Segment.Tolerance) return 0;
            double last = 0, walked = 0;
            for (int i = index; map.Node(i + 1) is { } next; i++)
            {
                var node = map.Node(i)!;
                if (i > index && node.Mode != map.Node(index)!.Mode) return 0;
                if (!Passable(node, next) || map.Segment(i+1) is not { } outgoing ||
                    outgoing.Start != current.End || current.Length < .1 ||
                    Math.Abs(SeatVision.AngleDifference(current.Heading(current.Length), outgoing.Heading(0))) > 65)
                    return 0;
                var (gate, at) = chord.Locate(node.Point);
                walked += current.Length - along;
                if (at <= last || gate.DistanceTo(node.Point) > current.Tolerance ||
                    walked > at * 1.5 + .5 || !Tracks(current, along, current.Length, chord, last, at))
                    return 0;

                // Never search around an entire fold to explain a short step.
                var (end, advance) = outgoing.Curve?.Project(here, 0, (travel - at) * 1.5 + 1)
                    ?? outgoing.Locate(here);
                if (advance > 0 && advance < outgoing.Length && end.DistanceTo(here) <= outgoing.Tolerance &&
                    Math.Abs(SeatVision.AngleDifference(outgoing.Heading(advance), arrow)) <= 32 &&
                    walked + advance <= travel * 1.5 + .5 &&
                    Tracks(outgoing, 0, advance, chord, at, travel))
                    return i - index + 1;
                if (advance < outgoing.Length - 1e-6) return 0;
                // Reaching the last vertex exactly must hand off to its own
                // arrival check, even when it is a target or an action.
                if (here.DistanceTo(next.Point) <= 1.35 &&
                    Tracks(outgoing, 0, outgoing.Length, chord, at, travel))
                    return i - index + 1;
                last = at;
                current = outgoing;
                along = 0;
            }
            return 0;
        }

        private static bool Tracks(RouteSegment line, double start, double end, RouteSegment chord, double a, double b)
        {
            if (b <= a || end <= start || end - start > (b-a)*1.5 + .5) return false;
            var p = chord.Ahead(chord.Start, a);
            var q = chord.Ahead(chord.Start, b);
            if (line.Corridor is { } corridor && !corridor.Allows(p, q)) return false;
            if (line.Curve == null) return true;
            var local = new RouteSegment(p, q, line.Tolerance);
            double heading = local.Heading(0);
            for (double s = start; s < end; s += .5)
                if (local.Offset(line.Curve.At(s)) > line.Tolerance ||
                    Math.Abs(SeatVision.AngleDifference(line.Heading(s), heading)) > 65) return false;
            return true;
        }

        internal bool AdvanceMeasured(WorldPoint from, WorldPoint here, double arrow)
        {
            int count = Crossed(from, here, arrow);
            if (count == 0) return false;
            AdditionalPassed = count - 1;
            return true;
        }

        internal bool PastUnconfirmed(WorldPoint point)
        {
            if (Segment.Length < .1 || Segment.Length - Segment.Along(point) > .05) return false;
            var (sin, cos) = Math.SinCos(Segment.Heading(Segment.Length) * Math.PI / 180);
            return (Segment.End.X-point.X)*cos + (Segment.End.Y-point.Y)*sin > .1;
        }

        // Check the actual eight-way chord before and after the camera trim.
        // A nearby obstacle can rule out the nominal chord even when the
        // continuous controller would stay inside the corridor.
        internal bool SafeChord(WorldPoint point, double axis, double desired, double span,
            ref double chord, ref double trim)
        {
            if (!double.IsFinite(axis) || !double.IsFinite(desired) || !double.IsFinite(span)) return false;
            var (foot, s) = Segment.Locate(point);
            double tangent = Segment.Heading(s);
            var corridor = Segment.Corridor;
            bool entering = corridor != null && s < .1 && point.DistanceTo(Segment.Start) <= 1.65 &&
                !corridor.Contains(point);
            double probe = Math.Min(span, Math.Max(.2, Segment.Length - s));
            bool Valid(double angle)
            {
                if (Math.Abs(SeatVision.AngleDifference(angle, tangent)) >= 89) return false;
                if (corridor == null) return true;
                var end = ProjectMotion(point, angle, probe);
                if (!entering) return corridor.AllowsForward(point, end);
                // The previous transit point may finish just before this
                // segment's flat start cap. Never bypass a hole on entry.
                return corridor.AvoidsHoles(point, end) &&
                    (corridor.Contains(end) || end.DistanceTo(foot) < point.DistanceTo(foot));
            }
            if (Valid(axis + chord) && (trim == 0 || Valid(axis + chord + trim))) return true;
            double best = double.PositiveInfinity;
            for (int i = -3; i <= 4; i++)
            {
                double angle = axis + 45*i;
                double error = Math.Abs(SeatVision.AngleDifference(angle, desired));
                if (error >= best || error > 65 || !Valid(angle)) continue;
                best = error;
                chord = 45*i;
                trim = 0;
            }
            return double.IsFinite(best);
        }

        internal static int WalkPulse(double speed) =>
            (int)Math.Clamp(1000 / (speed > 0 && double.IsFinite(speed) ? speed : 12), 30, 110);

        // Evaluate curvature over the response horizon, independently of the
        // shorter steering preview. A distant endpoint cannot hide an S bend.
        internal bool EaseAhead(WorldPoint point, MotionPrior prior, long now)
        {
            if (Segment.Curve == null) return false;
            double start = Segment.Along(point);
            double end = Math.Min(Segment.Length, start + Math.Clamp(prior.Lead(now) + 3, 5, 28));
            double heading = Segment.Heading(start);
            for (double s = start; s < end; s += 1)
                if (Math.Abs(SeatVision.AngleDifference(Segment.Heading(Math.Min(s+1,end)), heading)) >= 14)
                    return true;
            if (Segment.Corridor is not { } corridor) return false;
            return !corridor.Allows(point, Segment.Curve.At(end)) ||
                !corridor.Contains(ProjectMotion(point, heading + 90, 1.2)) ||
                !corridor.Contains(ProjectMotion(point, heading - 90, 1.2));
        }

        // Distance to the first mandatory stop across straight or curved
        // transit points. No credit for the route after that stop.
        internal double? UpcomingTarget(double remaining)
        {
            if (map == null || ScriptedEntry) return null;
            for (int i = index; remaining <= 100 && map.Node(i+1) is { } next; i++)
            {
                if (!Passable(map.Node(i)!, next) || map.Segment(i+1) is not { } leg) break;
                remaining += leg.Length;
                if (next.Type == "target") return remaining;
            }
            return null;
        }
    }
}
