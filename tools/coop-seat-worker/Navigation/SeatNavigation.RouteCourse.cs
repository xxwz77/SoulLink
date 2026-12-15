namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Compile the world-space route before any screen input. The map is
    // immutable for the run. Position fixes, retry cursors and controller
    // history never enter this object.
    private sealed class NavigationMap
    {
        private readonly record struct Leg(RouteSegment Segment, bool ScriptedEntry, double? Incoming);
        private readonly Leg?[] legs;
        private readonly WorldPoint?[] arrivals;

        internal NavigationMap(SeatWaypoint[] nodes, IReadOnlyDictionary<int, SeatTeleportPoint> teleports)
        {
            legs = new Leg?[nodes.Length];
            arrivals = new WorldPoint?[nodes.Length];
            WorldPoint? prior = null;
            bool scriptedEntry = false;
            double? incoming = null;
            for (int i = 0; i < nodes.Length; ++i)
            {
                var node = nodes[i];
                if (node.Type == "teleport")
                {
                    prior = arrivals[i] = teleports[node.Id].Arrival;
                    incoming = null;
                    scriptedEntry = false;
                    continue;
                }
                if (node.Type == "orientation")
                {
                    scriptedEntry |= RouteCourse.MovesOrigin(node);
                    continue;
                }
                if (prior is WorldPoint start)
                {
                    legs[i] = new Leg(new(start, node.Point, 1.6), scriptedEntry, incoming);
                    if (start.DistanceTo(node.Point) > 1)
                        incoming = scriptedEntry ? null : TargetHeading(start, node.Point);
                }
                prior = node.Point;
                scriptedEntry = false;
            }
        }

        internal WorldPoint Arrival(int index) => arrivals[index] ?? throw new InvalidDataException("缺少传送落点。");
        internal RouteSegment? Segment(int index) => legs[index]?.Segment;
        internal RouteCourse? Controller(int index) => legs[index] is { } leg
            ? new RouteCourse(leg.Segment, leg.ScriptedEntry, leg.Incoming) : null;
    }

    private sealed class RouteCourse(RouteSegment segment, bool scriptedEntry = false, double? incoming = null)
    {
        internal RouteSegment Segment { get; } = segment;
        internal bool ScriptedEntry { get; } = scriptedEntry;
        internal (Pose Pose, long At)? FlightArrival { get; set; }

        internal static bool MovesOrigin(SeatWaypoint node) =>
            node.Type == "orientation" && node.Commands.Any(c =>
                c.Name is "keydown" or "hold" or "keypress" && c.Key is "W" or "A" or "S" or "D");

        // Only a straight continuation has stopping distance beyond this node.
        // In particular the first turn after a teleport uses the actual spawn.
        internal bool Straight(SeatWaypoint current, SeatWaypoint? next) =>
            next is { Type: "path" or "target" } && current.Mode == next.Mode &&
            Transit(current) && current.Action == "" && !current.DirectGlide &&
            Segment.Start.DistanceTo(Segment.End) > .1 && Segment.End.DistanceTo(next.Point) > .1 &&
            Math.Abs(SeatVision.AngleDifference(TargetHeading(Segment.Start, Segment.End),
                TargetHeading(Segment.End, next.Point))) <= 2;

        // Turn only after a measured arrival. A plain ground corner does
        // not need a stationary double fix or a complete release of keys.
        internal bool RollingCorner(SeatWaypoint node, SeatWaypoint? next) =>
            node is { Type: "path", Mode: "walk" or "run" or "dash", Action: "", SyncPoint: "", DirectGlide: false } &&
            next is { Type: "path" or "target", Mode: "walk" or "run" or "dash", DirectGlide: false } &&
            Segment.Start.DistanceTo(Segment.End) > 1.35 && Segment.End.DistanceTo(next.Point) > 1.35 &&
            Math.Abs(SeatVision.AngleDifference(TargetHeading(Segment.Start, Segment.End),
                TargetHeading(Segment.End, next.Point))) <
                (Segment.Start.DistanceTo(Segment.End) > 2 && Segment.End.DistanceTo(next.Point) > 4 ? 115 : 45);

        // Follow the original polyline. Only blend tangents while approaching
        // a plain ground vertex, and bound the miss at that vertex by the
        // actual arrival radius. Never replace the measured arrival test.
        internal double CurveBearing(double desired, Pose pose, double speed, double radius,
            SeatWaypoint node, SeatWaypoint? next)
        {
            if (ScriptedEntry || !RollingCorner(node, next) || next == null ||
                node.Mode != next.Mode || next.Action != "" || next.SyncPoint != "" ||
                pose.Motion != SeatMotion.Normal || pose.WaitMs != 0 || !double.IsFinite(speed) || speed <= 0 ||
                Segment.Offset(pose.Point) > radius * .5) return desired;
            double incoming = TargetHeading(Segment.Start, Segment.End);
            double outgoing = TargetHeading(Segment.End, next.Point);
            double bend = SeatVision.AngleDifference(outgoing, incoming);
            if (Math.Abs(bend) is <= 2 or > 45) return desired;
            double remaining = pose.Point.DistanceTo(Segment.End);
            double look = Math.Min(Math.Clamp(speed * .55, 3.5, 9), Segment.End.DistanceTo(next.Point));
            if (remaining <= radius || remaining >= look) return desired;
            double x = (look - remaining) / (look - radius);
            double through = TargetHeading(pose.Point, Segment.End);
            double bias = SeatVision.AngleDifference(desired, through) + bend * .5 * x * x * (3 - 2 * x);
            double limit = Math.Asin(radius * .75 / remaining) * 180 / Math.PI;
            return through + Math.Clamp(bias, -limit, limit);
        }

        internal double Bearing(WorldPoint point, double speed)
        {
            // A sub-pixel error in the minimap should not steer the camera
            // left and right. Outside the noise band converge along this leg.
            // Orientation macros own the movement up to their exit. The
            // file specifies the next destination, not a return to the chord.
            if (ScriptedEntry) return TargetHeading(point, Segment.End);
            var foot = Segment.Project(point);
            if (foot.DistanceTo(Segment.End) < 2) return TargetHeading(point, Segment.End);
            double offset = point.DistanceTo(foot);
            if (offset <= .25) return TargetHeading(foot, Segment.End);
            // Subtract the noise band continuously. A hard switch from
            // parallel travel to a full correction makes a slow walk weave.
            var origin = new WorldPoint(point.X + (foot.X - point.X) * .25 / offset,
                point.Y + (foot.Y - point.Y) * .25 / offset);
            return TargetHeading(origin, Segment.Ahead(point, Math.Clamp(speed * .6, 9, 11)));
        }

        private (WorldPoint Point, long At)? stride;
        private double convergence;
        internal double Follow(Pose pose, double speed, long now, bool moving)
        {
            var point = pose.Point;
            double aim = Bearing(point, speed);
            if (ScriptedEntry || !moving || pose.WaitMs > 0 || pose.Motion != SeatMotion.Normal ||
                stride is not { } prior || now - prior.At is < 0 or > 550)
            {
                stride = (point, now);
                convergence = 0;
                return aim;
            }
            double offset = Segment.Offset(point);
            double travel = point.DistanceTo(prior.Point);
            if (now - prior.At >= 110 && travel >= 1.1)
            {
                double gain = Segment.Offset(prior.Point) - offset;
                // Ignore subpixel chatter. Look slightly further down the leg
                // when already returning and steer in sooner when drifting away.
                convergence = Math.Abs(gain) < .35 ? 0 : Math.Clamp(gain / travel, -.7, .7);
                stride = (point, now);
            }
            if (offset < Segment.Tolerance || point.DistanceTo(Segment.End) < 4 || convergence == 0)
                return aim;
            var foot = Segment.Project(point);
            if (foot.DistanceTo(Segment.End) < 3) return aim;
            double straight = TargetHeading(foot, Segment.End);
            double correction = SeatVision.AngleDifference(aim, straight);
            double damping = Math.Clamp(convergence * 9, -5, 5);
            return straight + Math.CopySign(Math.Max(0, Math.Abs(correction) - damping), correction);
        }

        // A second jump near the end of a leg can carry the actor past
        // the next turn. Keep steering on the ground while closing in.
        // A blocked approach can jump again after a measured stall.
        internal sealed class JumpApproach
        {
            private long? lastProgress;
            private double best;

            internal bool Approaching(double remaining, long wait, long now)
            {
                if (remaining > 3.6 || wait > 0)
                {
                    lastProgress = null;
                    return false;
                }
                if (lastProgress == null || remaining < best - .35)
                {
                    best = remaining;
                    lastProgress = now;
                }
                if (now - lastProgress < 750) return true;
                lastProgress = null;
                return false;
            }
        }

        // A jump immediately into a climb needs forward momentum. Do not
        // commit the first jump on the same frame that changes the keys.
        internal static bool RunUpToClimb(long elapsed, double remaining, double desired, double? facing)
        {
            if (remaining <= 6 || elapsed >= 280) return false;
            return elapsed < 100 || facing is not double actual ||
                Math.Abs(SeatVision.AngleDifference(desired, actual)) > 14;
        }

        // A wall can prevent enough displacement to verify a small camera
        // trim. Only after sustained contact on one chord, require the
        // observed arrow and the authored leg to corroborate that chord.
        internal bool ContactAligned(Pose pose, double? chord) =>
            pose is { Motion: SeatMotion.Normal, WaitMs: 0, Forward: double axis, Arrow: double arrow } &&
            chord is double held && Math.Abs(SeatVision.AngleDifference(arrow, axis + held)) <= 10 &&
            Math.Abs(SeatVision.AngleDifference(arrow, Bearing(pose.Point, 0))) <= 14;

        // After sustained ground contact, recover toward the line. At
        // a blocked vertex use the inside of the authored turn, staying
        // within the corridor. No random left/right choice or new waypoint.
        internal double? ContactCorrection(WorldPoint point)
        {
            if (ScriptedEntry || point.DistanceTo(Segment.End) < 3 || Segment.Offset(point) > Segment.Tolerance)
                return null;
            double along = TargetHeading(Segment.Start, Segment.End);
            var (sin, cos) = Math.SinCos(along * Math.PI / 180);
            double side = (point.X - Segment.Start.X) * sin - (point.Y - Segment.Start.Y) * cos;
            if (Math.Abs(side) >= .35) return along - Math.Sign(side) * 68;
            if (incoming is not double previous || point.DistanceTo(Segment.Start) > 2.5) return null;
            double turn = SeatVision.AngleDifference(along, previous);
            return Math.Abs(turn) is >= 30 and <= 120 ? along + Math.Sign(turn) * 68 : null;
        }

        internal static bool CanWaitForFix(WorldPoint current, WorldPoint projected, WorldPoint goal,
            long elapsed, double? arrow, bool flow = false)
        {
            double travel = current.DistanceTo(projected);
            if (elapsed < 0 || elapsed > (flow ? GroundFlow.LimitMs : 155) || arrow is not double facing ||
                projected.DistanceTo(goal) < 9 || travel < .1 || travel > (flow ? 3 : 2)) return false;
            var desired = TargetHeading(current, goal);
            return Math.Abs(SeatVision.AngleDifference(desired, facing)) <= 14 &&
                Math.Abs(SeatVision.AngleDifference(desired, TargetHeading(current, projected))) <= 14;
        }

        // A key change gives a known multiple of 45 degrees, independently of
        // the player's mouse sensitivity. Only steer the residual with the mouse.
        internal static (double Chord, double Trim) Select(double desired, double axis, double remaining,
            double? held, bool pending)
        {
            double relative = SeatVision.AngleDifference(desired, axis);
            double chord = held is double prior && Math.Abs(SeatVision.AngleDifference(relative, prior)) <= 26
                ? prior : Math.Round(relative / 45) * 45;
            double trim = SeatVision.AngleDifference(relative, chord);
            if (pending || remaining <= 4 || Math.Abs(trim) <= 4 ||
                remaining * Math.Abs(Math.Sin(trim * Math.PI / 180)) <= .85)
                trim = 0;
            return (chord, trim);
        }

        // On contact the game remaps W to "climb up". The previous flight
        // chord can now descend or slide sideways. A single missing HUD frame
        // at a ledge is insufficient to reacquire a grounded camera axis.
        internal sealed class WallTraversal
        {
            private long? contact, clearSince;
            private WorldPoint clearStart;
            private double? wallHeading;
            internal bool Attached => contact.HasValue;
            internal bool Cleared { get; private set; }

            private (double Best, long Since)? onFoot;
            private int retries;

            // Losing the HUD can also mean slipping back to the foot of a
            // wall. Allow a new approach only after measured ground motion
            // fails to close the gap. Never jump on the first pull-up frame.
            internal bool RetryApproach(Pose pose, double distance, double radius, bool moving, long now)
            {
                if (!Cleared || pose.Motion != SeatMotion.Normal || pose.WaitMs > 0 ||
                    !moving || distance <= radius + .5 || retries >= 2)
                {
                    onFoot = null;
                    return false;
                }
                if (onFoot is not { } sample || distance < sample.Best - .55)
                {
                    onFoot = (distance, now);
                    return false;
                }
                if (now - sample.Since < 1150) return false;
                retries++;
                onFoot = null;
                Cleared = false;
                return true;
            }

            private (WorldPoint Point, long Since)? blocked;
            private long shiftUntil;
            private int shifts;
            private string? side;

            // XY alone cannot distinguish ascent from a blocked lip. Keep W
            // throughout a normal pull-up. Only after a prolonged flight-wall
            // contact, with a stable fix outside the corridor, add a short
            // tangent component toward the perpendicular foot, then resample.
            internal string? TrimWall(Pose pose, RouteSegment line, long now, bool landing = false)
            {
                bool atLip = landing && pose.Point.DistanceTo(line.End) <= 4;
                if (contact is not long since || pose.Motion != SeatMotion.Climbing || pose.WaitMs != 0 ||
                    pose.Arrow is not double heading || !atLip && line.Offset(pose.Point) <= line.Tolerance)
                {
                    blocked = null;
                    return side = null;
                }
                var foot = atLip ? line.End : line.Project(pose.Point);
                var (sin, cos) = Math.SinCos(heading * Math.PI / 180);
                double cross = (foot.X - pose.Point.X) * sin - (foot.Y - pose.Point.Y) * cos;
                string key = cross > 0 ? "D" : "A";
                if (Math.Abs(cross) < .9)
                {
                    blocked = null;
                    return side = null;
                }
                if (now < shiftUntil) return side = key == side ? key : null;
                if (blocked is not { } anchor || anchor.Point.DistanceTo(pose.Point) >= .8)
                {
                    blocked = (pose.Point, now);
                    return null;
                }
                if (now - since < (atLip ? 4400 : 8200) || now - anchor.Since < 1800 || shifts >= 3) return null;
                shifts++;
                blocked = null;
                shiftUntil = now + 550;
                return side = key;
            }

            internal bool HoldUp(Pose pose, long now)
            {
                var motion = pose.Motion;
                if (motion == SeatMotion.Climbing)
                {
                    if (!Attached || pose.Arrow.HasValue) wallHeading = pose.Arrow;
                    if (!Attached)
                    {
                        blocked = null;
                        shifts = 0;
                        shiftUntil = 0;
                    }
                    onFoot = null;
                    contact ??= now;
                    clearSince = null;
                    Cleared = false;
                }
                if (!Attached) return false;
                if (motion == SeatMotion.Normal && (clearSince == null || pose.WaitMs > 0))
                {
                    clearSince = now;
                    clearStart = pose.Point;
                }
                // A3 replay: apparent releases moved <= .21 forward, the
                // first step over the lip moved .54. Ignore sideways drift.
                double travel = clearStart.DistanceTo(pose.Point);
                if (wallHeading is double heading)
                {
                    var (sin, cos) = Math.SinCos(heading * Math.PI / 180);
                    travel = (clearStart.X - pose.Point.X) * cos + (clearStart.Y - pose.Point.Y) * sin;
                }
                // A corner can rotate the last climb arrow by 90 degrees.
                // A new matching travel direction, or a full step in ANY
                // direction, ends the forced W hold. The caller stops and
                // reacquires the target. This is not waypoint arrival.
                double step = clearStart.DistanceTo(pose.Point);
                bool movingAway = motion == SeatMotion.Normal && (step >= 1.45 ||
                    step >= .8 && pose.Arrow is double facing &&
                    Math.Abs(SeatVision.AngleDifference(facing, TargetHeading(clearStart, pose.Point))) <= 25);
                if (motion == SeatMotion.Flying || movingAway || now - clearSince >= 160 && travel >= .4)
                {
                    contact = clearSince = null;
                    Cleared = motion == SeatMotion.Normal;
                    return false;
                }
                // The climb HUD can vanish before the pull-up starts. On
                // steep roofs height changes first and XY trails by ~2 s.
                // Keep holding up without treating a stationary fix as arrival.
                if (now - clearSince >= 3800)
                    throw new NavigationFailure("脱离墙面后未确认前进，停止持续按键", stuck: true);
                if (now - contact >= 22000)
                    throw new NavigationFailure("路线攀爬超时，未确认翻过墙沿", stuck: true);
                return true;
            }
        }

        private long? unconfirmed;
        private WorldPoint? directionOrigin;
        private int contrary;
        private bool onWall;

        internal bool Landed(SeatMotion motion)
        {
            if (motion == SeatMotion.Climbing) onWall = true;
            if (!onWall || motion != SeatMotion.Normal) return false;
            onWall = false;
            return true;
        }

        // A stationary triangle can still point in the old direction after
        // turning. Give the new keys time to engage, then require two contrary readings.
        internal bool LostHeading(Pose pose, bool sameKeys, double desired, long now)
        {
            if (!sameKeys || pose.WaitMs != 0 || pose.Motion != SeatMotion.Normal)
            {
                unconfirmed = null;
                directionOrigin = null;
                contrary = 0;
                return false;
            }
            unconfirmed ??= now;
            directionOrigin ??= pose.Point;
            if (pose.Arrow is not double arrow || Math.Abs(SeatVision.AngleDifference(desired, arrow)) <= 35)
            {
                contrary = 0;
                directionOrigin = pose.Point;
                return false;
            }
            // A skill, jump or change of keys can leave a stale arrow.
            // Do not brake while the actual travel still agrees with the leg.
            var start = directionOrigin.Value;
            if (start.DistanceTo(pose.Point) >= .85)
            {
                directionOrigin = pose.Point;
                bool improving = pose.Point.DistanceTo(Segment.End) < start.DistanceTo(Segment.End) - .35 &&
                    Segment.Offset(pose.Point) <= Math.Max(Segment.Tolerance, Segment.Offset(start) + .15);
                if (improving || Math.Abs(SeatVision.AngleDifference(TargetHeading(start, pose.Point), desired)) <= 28)
                {
                    contrary = 0;
                    unconfirmed = now;
                    return false;
                }
            }
            return now - unconfirmed >= 160 && ++contrary >= 2 &&
                (now - unconfirmed >= 390 || start.DistanceTo(pose.Point) >= .85);
        }
    }
}
