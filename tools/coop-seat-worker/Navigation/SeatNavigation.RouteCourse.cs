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
        private readonly SeatWaypoint[] route;
        private readonly WorldPoint?[] arrivals;

        internal NavigationMap(SeatWaypoint[] nodes, IReadOnlyDictionary<int, SeatTeleportPoint> teleports)
        {
            route = nodes;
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
                    var leg = Compile(node, start, scriptedEntry, incoming);
                    legs[i] = leg;
                    incoming = ExitHeading(leg);
                }
                prior = node.Point;
                scriptedEntry = false;
            }
        }

        private static Leg Compile(SeatWaypoint node, WorldPoint start, bool scriptedEntry, double? incoming)
        {
            var curve = node.GroundPath(start, out var corridor);
            return new(new RouteSegment(start, node.Point, 1.6, curve) { Corridor = corridor },
                scriptedEntry, incoming);
        }

        private static double? ExitHeading(Leg leg)
        {
            var line = leg.Segment;
            if (line.Start.DistanceTo(line.End) <= 1) return leg.Incoming;
            if (leg.ScriptedEntry) return null;
            return TargetHeading(line.Curve?.At(line.Length - 1) ?? line.Start, line.End);
        }

        // Catalog arrivals support preflight. After a confirmed teleport only
        // the immediately constrained leg depends on the measured spawn.
        // Keep the previous snapshot intact if the new plan is blocked.
        internal NavigationMap WithLanding(int index, WorldPoint landing)
        {
            if (Node(index+1)?.Corridor == null || Arrival(index) == landing) return this;
            var original = legs[index+1]!.Value.Segment;
            // Never rotate a short first leg backwards to chase a missed goal.
            // A spawn exactly on the endpoint can use the normal arrival checks.
            if (GroundTarget.Past(original, landing))
                throw new InvalidDataException($"传送落点已越过节点 {route[index+1].Id}，停止导航。");
            if (landing.DistanceTo(original.End) < 1e-7) return this;
            var first = Compile(route[index+1], landing, false, null);
            return new NavigationMap(this, index, landing, first);
        }

        private NavigationMap(NavigationMap prior, int index, WorldPoint landing, Leg first)
        {
            route = prior.route;
            arrivals = (WorldPoint?[])prior.arrivals.Clone();
            legs = (Leg?[])prior.legs.Clone();
            arrivals[index] = landing;
            legs[index+1] = first;
            var incoming = ExitHeading(first);
            for (int i = index+2; i < legs.Length && route[i].Type != "teleport"; i++)
            {
                if (legs[i] is not { } leg) continue;
                if (leg.Incoming == incoming) break;
                legs[i] = leg with { Incoming = incoming };
                if (leg.Segment.Start.DistanceTo(leg.Segment.End) > 1) break;
            }
        }

        internal WorldPoint Arrival(int index) => arrivals[index] ?? throw new InvalidDataException("缺少传送落点。");
        internal RouteSegment? Segment(int index) => legs[index]?.Segment;
        internal SeatWaypoint? Node(int index) => index >= 0 && index < route.Length ? route[index] : null;
        internal RouteCourse? Controller(int index, bool? executedEntry = null) => legs[index] is { } leg
            ? new RouteCourse(leg.Segment, executedEntry ?? leg.ScriptedEntry, leg.Incoming,
                index + 1 < legs.Length ? legs[index + 1]?.Segment : null, this, index) : null;
    }

    private sealed partial class RouteCourse(RouteSegment segment, bool scriptedEntry = false, double? incoming = null,
        RouteSegment? successor = null, NavigationMap? map = null, int index = -1)
    {
        internal RouteSegment Segment { get; } = segment.Curve == null
            ? segment : segment with { Progress = new CurveProgress() };
        internal bool ScriptedEntry { get; } = scriptedEntry;
        internal (Pose Pose, long At)? FlightArrival { get; set; }

        internal static bool MovesOrigin(SeatWaypoint node) =>
            node.Type == "orientation" && node.Commands.Any(c =>
                c.Name is "keydown" or "hold" or "keypress" && c.Key is "W" or "A" or "S" or "D");

        // A grounded approach to a short climb or jump must still converge
        // on the authored point. Following the terminal tangent after a miss
        // drives the actor indefinitely away from the wall.
        internal bool ShortApproach(SeatWaypoint node) => !ScriptedEntry &&
            node is { Type: "path", Mode: "climb" or "jump", Action: "", Commands.Count: 0,
                SyncPoint: "", LandingDelay: 0, DirectGlide: false, Strategy: null, RouteLog: null,
                TravelInterrupt: null } && node.Point == Segment.End &&
            Segment is { Curve: null, Corridor: null, Length: >= .5 and <= 10 };

        internal bool MissedApproach(WorldPoint point, double best, double radius) =>
            best <= radius + 1.5 && point.DistanceTo(Segment.End) > best + 1.5 &&
            PastUnconfirmed(point);

        // Only a straight continuation has stopping distance beyond this node.
        // In particular the first turn after a teleport uses the actual spawn.
        internal bool Straight(SeatWaypoint current, SeatWaypoint? next) =>
            Segment.Curve == null && next is { Type: "path" or "target", Curve: null, Corridor: null } && current.Mode == next.Mode &&
            Transit(current) && current.Action == "" && !current.DirectGlide && current.LandingDelay == 0 &&
            current.Strategy == null && current.RouteLog == null && current.TravelInterrupt == null &&
            current.EditorLayer == next.EditorLayer &&
            Segment.Start.DistanceTo(Segment.End) > .1 && Segment.End.DistanceTo(next.Point) > .1 &&
            Math.Abs(SeatVision.AngleDifference(TargetHeading(Segment.Start, Segment.End),
                TargetHeading(Segment.End, next.Point))) <= 2;

        // Turn only after a measured arrival. A plain ground corner does
        // not need a stationary double fix or a complete release of keys.
        internal bool RollingCorner(SeatWaypoint node, SeatWaypoint? next) =>
            Segment.Curve == null && next is { Curve: null, Corridor: null } && PlainGround(node, next) && Segment.End.DistanceTo(next.Point) > 1.35 &&
            Math.Abs(SeatVision.AngleDifference(TargetHeading(Segment.Start, Segment.End),
                TargetHeading(Segment.End, next.Point))) <
                (Segment.Start.DistanceTo(Segment.End) > 2 && Segment.End.DistanceTo(next.Point) > 4 ? 115 : 45);

        // Only a plain ground waypoint may be handed off early. Check
        // the outgoing segment itself, including its finite start and end.
        internal bool CanContinueFrom(SeatWaypoint node, SeatWaypoint? next, WorldPoint here)
        {
            if (next == null || !PlainGround(node, next) || next.TravelInterrupt != null ||
                Segment.Curve != null || Segment.Corridor != null || next.Curve != null || next.Corridor != null ||
                here.DistanceTo(node.Point) > GroundTarget.RestartDistance) return false;
            var outgoing = new RouteSegment(node.Point, next.Point, Segment.Tolerance);
            if (outgoing.Length < 2 || GroundTarget.Past(outgoing, here)) return false;
            if (GroundTarget.Past(Segment, here))
            {
                // Allow the next leg's forward lookahead to merge from the side.
                // Never issue a correction aimed backwards at the old vertex.
                var ahead = outgoing.Ahead(here, Math.Clamp(outgoing.Offset(here), 1, 5));
                return outgoing.Offset(here) <= GroundTarget.RestartDistance &&
                    (here.DistanceTo(next.Point) <= GroundTarget.Radius ||
                     outgoing.Along(ahead) > outgoing.Along(here));
            }
            return here.DistanceTo(node.Point) <= 2.6 && outgoing.Offset(here) <= outgoing.Tolerance &&
                Math.Abs(SeatVision.AngleDifference(TargetHeading(here, next.Point), outgoing.Heading(0))) < 30;
        }

        // Two fresh fixes at the edge of a short walk point can keep mapping
        // to the same minimap cell. Require progress along the incoming line.
        internal bool AtShortCorner(SeatWaypoint node, SeatWaypoint? next, WorldPoint here, WorldPoint prior)
        {
            if (ScriptedEntry || Segment.Curve != null || next?.Curve != null || next?.Corridor != null ||
                node is not { Type: "path", Mode: "walk", Action: "", SyncPoint: "",
                    Commands.Count: 0, LandingDelay: 0, DirectGlide: false, Strategy: null, RouteLog: null,
                    TravelInterrupt: null } || node.Point != Segment.End ||
                next is not { Type: "path" or "target", Mode: "walk" or "run" or "dash", DirectGlide: false } ||
                Segment.Start.DistanceTo(Segment.End) is < 2.5 or > 5 || node.Point.DistanceTo(next.Point) < 4)
                return false;
            return here.DistanceTo(prior) <= .3 && here.DistanceTo(node.Point) <= 1.75 &&
                prior.DistanceTo(node.Point) <= 1.75 && Segment.Offset(here) <= .55 &&
                Segment.Project(here).DistanceTo(Segment.Start) >= 1 &&
                new RouteSegment(node.Point, next.Point, Segment.Tolerance).Offset(here) <= Segment.Tolerance;
        }

        private bool PlainGround(SeatWaypoint node, SeatWaypoint next) =>
            !ScriptedEntry && node.Point == Segment.End && Segment.Length > 1.35 && Passable(node, next);

        private static bool Passable(SeatWaypoint node, SeatWaypoint next) =>
            node is { Type: "path", Mode: "walk" or "run" or "dash",
                Action: "", SyncPoint: "", Commands.Count: 0, LandingDelay: 0, DirectGlide: false,
                Strategy: null, RouteLog: null, TravelInterrupt: null } &&
            next is { Type: "path" or "target", Mode: "walk" or "run" or "dash", DirectGlide: false } &&
            node.EditorLayer == next.EditorLayer;

        // Slow down for a short successor but keep moving through a smooth junction.
        internal bool SmoothJoin(SeatWaypoint node, SeatWaypoint? next) =>
            next != null && successor is { } leg && Segment.Corridor == null && leg.Corridor == null &&
            (Segment.Curve != null || leg.Curve != null) &&
            node.Mode == next.Mode && PlainGround(node, next) && leg.Length > 4 &&
            Math.Abs(SeatVision.AngleDifference(leg.Heading(0), Segment.Heading(Segment.Length))) <= 32;

        private const double MaxStep = 28; // same bound as a measured minimap fix
        internal double NextRemaining(WorldPoint here, SeatWaypoint next) =>
            successor?.Curve is { } curve ? curve.Length - curve.Project(here, 0, MaxStep + Segment.Tolerance).Distance :
                here.DistanceTo(next.Point);

        internal bool RoomToRoll(SeatWaypoint next, double distance, MotionPrior prior, long now)
        {
            if (next.Type != "target") return true;
            double length = successor?.Length ?? Segment.End.DistanceTo(next.Point);
            return !PlanApproach(prior, now, distance + length, GroundTarget.Radius, 0,
                moving: true, precise: true).Release;
        }

        // A reversal has no forward continuation to test. Only accept it
        // after observing an actual in-radius sample while coasting and
        // confirming a nearby stop on the extension of the incoming line.
        internal bool ConfirmedReversal { get; set; }
        internal bool StopReserved { get; set; }

        // A mandatory stop needs room for release latency even after a turn
        // reset the velocity estimate. Never carry a sprint into a reversal,
        // a script, or a change of travel mode.
        internal bool StopAhead(SeatWaypoint node, SeatWaypoint? next) =>
            node is { Type: "path", Mode: "walk" or "run" or "dash" } && !ScriptedEntry &&
            (next == null || node.Mode != next.Mode || !Passable(node, next) ||
                successor is { } leg && Math.Abs(SeatVision.AngleDifference(
                    Segment.Heading(Segment.Length), leg.Heading(0))) >= 120);
        internal bool ReversalContact(WorldPoint from, WorldPoint contact, WorldPoint stopped, double arrow)
        {
            if (map?.Node(index) is not { } node || map.Node(index + 1) is not { } next ||
                !PlainGround(node, next) || node.Mode != next.Mode ||
                next is not { Type: "path", Action: "", SyncPoint: "", Commands.Count: 0,
                    LandingDelay: 0, Strategy: null, RouteLog: null, TravelInterrupt: null } ||
                Segment is not { Curve: null, Corridor: null, Length: >= 8 } ||
                successor is not { Curve: null, Corridor: null, Length: >= 8 } outgoing ||
                outgoing.Start != node.Point || outgoing.End != next.Point ||
                !double.IsFinite(arrow) || !PastUnconfirmed(stopped) || PastUnconfirmed(from) ||
                from.DistanceTo(node.Point) is < 1.35 or > 8 ||
                contact.DistanceTo(node.Point) > 1.35 || stopped.DistanceTo(node.Point) > 2.1 ||
                Segment.Offset(from) > .85) return false;
            var chord = new RouteSegment(from, stopped, .65);
            double heading = Segment.Heading(0);
            var (_, along) = chord.Locate(contact);
            return along > 0 && along < chord.Length && chord.Offset(contact) <= .55 &&
                chord.Offset(node.Point) <= .65 &&
                Math.Abs(SeatVision.AngleDifference(heading, outgoing.Heading(0))) >= 160 &&
                Math.Abs(SeatVision.AngleDifference(heading, chord.Heading(0))) <= 15 &&
                Math.Abs(SeatVision.AngleDifference(heading, arrow)) <= 20;
        }

        // A speed spike can also trigger a map recheck or a brake. Hold the
        // measured pair only until a fresh stationary fix corroborates it.
        internal readonly record struct StoppedStep(WorldPoint From, WorldPoint Stopped, long At)
        {
            internal bool Matches(Pose pose, long now) => now - At is > 0 and <= 900 &&
                pose.Motion == SeatMotion.Normal && Stopped.DistanceTo(pose.Point) <= .9;
        }

        // A measured forward step can cross a plain vertex between frames.
        // Compare local tangents, never the chord to a distant destination.
        internal bool OnNextLeg(SeatWaypoint node, SeatWaypoint next, WorldPoint from, WorldPoint here, double arrow)
        {
            if (Segment.Corridor != null || next.Corridor != null ||
                !PlainGround(node, next) || !double.IsFinite(arrow) ||
                from.DistanceTo(here) is < .8 or > MaxStep || here.DistanceTo(node.Point) > MaxStep)
                return false;

            var outgoing = successor ?? new RouteSegment(node.Point, next.Point, Segment.Tolerance);
            if (outgoing.Start != node.Point || outgoing.End != next.Point ||
                (next.Curve != null || next.Corridor != null) != (outgoing.Curve != null)) return false;
            var (foot, along) = outgoing.Curve?.Project(here, 0, MaxStep + Segment.Tolerance) ?? outgoing.Locate(here);
            if (along <= 1.35 || along >= outgoing.Length || foot.DistanceTo(here) > outgoing.Tolerance) return false;
            if (along > here.DistanceTo(node.Point) * 1.5 + outgoing.Tolerance) return false;
            double heading = outgoing.Heading(along);
            double travel = TargetHeading(from, here);
            if (Math.Abs(SeatVision.AngleDifference(outgoing.Heading(0), Segment.Heading(Segment.Length))) > 65 ||
                Math.Abs(SeatVision.AngleDifference(heading, travel)) > 32 ||
                Math.Abs(SeatVision.AngleDifference(heading, arrow)) > 32)
                return false;

            // A nearby return lane must not masquerade as forward progress.
            var (start, position) = Segment.Locate(from);
            if (Segment.Length - position > from.DistanceTo(here) * 1.5 + 1)
                return false;
            var (prior, before) = outgoing.Curve?.Project(from, 0, along) ?? outgoing.Locate(from);
            if (before > 0 && before < along && prior.DistanceTo(from) <= outgoing.Tolerance &&
                along - before <= from.DistanceTo(here) * 1.5 + .5) return true;
            return start.DistanceTo(from) <= Segment.Tolerance &&
                Segment.Length - position + along <= from.DistanceTo(here) * 1.5 + .5 &&
                new RouteSegment(from, here, Segment.Tolerance).Offset(node.Point) <= Segment.Tolerance;
        }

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
            if (ScriptedEntry || Segment.Length < .01) return TargetHeading(point, Segment.End);
            var (foot, along) = Segment.Locate(point);
            double tangent = Segment.Heading(along);
            double left = Math.Max(0, Segment.Length - along);
            double look = Math.Min(left, Lookahead(speed));
            // Preview the turn from the foot on the route. Using the actor here
            // would apply the cross-track correction twice.
            double lead = 0;
            if (Segment.Curve is { } curve && look > .1)
            {
                do
                {
                    lead = SeatVision.AngleDifference(TargetHeading(foot, curve.At(along + look)), tangent);
                    if (Math.Abs(lead) <= 12 && look <= 6 || look <= .6) break;
                    look *= .5;
                } while (true);
            }
            // TargetHeading uses the opposite of the world-space displacement.
            // Along the final tangent the endpoint never becomes a reverse aim.
            var (sin, cos) = Math.SinCos(tangent * Math.PI / 180);
            double side = (point.Y - foot.Y) * cos - (point.X - foot.X) * sin;
            double error = Math.CopySign(Math.Max(0, Math.Abs(side) - .25), side);
            double merge = Math.Atan2(error, Math.Max(look, .6)) * 180 / Math.PI;
            return tangent + Math.Clamp(Math.Clamp(lead, -32, 32) + merge, -55, 55);
        }

        internal static double Lookahead(double speed) =>
            speed > 0 && double.IsFinite(speed) ? Math.Clamp(speed * .8, 8, 20) : 9;

        // Filter only signed cross-track error and lateral speed. No filtered
        // coordinate is allowed to move the route cursor or authorize an action.
        private struct LateralFilter
        {
            private double error, rate, variance, covariance, rateVariance, bias;
            private long? stamp;

            internal double Update(double measured, long time, double lookahead, bool learn)
            {
                long elapsed = time - (stamp ?? time);
                stamp = time;
                if (elapsed is <= 0 or > 450 || Math.Abs(measured - error) > 1.5)
                {
                    rate = covariance = bias = 0;
                    variance = .0625;
                    rateVariance = 4;
                    error = measured;
                    return 0;
                }
                // Constant velocity Kalman model, 0.25 unit measurement noise.
                double dt = elapsed * .001, dt2 = dt * dt;
                error += rate * dt;
                variance += 2 * dt * covariance + dt2 * rateVariance + 4 * dt2 * dt2;
                covariance += dt * rateVariance + 8 * dt2 * dt;
                rateVariance += 16 * dt2;
                double innovation = measured - error;
                double k = variance / (variance + .0625), v = covariance / (variance + .0625);
                error += k * innovation;
                rate += v * innovation;
                rateVariance -= v * covariance;
                covariance *= 1 - k;
                variance *= 1 - k;
                // Learn persistent drift only on corroborated travel.
                if (learn && Math.Abs(error) > .45 && error * rate >= -.1)
                    bias = Math.Clamp(bias + dt * error * 12 / lookahead, -3, 3);
                else bias *= 1 - dt * 2;
                double predicted = error + Math.Clamp(rate * .16, -.45, .45);
                double change = Math.Atan2(predicted, lookahead) - Math.Atan2(measured, lookahead);
                return Math.Clamp(change * 180 / Math.PI + bias, -4, 4);
            }
        }

        private LateralFilter lateral;
        private (WorldPoint Point, long At)? stride;
        private double convergence;
        internal double Follow(Pose pose, double speed, long now, bool moving, bool ground = false)
        {
            var point = pose.Point;
            double aim = Bearing(point, speed);
            if (ScriptedEntry || !moving || pose.WaitMs > 0 || pose.Motion != SeatMotion.Normal ||
                stride is not { } prior || now - prior.At is < 0 or > 550)
            {
                stride = (point, now);
                convergence = 0;
                lateral = default;
                return aim;
            }
            var (foot, position) = Segment.Locate(point);
            double offset = point.DistanceTo(foot);
            if (ground && pose.Arrow is double arrow && speed > 0 && offset <= Segment.Tolerance &&
                Segment.Length - position > Lookahead(speed) && foot != Segment.Start)
            {
                double along = Segment.Heading(position);
                var (sin, cos) = Math.SinCos(along * Math.PI / 180);
                double side = (point.Y - foot.Y) * cos - (point.X - foot.X) * sin;
                double trim = lateral.Update(side, now, Lookahead(speed), pose.VerifiedForward &&
                    Math.Abs(SeatVision.AngleDifference(arrow, along)) <= 12);
                double limit = Math.Abs(SeatVision.AngleDifference(aim, along));
                aim += Math.Clamp(trim, -limit, limit);
            }
            else lateral = default;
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
            if (Segment.Length - position < 3) return aim;
            double straight = Segment.Heading(position);
            double correction = SeatVision.AngleDifference(aim, straight);
            double damping = Math.Clamp(convergence * 9, -5, 5);
            return straight + Math.CopySign(Math.Clamp(Math.Abs(correction) - damping, 0, 55), correction);
        }

        // A second jump near the end of a leg can carry the actor past
        // the next turn. Keep steering on the ground while closing in.
        // A blocked approach can jump again after a measured stall.
        internal sealed class JumpApproach
        {
            private long? lastProgress;
            private double best;

            private (WorldPoint Point, long At)? blocked;
            private bool rechecked;

            // A sideways chord can leave the actor pressed against a lip.
            // Reacquire the camera once, only after consecutive grounded fixes.
            internal bool RecheckHeading(Pose pose, double desired, double remaining, bool sameKeys, long stamp)
            {
                if (rechecked || !sameKeys || remaining is <= 1.85 or > 3.6 ||
                    pose is not { Motion: SeatMotion.Normal, WaitMs: 0, Arrow: double facing } ||
                    JumpAligned(SeatVision.AngleDifference(desired, facing), remaining))
                {
                    blocked = null;
                    return false;
                }
                if (blocked is not { } prior || stamp <= prior.At || stamp - prior.At > 1200 ||
                    prior.Point.DistanceTo(pose.Point) > .45)
                {
                    blocked = (pose.Point, stamp);
                    return false;
                }
                if (stamp - prior.At < 750) return false;
                rechecked = true;
                lastProgress = null;
                return true;
            }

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

        // For plain ground this is a steering preference only. The authored
        // containment and arrival checks never consume this value.
        internal const double SoftHalfWidth = 3;
        private (WorldPoint Point, double Direction)? lastCorrection;
        internal bool TryCorrection(WorldPoint point, double heading)
        {
            if (Segment.Corridor != null || Segment.Curve != null || ScriptedEntry ||
                !double.IsFinite(heading) || Segment.Offset(point) > Segment.Tolerance) return false;
            var probe = ProjectMotion(point, heading, 1.5);
            if (Segment.Offset(probe) > SoftHalfWidth ||
                Segment.Along(probe) + .1 < Segment.Along(point)) return false;
            if (lastCorrection is { } last && point.DistanceTo(last.Point) < 1.1 &&
                Math.Abs(SeatVision.AngleDifference(heading,last.Direction)) < 30) return false;
            lastCorrection = (point,heading);
            return true;
        }

        // Recover toward the line or the inside of the authored turn.
        internal double? ContactCorrection(WorldPoint point)
        {
            if (ScriptedEntry || point.DistanceTo(Segment.End) < 3 || Segment.Offset(point) > Segment.Tolerance)
                return null;
            if (Segment.Curve != null || Segment.Corridor != null) return null;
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

        // Camera-relative W is the only travel key on a normal ground leg.
        // Suppress repeated mouse deltas until the preceding turn is observed.
        internal static (double Chord, double Trim) FollowCamera(double desired, double axis, bool pending)
        {
            double error = SeatVision.AngleDifference(desired, axis);
            return (0, pending || Math.Abs(error) <= 4 ? 0 : error);
        }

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
            internal bool RetryApproach(Pose pose, double distance, double radius, bool moving, long now,
                bool stepOver = false)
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
                // A grounded obstruction after climbing a flight leg is
                // distinct from a new launch. Stay in ground steering.
                if (!stepOver) Cleared = false;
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
                bool improving = Segment.Remaining(pose.Point) < Segment.Remaining(start) - .35 &&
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
