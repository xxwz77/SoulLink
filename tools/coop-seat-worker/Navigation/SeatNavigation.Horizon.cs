namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private bool SteerFlightBend(AirTrack track, Pose pose, WorldPoint aim, double distance,
        double radius, SeatMovement movement)
    {
        if (pose.Motion != SeatMotion.Flying || track.Correcting || pose.Forward is not double axis) return false;
        double relative = SeatVision.AngleDifference(TargetHeading(pose.Point, aim), axis);
        if (Math.Abs(relative) > 50) return false;
        var keys = DirectionKeys(TravelDirection(relative, distance, radius, null));
        _ct.ThrowIfCancellationRequested();
        track.Interrupt();
        movement.Hold(keys.First, keys.Second, false);
        return true;
    }

    private sealed class RouteHorizon(WorldPoint point, WorldPoint? incoming, WorldPoint? outgoing,
        double bend, double farther, (double Distance, double Angle)[] bends)
    {
        internal static RouteHorizon? Read(SeatWaypoint[] nodes, int index, WorldPoint? legStart = null)
        {
            var node = nodes[index];
            if (!Plain(node) || index + 1 >= nodes.Length || !Connects(node, nodes[index + 1])) return null;
            WorldPoint? incoming = legStart ?? (index > 0 && Plain(nodes[index - 1]) && nodes[index - 1].Mode == node.Mode
                ? nodes[index - 1].Point : null);
            WorldPoint next = nodes[index + 1].Point;
            double turn = Bend(incoming, node.Point, next);
            double travelled = 0;
            var upcoming = new List<(double Distance, double Angle)>();
            WorldPoint from = node.Point;
            for (int i = index + 1; i < nodes.Length && i <= index + 8; i++)
            {
                var current = nodes[i];
                travelled += from.DistanceTo(current.Point);
                if (!Plain(current) || i + 1 == nodes.Length || !Connects(current, nodes[i + 1])) break;
                double corner = Bend(from, current.Point, nodes[i + 1].Point);
                if (corner >= 12) upcoming.Add((travelled, corner));
                if (corner > 32) break;
                from = current.Point;
            }
            return new RouteHorizon(node.Point, incoming, next, turn, travelled, upcoming.ToArray());
        }

        internal bool AllowsCarry => bend <= 32;
        internal double StopCredit => AllowsCarry ? farther : 0;

        internal bool SlowForBend(double distance, double radius, MotionPrior prior, long now)
        {
            double speed = prior.ApproachSpeed(now);
            if (speed <= 0) return false;
            double span = prior.Lead(now) + speed * prior.Cadence + radius;
            if (bend >= 12 && distance <= span * TurnFraction(bend)) return true;
            foreach (var (ahead, angle) in bends)
                if (distance + ahead <= span * TurnFraction(angle)) return true;
            return false;
        }

        // Sprint is binary. Shape the lead distance rather than sending
        // rapid key pulses to approximate a continuous speed command.
        private static double TurnFraction(double angle)
        {
            double t = Math.Clamp((angle - 12) / 23, 0, 1);
            return .35 + .65 * t * t * (3 - 2 * t);
        }

        internal WorldPoint? Aim(WorldPoint actual, double radius, MotionPrior? prior, long now)
        {
            if (incoming is not { } start || outgoing is not { } next || bend is < 12 or > 32 ||
                prior is null || prior.ApproachSpeed(now) <= 0) return null;
            double remaining = actual.DistanceTo(point);
            if (remaining <= radius || remaining >= Math.Clamp(prior.Lead(now) + radius, radius, 11)) return null;
            var leg = new RouteSegment(start, point, radius);
            if (leg.Offset(actual) > radius * .5) return null;
            // Keep the chord close enough to the real waypoint to still hit its arrival circle.
            double length = point.DistanceTo(next);
            double look = Math.Min(length * .35, Math.Min(radius * .9, prior.Lead(now) * .4));
            return new WorldPoint(point.X + (next.X - point.X) * look / length,
                point.Y + (next.Y - point.Y) * look / length);
        }

        private static bool Plain(SeatWaypoint node) => Transit(node) &&
            node is { Mode: "walk" or "run" or "dash" or "fly", Action: "", LandingDelay: 0, DirectGlide: false };

        private static bool Connects(SeatWaypoint from, SeatWaypoint to) =>
            from.Curve == null && to.Curve == null && from.Corridor == null && to.Corridor == null && to.Type is "path" or "target" &&
            to.Mode == from.Mode && from.Point.DistanceTo(to.Point) >= .1;

        private static double Bend(WorldPoint? before, WorldPoint at, WorldPoint after) => before is { } start &&
            start.DistanceTo(at) >= .1 ? Math.Abs(SeatVision.AngleDifference(TargetHeading(at, after), TargetHeading(start, at))) : 0;
    }
}
