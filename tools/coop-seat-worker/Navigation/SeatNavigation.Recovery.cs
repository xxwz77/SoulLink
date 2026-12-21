namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Only route movement calls this controller. Scripted key sequences run
    // synchronously in ExecuteAsync, with no steering or landing callback.
    private sealed class AirTrack(WorldPoint? start, WorldPoint end, bool direct = false, bool landing = false, bool alignForward = false)
    {
        private WorldPoint? origin = start, sample;
        private double? axis, chord;
        private long last;
        internal bool Correcting { get; private set; }
        private bool aligned;
        private long? lastTrim;
        internal double Correction { get; private set; }

        // A jump script can reopen the glider on a different bearing. Refine
        // the current chord only after a fresh measured step corroborates it.
        // Reject short, stale, unsteady and already converging approaches.
        internal double LandingTrim(WorldPoint from, Pose pose, long now)
        {
            double distance = pose.Point.DistanceTo(end);
            if (!landing || pose is not { Motion: SeatMotion.Flying, WaitMs: 0, Arrow: double heading } ||
                distance < 4 || now - lastTrim < 450 || from.DistanceTo(pose.Point) is < 2.5 or > 6 ||
                Math.Abs(SeatVision.AngleDifference(TargetHeading(from, pose.Point), heading)) > 16)
                return 0;
            double delta = SeatVision.AngleDifference(TargetHeading(pose.Point, end), heading);
            if (Math.Abs(delta) is < 6 or > 30 || distance * Math.Abs(Math.Sin(delta * Math.PI / 180)) < .85)
                return 0;
            lastTrim = now;
            return Math.Clamp(delta, -15, 15);
        }
        private (WorldPoint Point, long At)? approach;

        // During the last fraction of a second the glider keeps moving
        // after key-up. Use two real fixes on the incoming segment. Never
        // accept a predicted coordinate, a side pass or a stale sample.
        internal bool ClosingOnLanding(Pose pose, long now)
        {
            if (pose is not { Motion: SeatMotion.Flying, WaitMs: 0, Arrow: double facing } ||
                origin is not WorldPoint from) { approach = null; return false; }
            double distance = pose.Point.DistanceTo(end);
            var previous = approach;
            if (previous == null || now - previous.Value.At > 600 || distance > 2.35 &&
                now - previous.Value.At >= 245)
                approach = (pose.Point, now);
            if (distance > 2.35 || previous is not { } prior || now - prior.At is < 50 or > 600 ||
                prior.Point.DistanceTo(end) - distance < .75 ||
                new RouteSegment(from, end, 1.25).Offset(pose.Point) > 1.25) return false;
            // The last rounded cell alone is too short to give a stable
            // bearing. Compare against the incoming direction from the prior.
            double bearing = TargetHeading(prior.Point, end);
            return Math.Abs(SeatVision.AngleDifference(facing, bearing)) <= 38 &&
                Math.Abs(SeatVision.AngleDifference(TargetHeading(prior.Point, pose.Point), bearing)) <= 38;
        }

        // A diagonal key alone can be off by 22.5 degrees. Remove that
        // residual once at launch, before the glider gains sideways speed.
        internal double StartTrim(Pose pose)
        {
            if (aligned || pose.Motion != SeatMotion.Flying || pose.WaitMs != 0 ||
                pose.Forward is not double forward || pose.Point.DistanceTo(end) < 6) return 0;
            aligned = true;
            double relative = SeatVision.AngleDifference(TargetHeading(pose.Point, end), forward);
            double trim = relative - Math.Round(relative / 45) * 45;
            if (Math.Abs(trim) < 4) return 0;
            Interrupt();
            return trim;
        }

        internal void Interrupt()
        {
            approach = null;
            sample = null;
            axis = chord = null;
            Correcting = false;
        }

        internal double? Steer(Pose pose, double radius, long now)
        {
            Correction = 0;
            if (pose.WaitMs > 0 || now - last > 650 || now < last) Interrupt();
            last = now;
            double distance = pose.Point.DistanceTo(end);
            if (pose.Motion != SeatMotion.Flying || distance <= radius)
            {
                Interrupt();
                return null;
            }
            origin ??= pose.Point;
            var line = new RouteSegment(origin.Value, end, 1.4);
            double offset = line.Offset(pose.Point);
            Correcting = !direct && offset > (Correcting ? .7 : line.Tolerance);
            // The arrow follows the actor, including strafes. Use a measured
            // displacement under one chord to refine the camera reference.
            axis ??= pose.Forward;
            if (sample is WorldPoint from && from.DistanceTo(pose.Point) >= 2.5 && chord is double held)
            {
                if (axis.HasValue)
                    axis = MeasuredAxis(from, pose.Point, pose.Arrow, held, axis.Value);
                else if (held == 0 && from.DistanceTo(pose.Point) <= 6)
                    axis = TargetHeading(from, pose.Point);
                sample = null;
                // Use real forward motion to correct residual yaw before resorting
                // to lateral keys. The player arrow is not the camera during strafes.
                if (alignForward && held == 0 && distance > 4 && pose.Arrow is double facing &&
                    pose.WaitMs == 0 && from.DistanceTo(pose.Point) <= 6 &&
                    Math.Abs(SeatVision.AngleDifference(TargetHeading(from, pose.Point), facing)) <= 16 &&
                    (lastTrim == null || now - lastTrim >= 480))
                {
                    double turn = SeatVision.AngleDifference(TargetHeading(pose.Point, end), facing);
                    if (Math.Abs(turn) is > 4 and <= 55 && distance * Math.Abs(Math.Sin(turn * Math.PI / 180)) > .8)
                    {
                        Correction = Math.Clamp(turn, -32, 32);
                        lastTrim = now;
                        axis = facing + Correction;
                        sample = pose.Point;
                        return held;
                    }
                }
                Correction = LandingTrim(from, pose, now);
                if (Correction != 0)
                {
                    axis = pose.Arrow!.Value - held + Correction;
                    sample = pose.Point;
                    return held;
                }
            }
            var aim = Correcting ? line.Ahead(pose.Point, Math.Min(offset * 2, Math.Clamp(distance * .28, 2.1, 3.2))) : end;
            double direction = axis is double forward ? TravelDirection(
                SeatVision.AngleDifference(TargetHeading(pose.Point, aim), forward),
                distance, radius, Correcting ? null : chord) : 0;
            if (landing && distance <= 6 && axis is double landingAxis)
            {
                double target = SeatVision.AngleDifference(TargetHeading(pose.Point, end), landingAxis);
                double miss = SeatVision.AngleDifference(target, direction);
                if (Math.Abs(miss) > 24 && distance * Math.Abs(Math.Sin(miss * Math.PI / 180)) > .95)
                    direction = Math.Round(target / 45) * 45;
            }
            if (alignForward && distance > 5 && axis is double camera &&
                Math.Abs(SeatVision.AngleDifference(TargetHeading(pose.Point, end), camera)) <= 35)
                direction = 0;
            if (direction != chord || sample == null) sample = pose.Point;
            return chord = direction;
        }
    }

    private bool SteerFlight(AirTrack track, Pose pose, double radius, SeatMovement movement)
    {
        bool correcting = track.Correcting;
        if (track.Steer(pose, radius, Environment.TickCount64) is not double direction) return false;
        if (correcting != track.Correcting)
        {
            string phase = track.Correcting ? "air-correct" : "air-rejoined";
            Diagnostic?.Invoke(phase);
            Shots?.Stage(phase);
        }
        _ct.ThrowIfCancellationRequested();
        if (track.Correction != 0 && pose.Arrow is double heading)
        {
            _bearing.Reset(heading - direction);
            int delta = _bearing.Plan(track.Correction, now: Environment.TickCount64, routeTrim: true);
            if (delta != 0) _game.Move(delta, 0);
            Shots?.Stage("glide-trim");
        }
        var keys = DirectionKeys(direction);
        movement.Hold(keys.First, keys.Second, false);
        return true;
    }

    // The route owns the line. Never rebase it onto a noisy fix or a failed
    // sideways step. Each node owns its own history and recovery budget.
    private sealed class GroundTrack(RouteSegment segment, bool followFile = false, bool allowRelease = false)
    {
        internal RouteSegment Segment { get; } = segment;
        internal bool CanRelease(Pose fix) => allowRelease && followFile &&
            Segment is { Corridor: null, Curve: null } && fix is { Motion: SeatMotion.Normal, WaitMs: 0, Arrow: double } &&
            WithinReach(fix.Point) && Segment.Length - Segment.Along(fix.Point) >= 6 &&
            Segment.Remaining(fix.Point) >= 6;

        private long? outside;
        private long last;
        private double best = double.PositiveInfinity;
        private int retries;
        internal int Attempts => retries;
        private double recoverySpeed;
        private double distanceAtBest;
        private double alongAtBest;
        internal void ResetSamples() { outside = null; best = double.PositiveInfinity; }
        internal int BeginRecovery()
        {
            ResetSamples();
            if (++retries > 3) throw new NavigationFailure("反复偏离，三次回线后仍未稳定") { RetryMotion = true };
            return retries;
        }

        // The line and the arrival radius stay fixed. Only the time and
        // room allowed for recovery vary with measured speed. Compare against
        // a sustained improvement, not a single oscillating minimap cell.
        internal bool NeedsCorrection(WorldPoint point, long now, double speed = 0)
        {
            double offset = Segment.Offset(point);
            if (now - last > 900 || now < last) { ResetSamples(); recoverySpeed = 0; }
            last = now;
            if (offset <= Segment.Tolerance) { ResetSamples(); recoverySpeed = 0; return false; }
            if (followFile && double.IsFinite(speed))
                recoverySpeed = Math.Max(recoverySpeed, Math.Clamp(speed, 0, 32));
            double along = Segment.Along(point);
            double remaining = Segment.Curve is { } curve ? curve.Length - along : point.DistanceTo(Segment.End);
            if (outside == null || offset < best - .35 && (!followFile || remaining <= distanceAtBest + .35))
            {
                outside = now;
                best = offset;
                distanceAtBest = remaining;
                alongAtBest = along;
                return false;
            }
            if (followFile)
            {
                // Crossing the corridor changes steering, not key state.
                // Stop for sustained divergence or a genuine loss of progress.
                bool forward = remaining < distanceAtBest - .4 && along > alongAtBest + .3;
                bool receding = remaining > distanceAtBest + 1.5;
                bool diverging = offset > best + 1.5;
                long elapsed = now - outside.Value;
                if (receding || diverging && !forward) return elapsed >= 420;
                if (forward && !diverging) return false;
                return elapsed >= (forward ? 1300 : 850);
            }
            return now - outside >= (offset > Segment.Tolerance + 1.25 ? 120 : 650);
        }

        internal bool Settled(Pose before, Pose after) =>
            before.WaitMs == 0 && after.WaitMs == 0 &&
            before.Motion == SeatMotion.Normal && after.Motion == SeatMotion.Normal &&
            before.Point.DistanceTo(after.Point) <= .9 && after.Arrow.HasValue && before.Arrow.HasValue &&
            Math.Abs(SeatVision.AngleDifference(before.Arrow.Value,after.Arrow.Value)) <= 15;

        // A planar fix alone cannot identify an arbitrary floor or justify
        // walking back across a gap. Only correct locally on a stable surface.
        internal static double ReturnDistance(double tolerance, double speed) =>
            tolerance + Math.Clamp(4 + speed * .2, 4, 8);

        internal bool WithinReach(WorldPoint point) => Segment.Offset(point) <= (followFile
            ? Math.Max(Segment is { Curve: null, Corridor: null } ? GroundTarget.RestartDistance : 0,
                ReturnDistance(Segment.Tolerance, recoverySpeed))
            : Math.Clamp(Segment.Tolerance + 2.5, 3.5, 5.5));
        internal bool BackOnLine(WorldPoint point) => Segment.Offset(point) <= Math.Max(.65, Segment.Tolerance * .7);
        // On the last few metres a tangent-based merge can overshoot the
        // endpoint, especially after a jump into a short, sharp turn.
        internal bool ApproachEnd(WorldPoint point) =>
            followFile && Segment is { Curve: null, Corridor: null } &&
            WithinReach(point) && Segment.Length - Segment.Along(point) <= Segment.Offset(point) + 1;

        internal bool Reached(WorldPoint point, double radius) =>
            radius > 0 && Segment.Remaining(point) <= radius;

        internal double ReturnChord(WorldPoint point, double axis, bool approachEnd) =>
            approachEnd ? Math.Round(SeatVision.AngleDifference(TargetHeading(point, Segment.End), axis) / 45) * 45
                        : RejoinChord(point, axis);

        internal static int ReturnPulse(double distance, double speed, int stalled)
        {
            int normal = Pulse(distance, speed);
            // The first tap can be shorter than a frame or the start of
            // walking. Extend only a stopped, remeasured step.
            return stalled == 0 || speed > 0 ? normal : Math.Max(normal, Math.Min(180, 80 + stalled * 30));
        }
        // Merge ahead of the projection. Quantize relative to the camera only
        // after limiting the turn, so even the rounded key chord advances.
        internal double RejoinChord(WorldPoint point, double axis)
        {
            var (foot, along) = Segment.Locate(point);
            double tangent = Segment.Heading(along);
            double look = Math.Clamp(point.DistanceTo(foot), 1, 5);
            var aim = Segment.Ahead(point, look);
            double correction = SeatVision.AngleDifference(TargetHeading(point, aim), tangent);
            double desired = tangent + Math.Clamp(correction, -55, 55);
            return Math.Round(SeatVision.AngleDifference(desired, axis) / 45) * 45;
        }

        internal static int Pulse(double distance, double speed) =>
            speed <= 0 ? 40 : (int)Math.Clamp(1000 * Math.Min(distance * .65, 1.1) / Math.Max(speed, 2), 20, 180);
    }

    internal Action<double, double, double?, double>? GroundObservation { get; init; }

    private async Task<WorldPoint> CorrectGroundAsync(GroundTrack track, SeatMovement movement, double radius = 0)
    {
        movement.Stop();
        _game.ReleaseAll();
        _bearing.Reset();
        int attempt = track.BeginRecovery();
        Diagnostic?.Invoke("route-recover");
        SoloProgress?.Invoke($"偏离路线，重新定位并回线 · 第 {attempt} 次");
        Overlay?.Log("偏离路线，重新定位并回线");
        Shots?.Stage("route-recover");
        var segment = track.Segment;

        async Task<Pose> Stable()
        {
            Pose? last = null;
            for (int i = 0; i < 8; ++i)
            {
                await Task.Delay(105, _ct);
                var fresh = await ReadPositionAsync(false, movement, segment.End);
                if (last is Pose prior && track.Settled(prior, fresh))
                {
                    GroundObservation?.Invoke(segment.Remaining(fresh.Point), segment.Offset(fresh.Point),
                        fresh.Arrow, TargetHeading(fresh.Point, segment.End));
                    if (!track.WithinReach(fresh.Point))
                    {
                        last = null;
                        continue;
                    }
                    return fresh;
                }
                last = fresh;
            }
            throw new NavigationFailure("回线时无法确认稳定地面与朝向") { RetryMotion = true };
        }

        var current = await Stable();
        double speed = groundPace.Recent(Environment.TickCount64);
        int stalled = 0;
        var blocked = new BlockedSteps();
        try
        {
            // Rotate the camera back to the measured actor heading before
            // selecting relative keys. A mouse turn alone is not a new fix.
            double axis = 0;
            bool center = true;
            for (int step = 0; ; step++)
            {
                if (track.Reached(current.Point, radius) || track.BackOnLine(current.Point)) break;
                if (center || step >= 14 || stalled >= 4)
                {
                    movement.Stop();
                    _game.ReleaseAll();
                    _bearing.Reset();
                    if (step > 0)
                    {
                        Diagnostic?.Invoke("route-recheck");
                        SoloProgress?.Invoke("回线进度不足，松键后复核位置与朝向");
                        _weatherMap?.Interrupt();
                        current = await Stable();
                        if (track.Reached(current.Point, radius) || track.BackOnLine(current.Point)) break;
                    }
                    if (step >= 14 || stalled >= 4)
                        throw new NavigationFailure("复核后仍未能回线，已松开按键") { RetryMotion = true };
                    await CenterAsync(current.Arrow!.Value);
                    long wait = _centerReadyAt - Environment.TickCount64;
                    if (wait > 0) await Task.Delay((int)wait, _ct);
                    current = await Stable();
                    if (track.Reached(current.Point, radius) || track.BackOnLine(current.Point)) break;
                    axis = current.Arrow!.Value;
                    center = false;
                }
                bool end = radius > 0 && track.ApproachEnd(current.Point);
                if (!end && segment.Along(current.Point) >= segment.Length) return current.Point;
                double Gap(WorldPoint point) => end ? segment.Remaining(point) : segment.Offset(point);
                double old = Gap(current.Point);
                var chord = track.ReturnChord(current.Point, axis, end);
                var keys = DirectionKeys(chord);
                int duration = GroundTrack.ReturnPulse(old, speed, stalled);
                _ct.ThrowIfCancellationRequested();
                movement.Hold(keys.First, keys.Second, false);
                try { await Task.Delay(duration, _ct); }
                finally { movement.Stop(); }
                var next = await Stable();
                double gain = old - Gap(next.Point);
                double moved = current.Point.DistanceTo(next.Point);
                // Interrupted pulses never reach GroundStall's continuous-input timer.
                // Require actual held keys and fresh, settled fixes on the same layer.
                if (blocked.Observe(current.Point, next.Point, duration) && !track.BackOnLine(next.Point) &&
                    !track.Reached(next.Point, radius) && await ReleaseGroundContactAsync(track, movement, next))
                {
                    current = await Stable();
                    stalled = 0;
                    center = true;
                    speed = 0;
                    continue;
                }
                axis = MeasuredAxis(current.Point, next.Point, next.Arrow, chord, axis);
                if (gain >= .2)
                {
                    stalled = 0;
                    speed = Math.Clamp(1000 * moved / duration, 2, 32);
                }
                else
                {
                    stalled++;
                    center = gain < -.8 || stalled == 2;
                    speed = moved < .25 ? 0 : Math.Clamp(1000 * moved / duration, 2, 32);
                }
                current = next;
            }
            Diagnostic?.Invoke("route-rejoined");
            SoloProgress?.Invoke("重新定位完成，继续当前节点");
            return current.Point;
        }
        finally { movement.Stop(); _bearing.Reset(); }
    }
}
