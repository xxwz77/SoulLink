namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private readonly record struct Approach(bool Ease, bool Release, int PulseMs);

    // Distance beyond the current point that is safe to use for deceleration.
    // Keep every waypoint. A turn, action, change of movement or rendezvous
    // terminates the preview even when the following segment is collinear.
    private static double PreviewDistance(SeatWaypoint[] nodes, int index)
    {
        var current = nodes[index];
        if (current.Curve != null || current.Corridor != null || !Plain(current)) return 0;
        static bool Plain(SeatWaypoint node) => Transit(node) &&
            node is { Mode: "walk" or "run" or "dash" or "fly", Action: "", LandingDelay: 0, DirectGlide: false };
        double extra = 0;
        double? heading = null;
        for (int i = index + 1; i < nodes.Length && i <= index + 8; i++)
        {
            var next = nodes[i];
            if (next.Curve != null || next.Corridor != null ||
                next.Type is not ("path" or "target") || next.Mode != current.Mode) break;
            double length = current.Point.DistanceTo(next.Point);
            if (length < .1) break;
            double angle = TargetHeading(current.Point, next.Point);
            heading ??= angle;
            if (Math.Abs(SeatVision.AngleDifference(angle, heading.Value)) > 18) break;
            extra += length;
            if (!Plain(next)) break;
            current = next;
        }
        return extra;
    }

    private static Approach PlanApproach(MotionPrior prior, long now, double distance,
        double radius, double extra, bool moving, bool precise = false)
    {
        double v = prior.ApproachSpeed(now);
        if (precise)
        {
            // Even a single uncorroborated surge is sufficient to brake. A
            // target cannot borrow the next leg or use a path point's radius.
            // Reserve a slow capture and a long coast even on the first stop.
            double response = prior.Processing(now) + Math.Max(.25, prior.Cadence)
                + Math.Max(.24, prior.Memory.CoastSeconds);
            double reserve = Math.Max(prior.Lead(now), v * response) + GroundTarget.Radius;
            return new(distance <= Math.Max(12, reserve + v * prior.Cadence),
                moving && distance <= reserve, 0);
        }
        if (v <= 0) return default;
        // Fast movement may still be in the first observed dash or boost.
        // Leave room for a longer coast until measured stops teach the profile.
        double surge = v * Math.Clamp((v - 30) * .0016, 0, .085);
        double lead = prior.Lead(now) + surge;
        if (moving && extra == 0 && radius <= 1.6)
        {
            lead += prior.Memory.StopMargin(v, surge + radius * .35);
            // The last few metres of a dash still coast at ordinary running
            // speed. Reserve the observed release latency at a hard gate only.
            // The existing surge margin takes over as the pace rises.
            double reserve = Math.Clamp((16 - v) / 4, 0, 1) * .15;
            lead = Math.Max(lead, v * (prior.Processing(now) + prior.Cadence + .09 + reserve));
        }
        double left = distance + extra;
        // Reserve one more capture before releasing sprint. Slow down on
        // short intermediate segments too, so a whole point is not skipped.
        bool ease = left <= lead + radius + v * prior.Cadence ||
            extra > 0 && distance <= v * prior.Cadence + radius && v * prior.Cadence > radius;
        bool release = moving && left <= Math.Max(radius, lead + radius * .35);
        int pulse = 0;
        if (!moving && extra == 0 && distance > radius && distance <= lead + radius)
        {
            // Approach slowly from rest when another full frame would overshoot.
            double ms = 1000 * ((distance - radius * .55) / v - prior.Memory.CoastSeconds);
            pulse = (int)Math.Clamp(ms, 24, 175);
        }
        return new(ease, release, pulse);
    }

    private sealed class StopObservation(WorldPoint start, long since)
    {
        private WorldPoint last = start, window = start;
        private int quiet;
        private long windowStart = since, latest = since;
        internal bool Stable(WorldPoint here, long now)
        {
            if (now <= latest) return false;
            latest = now;
            if (last.DistanceTo(here) > .55 || window.DistanceTo(here) > .75)
            {
                window = here;
                windowStart = now;
                quiet = 0;
            }
            else ++quiet;
            last = here;
            return quiet >= 2 && now - windowStart >= 180;
        }
    }

    // Sample after release and re-enter the ordinary waypoint check with a
    // fresh fix. A stop or a short tap is never a successful arrival by itself.
    private async Task<bool> BrakeAsync(MotionPrior prior, Pose pose, SeatMovement movement,
        WorldPoint goal, double radius, double extra = 0, bool allowPulse = true, bool easeForBend = false,
        RouteCourse? course = null, bool precise = false, bool stopAhead = false)
    {
        long now = Environment.TickCount64;
        if (pose.WaitMs > 0 || pose.Motion == SeatMotion.Climbing) return false;
        double distance = course?.Segment.Remaining(pose.Point) ?? pose.Point.DistanceTo(goal);
        var plan = PlanApproach(prior, now, distance, radius, extra, movement.Moving, precise);
        // Reserve once on a measured approach, including the first dash.
        // Continue to use the original path gate (and require real contact
        // for a reversal). A restart must not brake again on cached speed.
        if (stopAhead && movement.Moving && course is { StopReserved: false } &&
            pose.Motion == SeatMotion.Normal && prior.HasMeasuredPace &&
            PlanApproach(prior, now, distance, radius, 0, true, precise: true).Release)
        {
            course.StopReserved = true;
            plan = new(true, true, 0);
            Diagnostic?.Invoke("gate-brake");
        }
        // A short intervening leg must not postpone braking until the next
        // waypoint is active. Keep normal crossing/arrival rules for this leg.
        bool releaseForTarget = false;
        if (!precise && pose.Motion == SeatMotion.Normal && course?.UpcomingTarget(distance) is double remaining)
        {
            var target = PlanApproach(prior, now, remaining, GroundTarget.Radius, 0, movement.Moving, precise: true);
            releaseForTarget = target.Release;
            plan = plan with { Ease = plan.Ease || target.Ease, Release = plan.Release || releaseForTarget };
        }
        movement.LimitSprint = plan.Ease || easeForBend;
        if (!plan.Release && (plan.PulseMs == 0 || !allowPulse || pose.Forward == null || prior.Pulses >= 4)) return false;
        // After release a remembered speed can request another brake
        // before the new keys have moved even a single pixel.
        if (!precise && !releaseForTarget && plan.Release && distance > radius && !prior.HasMeasuredPace)
            return false;
        bool tap = !plan.Release;
        double speed = prior.Speed;
        double processing = prior.Processing(now);
        if (tap)
        {
            if (course?.Segment.Corridor?.PaceAt(pose.Point) == "walk")
                plan = plan with { PulseMs = Math.Min(plan.PulseMs, RouteCourse.WalkPulse(prior.ApproachSpeed(now))) };
            prior.Pulses++;
            var aim = course != null && pose.Motion == SeatMotion.Normal ? course.Bearing(pose.Point, prior.ApproachSpeed(now))
                : TargetHeading(pose.Point, goal);
            var keys = DirectionKeys(SeatVision.AngleDifference(aim, pose.Forward!.Value));
            if (pose.Motion == SeatMotion.Normal && course?.Segment.Corridor is { } corridor)
            {
                double heading = ChordHeading(pose.Forward.Value, keys.First, keys.Second);
                double step = prior.ApproachSpeed(now) * (plan.PulseMs / 1000d + prior.Memory.CoastSeconds);
                if (!corridor.Allows(pose.Point, ProjectMotion(pose.Point, heading, step)))
                    throw new NavigationFailure("制动短步超出导航走廊或进入禁行区，已停止移动。");
            }
            _ct.ThrowIfCancellationRequested();
            movement.Hold(keys.First, keys.Second, false);
            try { await Task.Delay(plan.PulseMs, _ct); }
            finally { movement.Stop(); }
        }
        else movement.Stop();
        long released = Environment.TickCount64;
        if (course != null)
            Diagnostic?.Invoke(FormattableString.Invariant($"brake-d{distance:F2}-v{speed:F1}-p{processing*1000:F0}"));
        var stop = new StopObservation(pose.Point, released);
        if (course != null) course.ConfirmedReversal = false;
        WorldPoint? contact = null;
        prior.Reset();
        Shots?.Stage(tap ? "approach-pulse" : "route-brake");
        while (Environment.TickCount64 - released < 2400)
        {
            await Task.Delay(65, _ct);
            var sample = await ReadPositionAsync(false, movement, goal);
            if (sample.WaitMs != 0 || sample.Motion != pose.Motion)
            {
                prior.Memory.ForgetSpeed();
                return true;
            }
            long stamp = _lastMapFix;
            if (Environment.TickCount64 - stamp is < 0 or > 250) continue;
            if (!precise && !tap && extra == 0 && course != null && stamp > released &&
                stamp - released <= 500 && sample.Motion == SeatMotion.Normal && sample.Point.DistanceTo(goal) <= 1.35)
                contact ??= sample.Point;
            if (!stop.Stable(sample.Point, stamp)) continue;
            if (contact is WorldPoint hit && course != null && stamp - released <= 1250 &&
                pose.Arrow is double incoming && course.ReversalContact(pose.Point, hit, sample.Point, incoming))
                course.ConfirmedReversal = true;
            double coast = sample.Point.DistanceTo(pose.Point);
            if (course != null)
                Diagnostic?.Invoke(FormattableString.Invariant($"coast-{coast:F2}-left-{sample.Point.DistanceTo(goal):F2}"));
            if (!tap && speed > 0 && pose.Arrow is double arrow &&
                (coast < .6 || Math.Abs(SeatVision.AngleDifference(TargetHeading(pose.Point, sample.Point), arrow)) <= 35))
                prior.Memory.LearnStop(speed, coast, processing, (stamp - released) / 1000d);
            // A fully stopped target approach must not immediately brake
            // again on the stale pre-release speed, even inside a path gate.
            if (precise || releaseForTarget || tap && coast < .25 || sample.Point.DistanceTo(goal) > radius)
                prior.Memory.ForgetSpeed();
            return true;
        }
        throw new NavigationFailure("松键后仍在移动，未确认停稳", stuck: !precise) { RetryMotion = true };
    }
}
