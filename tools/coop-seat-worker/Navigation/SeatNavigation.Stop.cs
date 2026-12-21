namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private bool SoloGround => Rendezvous == null && CollectArtifacts == null && BeginLiftPickup == null;

    // A pure wait following an action at the same authored position does not
    // require another approach if the script left us stationary within the
    // ordinary ground gate. Keep its own node, wait and action dispatch.
    private static bool WaitAtSamePoint(SeatWaypoint? previous, SeatWaypoint node) =>
        previous is { Type: "target", Mode: "walk" or "run" or "dash", Action: "combat_script",
            DirectGlide: false, LandingDelay: 0, Curve: null, Corridor: null, TravelInterrupt: null } &&
        node is { Type: "target", Action: "combat_script", Commands: [{ Name: "wait", A: > 0 }],
            Strategy: null, Curve: null, Corridor: null, TravelInterrupt: null, DirectGlide: false, LandingDelay: 0 } &&
        previous.Point == node.Point && previous.Mode == node.Mode && previous.EditorLayer == node.EditorLayer &&
        SoloMarker(previous) && SoloMarker(node);

    private static bool SoloMarker(SeatWaypoint node) =>
        node.SyncPoint.Length == 0 || node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal);

    private static bool AllowTapLanding(SeatWaypoint node, SeatWaypoint? next, RouteSegment line) =>
        line is { Curve: null, Corridor: null, Length: >= 1.6 } &&
        node is { Type: "target", Mode: "walk" or "run" or "dash", DirectGlide: false,
            TravelInterrupt: null, LandingDelay: 0, Curve: null, Corridor: null } &&
        (next == null || next is { Mode: "walk" or "run" or "dash", Type: "path" or "target",
            Curve: null, Corridor: null, DirectGlide: false } && next.EditorLayer == node.EditorLayer) &&
        (node is { Action: "", SyncPoint: "", Strategy: null, Commands.Count: 0 } ||
            next != null && WaitAtSamePoint(node, next));

    private sealed class GroundTarget(RouteSegment line, bool allowTapLanding = false, bool waitOnly = false)
    {
        internal const double Radius = .8;
        internal const double ApproachDistance = 3.6;
        internal const double RestartDistance = 8;
        internal enum State { Waiting, Arrived, Short, Past, Outside }

        internal static bool Past(RouteSegment line, WorldPoint point)
        {
            // An earlier branch of a returning curve may be beyond the
            // final tangent. Only the terminal branch owns the stop line.
            if (line.Length == 0 || line.Curve != null && line.Length - line.Along(point) > Radius)
                return false;
            var from = line.Curve?.Samples[^2] ?? line.Start;
            double dot = (point.X - line.End.X) * (from.X - line.End.X) +
                (point.Y - line.End.Y) * (from.Y - line.End.Y);
            return dot < 0;
        }

        // A fresh start has no measured speed. Near a goal a full key hold
        // through the next capture can cross the line before the first fix.
        internal static bool ShouldSettle(RouteSegment line, WorldPoint point, double distance, bool moving = true) =>
            distance <= (moving ? ApproachDistance : RestartDistance) || Past(line, point);

        internal State Position(WorldPoint point)
        {
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) return State.Outside;
            if (line.Corridor?.Allows(previousTap?.Point ?? point, point) == false) return State.Outside;
            if (Past(line, point))
            {
                // Only an observed final tap from the incoming side can
                // straddle the plane. Never plan a stroke through it.
                if (!allowTapLanding || previousTap is not { } tap ||
                    line is not { Curve: null, Corridor: null, Length: >= 1.6 } ||
                    tap.Point.DistanceTo(line.End) > 1.4 || tap.Point.DistanceTo(point) > 1.55 ||
                    point.DistanceTo(line.End) > Radius) return State.Past;
                double beyond = ((point.X - line.End.X) * (line.End.X - line.Start.X) +
                    (point.Y - line.End.Y) * (line.End.Y - line.Start.Y)) / line.Length;
                if (beyond > .25) return State.Past;
            }
            return line.Remaining(point) <= (waitOnly ? 1.35 : Radius) ? State.Arrived : State.Short;
        }

        private (WorldPoint Point, State Side, long At)? first;
        private int samples;
        private long latest;
        internal State Observe(Pose pose, long stamp, long now, long released)
        {
            // A delayed capture can predate key-up. Elapsed processing time
            // and repeated frames do not count towards the stationary window.
            if (pose is not { Motion: SeatMotion.Normal, WaitMs: 0 } ||
                stamp <= released || stamp <= latest || now - stamp is < 0 or > 250)
            {
                first = null;
                return State.Waiting;
            }
            latest = stamp;
            line.Progress?.Observe(line, pose.Point);
            var side = Position(pose.Point);
            // Two distinct post-line fixes already prove an overrun, even
            // while coasting. One noisy fix must not terminate the approach.
            if (side == State.Past && first is { Side: State.Past } missed &&
                stamp - missed.At is >= 80 and <= 600) return State.Past;
            if (first is not { } prior || side != prior.Side ||
                prior.Point.DistanceTo(pose.Point) > .2 || stamp - prior.At > 800)
            {
                first = (pose.Point, side, stamp);
                samples = 1;
                return State.Waiting;
            }
            // Only intermediate taps well short of the line can use the
            // shorter window. Never release an action on the shorter window.
            bool adjusting = side == State.Short &&
                line.Curve == null && line.Corridor == null && line.Remaining(pose.Point) >= 1.8 && line.Length - line.Along(pose.Point) >= 1.6;
            return ++samples >= (adjusting ? 2 : 3) && stamp - prior.At >= (adjusting ? 120 : 300) ? side : State.Waiting;
        }

        // The first stroke starts from verified rest without sprint. Renew it
        // only on a fresh, closing fix. Reserve coast and key-up latency using
        // the distance to the terminal plane, not the longer slant distance.
        internal int StrokeBudget(WorldPoint point, double speed, long age)
        {
            if (line.Curve != null || line.Corridor != null || line.Length < 1 ||
                age is < 0 or > 160 || speed < 0 || !double.IsFinite(speed) ||
                Position(point) != State.Short || line.Remaining(point) > RestartDistance + .5 ||
                line.Offset(point) > 1.6) return 0;
            double upper = speed == 0 ? 18 : Math.Max(9, speed * 1.35);
            double room = line.Length - line.Along(point) - .55;
            double budget = 1000 * room / upper - age - 165;
            return budget >= 55 ? (int)Math.Min(budget, 225) : 0;
        }

        private double? response;
        private (WorldPoint Point, int Duration)? previousTap;

        // A short press from rest can produce no displacement, then a
        // whole stride. Compare real eight-way chords for that stride
        // before lengthening the same key into the terminal plane.
        internal double LandingChord(WorldPoint point, double axis, double nominal, double stride)
        {
            if (line.Curve != null || line.Corridor != null || line.Length < .5 ||
                line.Remaining(point) > 1.4 || stride is < .7 or > 1.25 ||
                !Past(line, ProjectMotion(point, nominal, stride + .09))) return nominal;
            double best = Radius, result = nominal;
            for (int i = -3; i <= 4; ++i)
            {
                double candidate = axis + 45*i;
                if (Math.Abs(SeatVision.AngleDifference(candidate, line.Heading(0))) >= 89 ||
                    Past(line, ProjectMotion(point, candidate, stride + .09))) continue;
                double error = ProjectMotion(point, candidate, stride).DistanceTo(line.End);
                if (error >= best) continue;
                best = error;
                result = candidate;
            }
            return result;
        }
        internal (string First, string? Second, int Duration)? Tap(WorldPoint point, double axis)
        {
            if (!double.IsFinite(axis) || Position(point) != State.Short) return null;
            // Aim on the incoming side. Include coast in the measured response
            // of a short unaccelerated key press, independently of sprint pace.
            double inset = Math.Min(Radius * .5, line.Length * .5);
            var aim = line.Curve is { } curve
                ? curve.At(Math.Min(line.Along(point) + 1, line.Length - inset))
                : ProjectMotion(line.End, line.Heading(line.Length) + 180, inset);
            bool open = line.Curve == null && line.Corridor == null && line.Remaining(point) >= 2.4;
            double speed = previousTap is { } last
                ? Math.Clamp(1000 * point.DistanceTo(last.Point) / last.Duration, 3, 72) : open ? 19 : 24;
            // On an unobstructed straight, use the measured response for the
            // next tap. Keep the first probe and constrained approaches conservative.
            bool measured = previousTap is { } probe && line.Curve == null && line.Corridor == null &&
                point.DistanceTo(probe.Point) >= .35;
            double step = point.DistanceTo(aim) * (measured ? 1 : open ? .98 : .8);
            int limit = previousTap == null ? (open ? 190 : 100)
                : measured && step > 2 ? 300 : 150;
            int duration = (int)Math.Clamp(1000 * step / speed, 16, limit);
            if (previousTap is { } previous) duration = Math.Min(duration, 2 * previous.Duration);
            var keys = DirectionKeys(SeatVision.AngleDifference(TargetHeading(point, aim), axis));
            double heading = ChordHeading(axis, keys.First, keys.Second);
            if (previousTap is { } lastMove)
            {
                double shift = point.DistanceTo(lastMove.Point);
                // Two consistent measured steps can establish the response
                // before even the first tap near the edge. One is only used
                // after a press actually failed to move the character.
                double? priorResponse = response;
                if (shift >= .35) response = shift;
                if (priorResponse is double stride && (shift < .18 ||
                    shift >= .7 && Math.Abs(shift - stride) <= .22))
                {
                    double safer = LandingChord(point, axis, heading, Math.Max(shift, stride));
                    if (safer != heading)
                    {
                        keys = DirectionKeys(SeatVision.AngleDifference(safer, axis));
                        heading = ChordHeading(axis, keys.First, keys.Second);
                    }
                }
            }
            // Long diagonal corrections need a second steering sample before
            // the shortest side of the terminal gate disappears.
            if (measured && step > 2 &&
                Math.Abs(SeatVision.AngleDifference(heading, TargetHeading(point, aim))) > 10)
                duration = Math.Min(duration, 150);
            // A slow probe can be followed by normal pace. Reserve a 25%
            // recovery and one late release on the actual discrete heading.
            if (line.Curve == null && line.Length > 0)
            {
                double along = Math.Cos(SeatVision.AngleDifference(heading, line.Heading(0)) * Math.PI / 180);
                if (along > 0)
                {
                    double room = line.Length - line.Along(point);
                    double upper = previousTap == null ? speed : speed * 1.25;
                    double budget = 1000 * room / (upper * along) - 12;
                    if (budget < 16) return null;
                    duration = (int)Math.Min(duration, budget);
                }
            }
            // Check the real eight-way chord, including room for a late key-up.
            var to = ProjectMotion(point, heading, speed * (duration + 8) / 1000);
            if (Past(line, to) || line.Corridor?.Allows(point, to) == false) return null;
            previousTap = (point, duration);
            first = null;
            return (keys.First, keys.Second, duration);
        }
    }

    // Count one completed approach per key release. A single still frame,
    // a missed read or a long approach stroke never consumes three attempts.
    private sealed class PrecisionAttempts
    {
        private long last;
        private int count;
        internal bool Confirm(bool released, double remaining, long stamp)
        {
            if (!released || stamp <= last) return false;
            last = stamp;
            if (!double.IsFinite(remaining) || remaining > 1.35) { count = 0; return false; }
            return ++count >= 3;
        }
    }

    private sealed class TargetProgress
    {
        private double best = double.PositiveInfinity;
        private int attempts;
        private bool checkedAxis;
        internal enum Action { Continue, Confirm, Stop }
        internal Action Check(double remaining)
        {
            // A sideways oscillation is displacement, but not progress.
            if (remaining <= best - .35)
            {
                best = remaining;
                attempts = 0;
                return Action.Continue;
            }
            if (++attempts < 3) return Action.Continue;
            if (checkedAxis) return Action.Stop;
            checkedAxis = true;
            attempts = 0;
            return Action.Confirm;
        }
    }

    private async Task SettleTargetAsync(RouteSegment line, SeatMovement movement,
        bool allowTapLanding = false, bool waitOnly = false, bool follow = false)
    {
        movement.Stop();
        GroundTarget NewStop() => new(line, allowTapLanding, waitOnly);
        var target = NewStop();
        int taps = 0;
        bool triedStroke = false;
        bool alignedApproach = false, pressed = false;
        var precision = new PrecisionAttempts();
        var progress = new TargetProgress();
        long started = Environment.TickCount64, released = started;
        while (Environment.TickCount64 - started < 16000)
        {
            await Task.Delay(35, _ct);
            var pose = await ReadPositionAsync(!waitOnly, movement, line.End, GroundTarget.Radius, routeChords: true);
            Shots?.Pose(pose.Point, pose.Arrow, line.Remaining(pose.Point), "stop");
            if (pose.Motion != SeatMotion.Normal)
                throw new NavigationFailure("目标点停稳复核中断，未执行后续动作。") { RetryMotion = true };
            switch (target.Observe(pose, _lastMapFix, Environment.TickCount64, released))
            {
                case GroundTarget.State.Waiting: continue;
                case GroundTarget.State.Past:
                    throw new NavigationFailure("已越过目标线，停止移动且不执行后续动作。") { RetryMotion = true };
                case GroundTarget.State.Outside:
                    throw new NavigationFailure("目标点停车位置超出导航走廊或位于禁行区。");
                case GroundTarget.State.Arrived:
                    if (_bearing.NeedsConfirmation) _bearing.Reset();
                    if (waitOnly) Diagnostic?.Invoke("wait-in-place");
                    else if (GroundTarget.Past(line, pose.Point)) Diagnostic?.Invoke("tap-landed");
                    Diagnostic?.Invoke("target-settled");
                    return;
            }
            if (waitOnly)
            {
                // Actual displacement was too large. Restore the strict
                // target and acquire a heading before sending any key.
                waitOnly = false;
                target = NewStop();
                released = Environment.TickCount64;
                continue;
            }
            if (follow && line.Curve == null && line.Corridor == null &&
                precision.Confirm(pressed, line.Remaining(pose.Point), _lastMapFix))
            {
                Diagnostic?.Invoke("target-three");
                _bearing.Reset();
                return;
            }
            pressed = false;
            if (follow && !alignedApproach && line.Curve == null && line.Corridor == null &&
                line.Remaining(pose.Point) > 1.4 && pose.Forward is double facing && !_bearing.NeedsConfirmation)
            {
                alignedApproach = true;
                double turn = SeatVision.AngleDifference(TargetHeading(pose.Point, line.End), facing);
                if (Math.Abs(turn) > 12)
                {
                    long delay = _centerReadyAt - Environment.TickCount64;
                    if (delay > 0) await Task.Delay((int)delay, _ct);
                    if (Math.Abs(turn) > 120) await FaceLargeTurnAsync(pose.Point, line.End, turn);
                    else await TurnAsync(turn, opening: true, hall: true);
                    released = Environment.TickCount64;
                    target = NewStop();
                    continue;
                }
            }
            if (line.Curve == null && line.Corridor == null)
            {
                switch (progress.Check(line.Remaining(pose.Point)))
                {
                    case TargetProgress.Action.Confirm:
                        Diagnostic?.Invoke("target-recheck");
                        _bearing.Reset();
                        target = NewStop();
                        released = Environment.TickCount64;
                        continue;
                    case TargetProgress.Action.Stop:
                        throw new NavigationFailure("精确接近时复核方向后仍未靠近目标，已停止移动。") { RetryMotion = true };
                }
            }
            if (!triedStroke && pose.Forward.HasValue && !_bearing.NeedsConfirmation &&
                target.StrokeBudget(pose.Point, 0, Environment.TickCount64 - _lastMapFix) > 0)
            {
                triedStroke = true;
                double strokeSpeed = 0;
                Diagnostic?.Invoke("target-approach");
                try
                {
                    for (int frame = 0; frame < 10 && pose.Forward is double forward; frame++)
                    {
                        var from = pose.Point;
                        long stamp = _lastMapFix;
                        int budget = target.StrokeBudget(from, strokeSpeed, Environment.TickCount64 - stamp);
                        if (budget == 0 || _bearing.NeedsConfirmation) break;
                        var direction = DirectionKeys(SeatVision.AngleDifference(TargetHeading(from, line.End), forward));
                        if (follow && direction != ("W", null)) break;
                        _ct.ThrowIfCancellationRequested();
                        movement.Hold(direction.First, direction.Second, false);
                        long until = Environment.TickCount64 + budget;
                        movement.LimitHold(until);
                        // The first capture can be from before key-down. Keep
                        // the original deadline while waiting for game response.
                        if (frame == 0 && budget >= 155) await Task.Delay(80, _ct);
                        do
                        {
                            pose = await ReadPositionAsync(true, movement, line.End, GroundTarget.Radius, routeChords: true);
                        }
                        while (movement.Moving && pose is { Motion: SeatMotion.Normal, WaitMs: 0 } &&
                            until - Environment.TickCount64 >= 75 && from.DistanceTo(pose.Point) < .25);
                        if (movement.RecoverFromStall() || !movement.Moving ||
                            pose is not { Motion: SeatMotion.Normal, WaitMs: 0 }) break;
                        Shots?.Pose(pose.Point, pose.Arrow, line.Remaining(pose.Point), movement.Keys);
                        long elapsed = _lastMapFix - stamp;
                        if (elapsed is < 35 or > 300 || from.DistanceTo(pose.Point) < .25 ||
                            line.Remaining(pose.Point) >= line.Remaining(from)) break;
                        strokeSpeed = Math.Max(strokeSpeed, from.DistanceTo(pose.Point) * 1000 / elapsed);
                        Diagnostic?.Invoke(FormattableString.Invariant($"stroke-{frame + 1}-d{line.Remaining(pose.Point):F2}"));
                    }
                }
                finally { movement.Stop(); movement.RecoverFromStall(); }
                released = Environment.TickCount64;
                target = NewStop();
                continue;
            }
            if (line.Remaining(pose.Point) > GroundTarget.RestartDistance + .5 ||
                ++taps > 20 || pose.Forward is not double axis ||
                target.Tap(pose.Point, axis) is not { } tap) break;
            _ct.ThrowIfCancellationRequested();
            Diagnostic?.Invoke(FormattableString.Invariant($"tap-{tap.Duration}-d{line.Remaining(pose.Point):F2}-{tap.First}{tap.Second}"));
            pressed = true;
            movement.Hold(tap.First, tap.Second, false);
            try { await Task.Delay(tap.Duration, _ct); }
            finally { movement.Stop(); }
            released = Environment.TickCount64;
        }
        throw new NavigationFailure("未能在目标点前精准停稳，已停止移动。") { RetryMotion = true };
    }
}
