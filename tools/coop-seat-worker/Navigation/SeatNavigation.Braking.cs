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
        if (!Plain(current)) return 0;
        static bool Plain(SeatWaypoint node) => Transit(node) &&
            node is { Mode: "walk" or "run" or "dash" or "fly", Action: "", LandingDelay: 0, DirectGlide: false };
        double extra = 0;
        double? heading = null;
        for (int i = index + 1; i < nodes.Length && i <= index + 8; i++)
        {
            var next = nodes[i];
            if (next.Type is not ("path" or "target") || next.Mode != current.Mode) break;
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
        double radius, double extra, bool moving)
    {
        double v = prior.ApproachSpeed(now);
        if (v <= 0) return default;
        // Fast movement may still be in the first observed dash or boost.
        // Leave room for a longer coast until measured stops teach the profile.
        double lead = prior.Lead(now) + v * Math.Clamp((v - 30) * .0016, 0, .085);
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
        private long windowStart = since;
        internal bool Stable(WorldPoint here, long now)
        {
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
        WorldPoint goal, double radius, double extra = 0, bool allowPulse = true, bool easeForBend = false)
    {
        long now = Environment.TickCount64;
        if (pose.WaitMs > 0 || pose.Motion == SeatMotion.Climbing) return false;
        double distance = pose.Point.DistanceTo(goal);
        var plan = PlanApproach(prior, now, distance, radius, extra, movement.Moving);
        movement.LimitSprint = plan.Ease || easeForBend;
        if (!plan.Release && (plan.PulseMs == 0 || !allowPulse || pose.Forward == null || prior.Pulses >= 4)) return false;
        // After release a remembered speed can request another brake
        // before the new keys have moved even a single pixel.
        if (plan.Release && distance > radius &&
            (prior.Speed == 0 && prior.ApproachSpeed(now) == prior.Memory.Recent(now) ||
             pose.Motion == SeatMotion.Normal && radius <= 1.6 && prior.Speed is > 0 and < 12 &&
             distance > prior.Speed * (prior.Processing(now) + prior.Memory.CoastSeconds + prior.Cadence * .5) + .25))
            return false;
        bool tap = !plan.Release;
        double speed = prior.Speed;
        double processing = prior.Processing(now);
        if (tap)
        {
            prior.Pulses++;
            var keys = DirectionKeys(SeatVision.AngleDifference(TargetHeading(pose.Point, goal), pose.Forward!.Value));
            _ct.ThrowIfCancellationRequested();
            movement.Hold(keys.First, keys.Second, false);
            try { await Task.Delay(plan.PulseMs, _ct); }
            finally { movement.Stop(); }
        }
        else movement.Stop();
        long released = Environment.TickCount64;
        var stop = new StopObservation(pose.Point, released);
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
            long stamp = Environment.TickCount64;
            if (!stop.Stable(sample.Point, stamp)) continue;
            double coast = sample.Point.DistanceTo(pose.Point);
            if (!tap && speed > 0 && pose.Arrow is double arrow &&
                (coast < .6 || Math.Abs(SeatVision.AngleDifference(TargetHeading(pose.Point, sample.Point), arrow)) <= 35))
                prior.Memory.LearnStop(speed, coast, processing, (stamp - released) / 1000d);
            if (tap && coast < .25 || sample.Point.DistanceTo(goal) > radius)
                prior.Memory.ForgetSpeed();
            return true;
        }
        throw new NavigationFailure("松键后仍在移动，未确认停稳", stuck: true);
    }
}
