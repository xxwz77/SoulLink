namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Owned by one navigation session, separate from the shared map cache.
    // Keep ground and gliding response independent. No identity or avatar key.
    private readonly PaceMemory walkPace = new(), runPace = new(), dashPace = new(), flightPace = new();
    private PaceMemory? activePace;
    private PaceMemory groundPace => activePace ?? walkPace;

    private PaceMemory SelectGroundPace(string mode)
    {
        var profile = mode switch { "run" => runPace, "dash" => dashPace, _ => walkPace };
        if (profile != groundPace) profile.ForgetSpeed();
        return activePace = profile;
    }

    private sealed class PaceMemory
    {
        private double lastSpeed;
        private long measuredAt;
        internal double Interval { get; private set; } = .14;
        internal double CoastSeconds { get; private set; } = .09;
        private int stops;
        // Reserve extra room on fast, precise approaches until we have real
        // stop samples. This margin must not lengthen a tap or affect a fly-by.
        internal double StopMargin(double speed, double reserved)
        {
            double room = Math.Clamp(.09 * speed - reserved, 0, 2);
            return room * Math.Clamp((speed - 10) / 6, 0, 1) * (4 - stops) / 4;
        }
        internal double Recent(long now) => now - measuredAt is >= 0 and < 1500 ? lastSpeed : 0;
        internal void ForgetSpeed() => lastSpeed = 0;
        internal void Sample(double speed, long now, double interval)
        {
            lastSpeed = speed;
            measuredAt = now;
            if (interval is >= .025 and <= .45)
                Interval += (interval - Interval) * (interval > Interval ? .6 : .2);
        }

        internal void LearnStop(double speed, double distance, double processing, double elapsed)
        {
            if (speed <= 0 || distance < 0 || elapsed <= 0 || !double.IsFinite(distance)) return;
            // Distance since the source frame includes processing up to key-up.
            // Only the remainder is attributed to post-release movement.
            double coast = Math.Max(0, distance / speed - processing);
            if (coast > elapsed + .05) return;
            stops = Math.Min(4, stops + 1);
            CoastSeconds += (coast - CoastSeconds) * (coast > CoastSeconds ? .65 : .25);
        }
    }

    // One estimator per leg. Only actual image matches may advance a route.
    private sealed class MotionPrior(WorldPoint goal, double radius, PaceMemory? profile = null)
    {
        internal readonly PaceMemory Memory = profile ?? new();
        private WorldPoint? baseline;
        private WorldPoint last;
        private long started, stamp;
        private double speed, heading, acceleration, candidate, interval;
        private SeatMotion mode;
        private string keys = "";
        internal int Pulses { get; set; }
        internal bool CrossedGoal { get; private set; }
        internal WorldPoint? GroundStepStart { get; private set; }
        private WorldPoint crossingStart;

        internal bool PassedStraight(RouteSegment leg)
        {
            if (!CrossedGoal || leg.End != goal || leg.Start == goal) return false;
            double x = leg.Start.X - goal.X, y = leg.Start.Y - goal.Y;
            double Before(WorldPoint p) => (p.X - goal.X) * x + (p.Y - goal.Y) * y;
            double before = Before(crossingStart), after = Before(last);
            if (before <= 0 || after >= 0) return false;
            double t = before / (before - after);
            var gate = new WorldPoint(crossingStart.X + t * (last.X - crossingStart.X),
                crossingStart.Y + t * (last.Y - crossingStart.Y));
            return gate.DistanceTo(goal) <= radius &&
                Math.Abs(SeatVision.AngleDifference(TargetHeading(crossingStart, last), TargetHeading(leg.Start, goal))) <= 32;
        }
        internal double Speed => speed;
        internal bool HasMeasuredPace => speed > 0 || candidate > 0;
        internal double ApproachSpeed(long now) => Math.Max(candidate, speed > 0 ? speed : Memory.Recent(now));
        internal double Processing(long now) => Math.Clamp((now - stamp) / 1000d, 0, .6);
        internal double Cadence => Math.Max(interval, Memory.Interval);
        internal double Lead(long now)
        {
            double response = Cadence + Processing(now);
            double v = ApproachSpeed(now);
            return v * (response + Memory.CoastSeconds) +
                Math.Min(v * response * .5, Math.Max(0, acceleration) * response * response * .5);
        }

        internal void Reset()
        {
            baseline = null;
            GroundStepStart = null;
            CrossedGoal = false;
            speed = acceleration = candidate = interval = 0;
            keys = "";
        }

        internal void Observe(Pose pose, long now, string input)
        {
            CrossedGoal = false;
            GroundStepStart = null;
            if (pose.WaitMs > 0 || pose.Motion == SeatMotion.Climbing || input == "stop" ||
                pose.Arrow is not double arrow)
            {
                Reset();
                if (pose.WaitMs > 0 || pose.Motion == SeatMotion.Climbing) Memory.ForgetSpeed();
                stamp = now;
                // A real stationary fix can anchor the first acceleration sample.
                if (input == "stop" && pose.WaitMs == 0 && pose.Motion != SeatMotion.Climbing)
                {
                    baseline = last = pose.Point;
                    started = now;
                    mode = pose.Motion;
                }
                return;
            }
            // Crossing evidence belongs to the last two measured fixes. A key change
            // or an unconfirmed speed spike can invalidate prediction, not that step.
            long frameMs = now - stamp;
            WorldPoint? step = baseline != null && mode == SeatMotion.Normal && pose.Motion == mode &&
                frameMs is > 0 and <= 450 && last.DistanceTo(pose.Point) is >= .8 and <= 28 &&
                double.IsFinite(arrow) && Math.Abs(SeatVision.AngleDifference(
                    TargetHeading(last, pose.Point), arrow)) <= 25 ? last : null;
            if (mode != pose.Motion || frameMs is <= 0 or > 450 ||
                keys.Length != 0 && (input != keys || Math.Abs(SeatVision.AngleDifference(arrow, heading)) > 20))
                Reset();
            GroundStepStart = step;
            stamp = now;
            keys = input;
            mode = pose.Motion;
            last = pose.Point;
            heading = arrow;
            if (baseline is WorldPoint from)
            {
                long elapsed = now - started;
                double travel = from.DistanceTo(last);
                if (elapsed < 45 || elapsed < 200 && travel < 1.6) return;
                double measured = 1000 * travel / elapsed;
                interval = frameMs / 1000d;
                if (travel < .35 || !double.IsFinite(measured) ||
                    Math.Abs(SeatVision.AngleDifference(TargetHeading(from,last), arrow)) > 25)
                {
                    speed = candidate = acceleration = 0;
                    Memory.ForgetSpeed();
                }
                else
                {
                    // A plausible sudden surge can cause an early release. Require
                    // corroboration before extrapolating a large jump in velocity.
                    double reference = speed > 0 ? speed : Memory.Recent(now);
                    bool changed = reference > 0 && Math.Abs(measured-reference) > reference * .5;
                    bool corroborated = candidate > 0 && Math.Abs(measured-candidate) <= candidate * .35;
                    candidate = measured;
                    if (changed && !corroborated)
                    {
                        speed = acceleration = 0;
                    }
                    else
                    {
                        double prior = speed;
                        speed = prior == 0 ? measured : prior * .35 + measured * .65;
                        acceleration = prior == 0 ? 0 : (speed - prior) * 1000 / elapsed;
                        Memory.Sample(speed, now, interval);
                        // Only a measured straight segment can establish passage
                        // between frames, never the predicted search location.
                        crossingStart = from;
                        CrossedGoal = input is "W" or "WA" or "WD" or "S" or "SA" or "SD" or "A" or "D" &&
                            elapsed <= 450 && travel <= 28 &&
                            from.DistanceTo(goal) > radius && last.DistanceTo(goal) > radius &&
                            new RouteSegment(from, last, radius).Offset(goal) <= radius;
                    }
                }
            }
            baseline = last;
            started = now;
        }

        internal WorldPoint? Predict(WorldPoint anchor, long now, string input)
        {
            long elapsed = now - stamp;
            if (baseline == null || speed == 0 || input != keys || anchor != last ||
                elapsed is <= 0 or > 450) return null;
            double dt = elapsed / 1000d;
            double step = speed * dt + Math.Clamp(acceleration * dt * dt * .5, -speed * dt * .25, speed * dt * .25);
            if (step + radius >= last.DistanceTo(goal) || step > 28) return null;
            var (sin, cos) = Math.SinCos(heading * Math.PI / 180);
            return new WorldPoint(last.X - step * cos, last.Y - step * sin);
        }

        internal static bool RequiresConfirmation(WorldPoint last, WorldPoint prior, WorldPoint fix) =>
            prior.DistanceTo(fix) > 3 + last.DistanceTo(prior);
    }
}
