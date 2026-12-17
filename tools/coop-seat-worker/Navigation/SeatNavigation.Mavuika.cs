using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Walking is a party role. A skill at the destination temporarily takes
    // control after movement, and does not determine who covers the leg.
    private readonly record struct WalkingLeg(bool Walk, bool Ride, bool StayMounted, bool ActionAtEnd)
    {
        // A destination skill ends a ride at the point, not at the previous
        // vertex. Count its approach once; never credit anything beyond it.
        internal double RidingDistance(SeatWaypoint[] nodes, int index)
        {
            double extra = 0;
            var leg = this;
            for (int i = index; leg.StayMounted && i + 1 < nodes.Length && i < index + 6; ++i)
            {
                var next = nodes[i + 1];
                extra += nodes[i].Point.DistanceTo(next.Point);
                leg = Plan(next, i + 2 < nodes.Length ? nodes[i + 2] : null, false, false);
            }
            return extra;
        }

        internal static bool RoomToBoard(double here, double onward) =>
            here >= (onward > 0 ? 10 : 20) && here + onward >= 26;

        internal static bool MovementOnly(SeatWaypoint node) =>
            node is { Strategy: null, SyncPoint: "", Action: "combat_script", Commands.Count: > 0 } &&
            node.Commands.All(c => c is { Name: "wait" } or { Name: "click", Key: "right" } or
                { Name: "keydown" or "keyup" or "keypress" or "hold", Key: "W" or "A" or "S" or "D" or "SPACE" });

        internal static WalkingLeg Plan(SeatWaypoint node, SeatWaypoint? next, bool scripted, bool collecting)
        {
            if (scripted || collecting || node.Type is not ("path" or "target") ||
                node.DirectGlide || node.RouteLog != null) return default;
            bool ground = node.Curve == null && node.Corridor == null && node.Mode is "dash" or "run" or "walk";
            bool action = node.Action == "combat_script" && node.Strategy != null;
            if (node.Action != "" && !action && node.Action != "stop_flying" ||
                node.SyncPoint != "" && !action) return default;
            bool onward = ground && !action && node.Type == "path" &&
                next is { Type: "path" or "target", Mode: "dash" or "run" or "walk",
                    DirectGlide: false, RouteLog: null, Curve: null, Corridor: null } &&
                (next is { Action: "", SyncPoint: "", Commands.Count: 0 } ||
                 next is { Action: "combat_script", Strategy: not null });
            return new(true, ground, onward, action);
        }
    }

    // Never cache the active party or skill timing across jobs.
    private sealed class MavuikaTravel(SeatNavigation nav, PotParty party, bool soloRider = false)
    {
        internal enum Icon { Unknown, Ready, Board, Riding }
        private const string Rider = "玛薇卡";
        private string? original;
        private long readyAt, started, lastRide, lostLine, nextTimer, timerDue;
        private int riderSlot, wrongSlot;
        private long nextSlotCheck, retrySelectAt;
        private string[]? members;
        private bool unavailable;
        private int onFrames, readyFrames, boardFrames;
        private long nextGroup;
        private bool jetPrompt;
        private int groundFrames;
        private long lastGroup;
        private WorldPoint? alignedGoal;
        private (WorldPoint From, double Heading)? hopStart;
        private double observedHop;
        private WorldPoint? ridingGoal;
        private bool switchSent;
        private AirJump? jump;
        private bool gliding;
        internal bool Engaged { get; private set; }
        internal bool Selected => original != null;
        internal bool ReturningRider => Selected;
        internal bool CanInspectLaunch => Selected && !Engaged && wrongSlot == 0 &&
            Environment.TickCount64 >= readyAt;
        internal bool CanSelect => !unavailable && !Selected && Environment.TickCount64 >= readyAt;
        internal bool CanResumeWalk => !unavailable && !Selected && Environment.TickCount64 >= retrySelectAt;
        internal bool CanBoard => Selected && !Engaged && wrongSlot == 0 &&
            (onFrames >= 2 || (readyFrames >= 2 || boardFrames >= 2) && Environment.TickCount64 >= readyAt);
        internal bool OwnsLaunch => Engaged && !gliding;

        internal bool Riding { get; private set; }

        // The dismount arrow has a narrow upper stroke and a filled lower
        // wedge. Sample its interior and the gaps, excluding the cooldown rim.
        internal static Icon SkillIcon(Mat frame)
        {
            if (frame.Width != GameWindow.Width || frame.Height != GameWindow.Height ||
                frame.Type() != MatType.CV_8UC3) return Icon.Unknown;
            int Value(int x, int y)
            {
                int sum = 0;
                for (int j = y - 1; j <= y + 1; j++)
                for (int i = x - 1; i <= x + 1; i++)
                {
                    var p = frame.At<Vec3b>(j, i);
                    sum += Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
                }
                return sum / 9;
            }
            int body = Math.Min(Math.Min(Value(1694,978), Value(1700,986)),
                Math.Min(Math.Min(Value(1702,992), Value(1703,1004)), Math.Min(Value(1695,997), Value(1708,997))));
            int gaps = Math.Max(Value(1688,992), Math.Max(Value(1692,1006), Value(1709,985)));
            if (body >= 165 && body - gaps >= 42) return Icon.Riding;
            // The motorcycle wheel means the skill is active on foot.
            // It requires one toggle, not another long press.
            int wheel = Math.Min(Math.Min(Value(1688,980), Value(1694,990)),
                Math.Min(Value(1690,1006), Math.Min(Value(1708,998), Value(1718,992))));
            int spokes = Math.Max(Value(1688,992), Math.Max(Value(1702,992), Value(1700,1006)));
            if (wheel >= 165 && wheel - spokes >= 40) return Icon.Board;
            int star = Math.Min(Math.Min(Value(1700,986), Value(1702,992)), Value(1688,992));
            int corners = Math.Max(Math.Max(Value(1708,997), Value(1692,1006)), Math.Max(Value(1709,985), Value(1694,978)));
            if (star >= 165 && star - corners >= 48) return Icon.Ready;
            // Against pale terrain the upper corner can be lit as well.
            // Require all four bright tips and local contrast in every gap.
            if (star >= 205 && Math.Min(Value(1699,983), Math.Min(Value(1700,998), Value(1708,992))) >= 210 &&
                Math.Min(Value(1700,986), Value(1702,992)) - Math.Max(Math.Max(Value(1691,985), Value(1692,999)),
                    Math.Max(Value(1708,997), Value(1709,985))) >= 40) return Icon.Ready;
            return Icon.Unknown;
        }

        internal void Observe(Mat frame)
        {
            long now = Environment.TickCount64;
            if (now >= nextSlotCheck)
            {
                int active = party.TravelSlot(frame);
                nextSlotCheck = now + (active == riderSlot ? 850 : 150);
                if (active == riderSlot) wrongSlot = 0;
                else if (active > 0 && ++wrongSlot >= 2)
                {
                    Report("travel-changed");
                    nav.TravelAvatar = null;
                    original = null;
                    Engaged = Riding = false;
                    readyFrames = onFrames = wrongSlot = 0;
                    readyAt = now + 800;
                    return;
                }
            }
            if (!Selected || wrongSlot != 0) return;
            var icon = SkillIcon(frame);
            if (icon == Icon.Unknown && now >= nextTimer && now - started > 1800 && now >= readyAt)
            {
                nextTimer = now + 220;
                int remaining = nav.ReadShieldCooldown(frame, glyphsOnly: true);
                if (remaining > 0)
                {
                    long due = now + remaining;
                    if (Math.Abs(due - timerDue) < 400)
                    {
                        readyAt = due;
                        Report("travel-cd-" + remaining);
                    }
                    timerDue = due;
                }
            }
            onFrames = icon == Icon.Riding ? onFrames + 1 : 0;
            boardFrames = icon == Icon.Board ? boardFrames + 1 : 0;
            readyFrames = icon == Icon.Ready ? readyFrames + 1 : 0;
            // A stable ready icon supersedes an earlier OCR estimate, but
            // never shorten the guard after sending a skill input.
            if (started != 0 && !Engaged && readyFrames == 2 && now - started >= 2000)
            {
                if (readyAt == timerDue) readyAt = now;
                Report("travel-ready-again");
            }
            if (!Engaged) return;
            jetPrompt = SeatVision.BikeJetPrompt(frame);
            groundFrames = icon == Icon.Riding && !jetPrompt ? Math.Min(2, groundFrames + 1) : 0;
            if (icon == Icon.Riding) lastRide = Environment.TickCount64;
            if (!Riding && onFrames >= 2)
            {
                Riding = true;
                Report("travel-mounted");
            }
        }

        internal static bool Eligible(SeatWaypoint node, RouteCourse? route, bool returning = false) =>
            node is { Type: "path" or "target", SyncPoint: "", Commands.Count: 0,
                Strategy: null, DirectGlide: false, RouteLog: null, Curve: null, Corridor: null } && route is { ScriptedEntry: false } &&
            (node is { Mode: "dash" or "run", Action: "" } && route.Segment.Start.DistanceTo(node.Point) >= 25 ||
             returning && node is { Type: "path", Mode: "walk", Action: "" } &&
                route.Segment.Start.DistanceTo(node.Point) >= 25 ||
             node is { Mode: "fly", Action: "stop_flying", LandingDelaySpecified: false } &&
                route.Segment.Start.DistanceTo(node.Point) >= 50);

        // Look past a transit point only if the next full leg can be ridden.
        // Never spend distance beyond a turn, a target or a scripted action.
        internal static double Continuation(SeatWaypoint node, SeatWaypoint? next, RouteSegment leg, bool returning = false)
        {
            if (leg.Curve != null || next?.Curve != null || next?.Corridor != null || node.Type != "path" || node.Mode == "fly" ||
                next is not { Type: "path", Mode: "dash" or "run" or "walk", Action: "", Commands.Count: 0,
                    SyncPoint: "", Strategy: null, DirectGlide: false, RouteLog: null }) return 0;
            double length = node.Point.DistanceTo(next.Point);
            if (next.Mode == "walk" && (!returning || length < 25)) return 0;
            return length >= 6 && Math.Abs(SeatVision.AngleDifference(TargetHeading(leg.Start, leg.End),
                TargetHeading(node.Point, next.Point))) <= 55 ? length : 0;
        }

        internal static double LookAhead(SeatWaypoint[] nodes, int index, RouteCourse? course, bool returning = false)
        {
            if (course == null) return 0;
            var leg = course.Segment;
            double extra = 0;
            for (int i = index; i + 1 < nodes.Length && i < index + 6; ++i)
            {
                double length = Continuation(nodes[i], nodes[i+1], leg, returning);
                if (length <= 0) break;
                extra += length;
                leg = new(nodes[i].Point, nodes[i+1].Point, leg.Tolerance);
            }
            return extra;
        }

        // Carry momentum over plain, collinear path nodes only. The ordinary
        // riding horizon can include bends and is deliberately independent.
        internal static double StraightRun(SeatWaypoint[] nodes, int index, RouteCourse? course)
        {
            if (course == null || course.ScriptedEntry) return 0;
            var leg = course.Segment;
            double length = 0;
            double heading = TargetHeading(leg.Start, leg.End);
            for (int i = index; i + 1 < nodes.Length && i < index + 6; i++)
            {
                var current = nodes[i];
                var next = nodes[i + 1];
                double add = Continuation(current, next, leg, true);
                if (add <= 0 || current.Mode != next.Mode || current.Action != "" ||
                    current.SyncPoint != "" || current.Commands.Count != 0 || current.Strategy != null ||
                    current.RouteLog != null || current.DirectGlide || current.LandingDelay != 0 ||
                    next.LandingDelay != 0 || Math.Abs(SeatVision.AngleDifference(heading,
                        TargetHeading(current.Point, next.Point))) > 2) break;
                length += add;
                leg = new(current.Point, next.Point, leg.Tolerance);
            }
            return length;
        }

        internal static bool WorthBoarding(double remaining, double onFoot)
        {
            // Allow time for switching and a slow approach. Keep the initial
            // acceleration inside the current leg, even on a continuous route.
            double speed = onFoot > 0 ? Math.Clamp(onFoot, 4, 12) : 7;
            return remaining >= 40 && (remaining - 14) * (1 / speed - 1d / 17) >= 2.1;
        }

        internal bool ShouldBoard(double here, double onward, double onFoot, bool ground) =>
            soloRider && Selected && ground ? WalkingLeg.RoomToBoard(here, onward) :
            here >= 20 && WorthBoarding(here + onward, onFoot);

        private void Report(string code)
        {
            nav.Shots?.Stage(code);
            nav.Diagnostic?.Invoke(code);
        }

        internal static bool Aligned(Pose pose, WorldPoint goal) =>
            pose.Motion == SeatMotion.Normal && pose.Arrow is double arrow &&
            Math.Abs(SeatVision.AngleDifference(TargetHeading(pose.Point, goal), arrow)) <= 10;

        internal async Task InspectAsync()
        {
            members = null;
            unavailable = false;
            readyAt = 0;
            try
            {
                var team = await party.StrategyPartyAsync(nav._ct);
                members = team.Members;
                riderSlot = Array.IndexOf(members, Rider) + 1;
                unavailable = riderSlot == 0;
                Report(unavailable ? "travel-party-skip" : "travel-party-found");
                nav.SoloProgress?.Invoke(unavailable ? "队伍无玛薇卡，按路线移动" :
                    $"当前出战 {team.Active} · 玛薇卡在 {riderSlot} 号位");
            }
            catch (NavigationFailure)
            {
                readyAt = Environment.TickCount64 + 2500;
                Report("travel-party-unknown");
            }
        }

        internal async Task SelectAsync(SeatMovement movement)
        {
            movement.Stop();
            var ct = nav._ct;
            if (members == null) await InspectAsync();
            if (members == null || unavailable) return;
            int stable = 0;
            string? prior = null;
            for (int i = 0; i < 11; i++)
            {
                if (i > 0) await Task.Delay(90, ct);
                ct.ThrowIfCancellationRequested();
                using var frame = GameVision.CaptureIfAvailable(nav._game, fresh: true);
                int active = frame != null && nav._vision.IsMain(frame) &&
                    nav._vision.Motion(frame) == SeatMotion.Normal ? party.TravelSlot(frame) : 0;
                if (active != riderSlot) stable = 0;
                if (active <= 0 || active > members.Length) continue;
                if (active != riderSlot)
                {
                    if (prior == null || i == 6)
                    {
                        prior ??= members[active - 1];
                        nav._game.Press(riderSlot.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    continue;
                }
                if (++stable < 2) continue;
                original = prior ?? Rider;
                nav.TravelAvatar = Rider;
                onFrames = boardFrames = readyFrames = wrongSlot = 0;
                nextSlotCheck = Environment.TickCount64 + 850;
                Report("travel-rider");
                nav.SoloProgress?.Invoke("已确认玛薇卡出战");
                Observe(frame!);
                return;
            }
            retrySelectAt = readyAt = Environment.TickCount64 + 2500;
            members = null;
            Report("travel-switch-failed");
        }

        internal async Task<bool> TryBoardAsync(SeatMovement movement, WorldPoint from, WorldPoint goal, bool rolling,
            bool inspectLaunch)
        {
            if (!CanBoard && !(inspectLaunch && !rolling && CanInspectLaunch)) return false;
            if (!rolling) movement.Stop();
            var ct = nav._ct;
            Icon previous = !rolling ? Icon.Unknown : readyFrames >= 2 ? Icon.Ready :
                boardFrames >= 2 ? Icon.Board : Icon.Riding;
            bool permitted = false;
            for (int i = 0; i < (rolling ? 1 : inspectLaunch ? 5 : 8); i++)
            {
                if (i > 0) await Task.Delay(85, ct);
                using var frame = GameVision.CaptureIfAvailable(nav._game, fresh: true);
                if (frame == null || !nav._vision.IsMain(frame) || !party.IsTravelSlot(frame, riderSlot) ||
                    nav._vision.Motion(frame) != SeatMotion.Normal ||
                    SeatArrow.Heading(frame) + nav._mapRotation is not double heading ||
                    !(Math.Abs(SeatVision.AngleDifference(TargetHeading(from, goal), heading)) <= 12))
                {
                    previous = Icon.Unknown;
                    continue;
                }
                var icon = SkillIcon(frame);
                if (icon == previous && icon != Icon.Unknown)
                {
                    permitted = true;
                    break;
                }
                previous = icon;
            }
            if (!permitted)
            {
                if (rolling) return false;
                Report("travel-icon-unknown");
                readyAt = Environment.TickCount64 + 3000;
                return true;
            }
            ct.ThrowIfCancellationRequested();
            started = Environment.TickCount64;
            readyAt = started + 2000;
            timerDue = 0;
            Engaged = true;
            jump = null;
            nextGroup = 0;
            lastGroup = 0;
            alignedGoal = null;
            hopStart = null;
            ridingGoal = null;
            groundFrames = 0;
            jetPrompt = false;
            gliding = false;
            lostLine = 0;
            Riding = previous == Icon.Riding;
            onFrames = readyFrames = boardFrames = 0;
            switchSent = previous == Icon.Board;
            if (Riding)
            {
                lastRide = started;
                Report("travel-mounted");
                return true;
            }
            Report("travel-ready");
            if (switchSent)
            {
                nav._game.Press("E");
                Report("travel-toggle");
                return true;
            }
            if (rolling)
            {
                movement.MaintainChord();
                Report("travel-rolling");
            }
            nav._game.KeyDown("E");
            try { await Task.Delay(450, ct); }
            finally { nav._game.KeyUp("E"); }
            nextGroup = Environment.TickCount64 + GroupGapMs;
            Report("travel-mount-input");
            if (rolling) movement.MaintainChord();
            if (!rolling) await Task.Delay(120, ct);
            return true;
        }

        internal void CompleteBoard(Pose pose, WorldPoint goal)
        {
            if (switchSent || Riding || boardFrames < 2 || wrongSlot > 0 ||
                Environment.TickCount64 - started < 720 || !Aligned(pose, goal)) return;
            using var f = GameVision.CaptureIfAvailable(nav._game, fresh: true);
            if (f == null || !nav._vision.IsMain(f) || !party.IsTravelSlot(f, riderSlot) ||
                nav._vision.Motion(f) != SeatMotion.Normal || SkillIcon(f) != Icon.Board) return;
            nav._ct.ThrowIfCancellationRequested();
            switchSent = true;
            nav._game.Press("E");
            Report("travel-toggle");
        }

        internal bool ShouldLeave(Pose pose, MotionPrior model, double distance, RouteSegment leg,
            bool stayMounted = false)
        {
            long now = Environment.TickCount64;
            if (hopStart is { } start && now - lastGroup >= HopCycleMs)
            {
                hopStart = null;
                long elapsed = now - lastGroup;
                if (elapsed <= HopCycleMs + 350 && Riding && now - lastRide <= 180 &&
                    pose is { WaitMs: 0, Motion: SeatMotion.Normal } && leg.Offset(pose.Point) <= leg.Tolerance &&
                    Math.Abs(SeatVision.AngleDifference(start.Heading, TargetHeading(start.From, pose.Point))) <= 12)
                {
                    double span = start.From.DistanceTo(pose.Point) * HopCycleMs / elapsed;
                    if (span is >= 12 and <= 55)
                    {
                        observedHop = Math.Max(span, observedHop * .9);
                        nav.Diagnostic?.Invoke($"hop-measured-{span:F0}");
                    }
                }
            }
            if (pose.Motion != SeatMotion.Normal) return false;
            if (leg.Offset(pose.Point) > 6) lostLine = lostLine == 0 ? now : lostLine;
            else lostLine = 0;
            if (!stayMounted && distance <= Math.Clamp(model.Lead(now) + 8, 12, 21)) Report("travel-approach");
            else if (lostLine != 0 && now - lostLine > 850) Report("travel-offline");
            else if (Riding ? readyFrames >= 2 || now - lastRide > 1050 : now - started > 3200)
                Report("travel-ended");
            else return false;
            return true;
        }

        // The E icon remains lit during a fall. Only the movement HUD
        // can confirm gliding. Run on fresh navigation frames, even while
        // the minimap is waiting for a fix, without a second capture loop.
        internal sealed class AirJump(long secondUp)
        {
            internal const int RetryGapMs = 150;
            internal enum Command { Wait, Retry, Confirm, Release, Approach, Lost }
            private long lastDown = secondUp, lastSample = long.MinValue;
            private long? recovery, lostSince;
            private int wings;
            private (long At, double Remaining)? anchor;
            private double speed;
            internal bool CanRepeat => recovery == null && wings == 0;
            internal static double ApproachDistance(double speed) => Math.Clamp(8 + .6 * speed, 13, 22);

            internal Command Next(long sample, long now, SeatMotion motion, double remaining, bool mounted,
                bool prompt = true)
            {
                if (sample <= lastSample || sample <= lastDown || now - sample is < 0 or > 150)
                    return Command.Wait;
                lastSample = sample;
                if (motion == SeatMotion.Flying)
                    return ++wings >= 2 ? Command.Confirm : Command.Wait;
                if (motion == SeatMotion.Climbing || remaining <= 8 || recovery is long since && now - since >= 1600)
                    return Command.Release;
                if (wings > 0)
                {
                    wings = 0;
                    return Command.Wait;
                }

                // The boost key disappears during thrust. Measure progress
                // towards this landing, independently of HUD animation.
                if (anchor is not { } prior) anchor = (sample, remaining);
                else if (sample - prior.At >= 300)
                {
                    speed = (prior.Remaining - remaining) * 1000 / (sample - prior.At);
                    anchor = (sample, remaining);
                }
                if (recovery == null)
                {
                    if (remaining > ApproachDistance(speed))
                    {
                        // Horizontal momentum alone cannot rule out a fall.
                        if (mounted && prompt)
                        {
                            lostSince = null;
                            return Command.Wait;
                        }
                        lostSince ??= sample;
                        if (sample - lostSince < (mounted ? 680 : 180)) return Command.Wait;
                    }
                    if (now - lastDown < RetryGapMs || sample - lastDown < 80) return Command.Wait;
                    recovery = lastDown = now;
                    return remaining <= ApproachDistance(speed) ? Command.Approach : Command.Lost;
                }
                if (now - lastDown < RetryGapMs || sample - lastDown < 80) return Command.Wait;
                lastDown = now;
                return Command.Retry;
            }
        }

        internal const int GroupGapMs = 200, PairGapMs = 150, ThirdGapMs = 100, HopCycleMs = 1500;

        internal static bool RoomForLaunch(double distance, double speed, double lead)
        {
            double seconds = (GroupGapMs + PairGapMs + 65) / 1000d;
            return distance > Math.Max(14, lead) + seconds * Math.Max(12, speed);
        }

        // A jump carries momentum past the last steering sample. Reserve a
        // separate braking interval at a turn, action, landing or end point.
        internal readonly record struct HopPlan(double Span, double Reserve, double Runway)
        {
            internal bool CanJump => Runway > Span + Reserve;
        }

        internal static HopPlan PlanHop(double distance, double speed, double lead, double measured, double straight)
        {
            double span = Math.Max(Math.Max(20, speed) * HopCycleMs / 1000, measured);
            double reserve = Math.Max(18, lead) + Math.Max(12, .65 * span * 1000 / HopCycleMs);
            return new(span, reserve, distance + straight);
        }

        private async Task GroupAsync(SeatMovement movement, bool air)
        {
            long prior = lastGroup == 0 ? nextGroup - GroupGapMs : lastGroup;
            async Task<long> Tap(long delay)
            {
                if (delay > 0) await Task.Delay((int)delay, nav._ct);
                nav._ct.ThrowIfCancellationRequested();
                movement.CheckDeadline();
                long at = Environment.TickCount64;
                // BGI's j is a key press with no hold between down and up.
                try { nav._game.KeyDown("SPACE"); }
                finally { nav._game.KeyUp("SPACE"); }
                return at;
            }
            long delay = nextGroup - Environment.TickCount64;
            if (delay > 0) await Task.Delay((int)delay, nav._ct);
            nav._ct.ThrowIfCancellationRequested();
            movement.MaintainChord();
            long a = await Tap(0);
            // Already off the lip: the jump action is now the ignition.
            // On level ground use jump, ignite, cut thrust, then coast.
            bool airborne = air && jetPrompt;
            long b = airborne ? a : await Tap(PairGapMs);
            long c = air ? b : await Tap(ThirdGapMs);
            long end = Environment.TickCount64;
            lastGroup = a;
            nextGroup = a + HopCycleMs;
            groundFrames = 0;
            if (air) jump = new AirJump(end);
            Report(!air ? "travel-hop" : airborne ? "travel-air-entry" : "travel-launch");
            nav.Diagnostic?.Invoke($"jump-ms-{(prior > 0 ? a - prior : 0)}" +
                (airborne ? "" : $"-{b - a}") + (air ? "" : $"-{c - b}"));
        }

        internal async Task<bool> RepeatAsync(SeatMovement movement, Pose pose, WorldPoint goal,
            MotionPrior model, bool air, double straight = 0)
        {
            long now = Environment.TickCount64;
            if (!Engaged || wrongSlot != 0 || !Riding || now - lastRide > 180 || now < nextGroup ||
                pose.WaitMs != 0 || !Aligned(pose, goal) ||
                air && !RoomForLaunch(pose.Point.DistanceTo(goal), model.ApproachSpeed(now), model.Lead(now)))
                return false;
            if (air)
            {
                if (!OwnsLaunch || jump != null ||
                    pose.Forward is double axis &&
                    Math.Abs(SeatVision.AngleDifference(TargetHeading(pose.Point, goal), axis)) > 14 ||
                    !pose.Forward.HasValue && !movement.Advancing) return false;
                movement.Hold("W", null, false);
            }
            else
            {
                if (groundFrames < 2 || !movement.Moving || nav._bearing.NeedsConfirmation ||
                    pose.Forward is not double forward)
                    return false;
                double distance = pose.Point.DistanceTo(goal);
                var plan = PlanHop(distance, model.ApproachSpeed(now), model.Lead(now), observedHop, straight);
                if (!plan.CanJump || distance < 10)
                {
                    if (ridingGoal != goal)
                        nav.Diagnostic?.Invoke($"hop-ride-{plan.Runway:F0}-{plan.Span:F0}-{plan.Reserve:F0}");
                    ridingGoal = goal;
                    return false;
                }
                // On the bike the camera follows the jump, changing the world
                // bearing of A/D/S even when the arrow was initially on course.
                if (!movement.Advancing)
                {
                    if (alignedGoal == goal) return false;
                    alignedGoal = goal;
                    movement.Stop();
                    await nav.CenterAsync(pose.Arrow);
                    nav._ct.ThrowIfCancellationRequested();
                    movement.Hold("W", null, false);
                    model.Reset();
                    Report("travel-hop-align");
                    return true;
                }
                if (Math.Abs(SeatVision.AngleDifference(TargetHeading(pose.Point, goal), forward)) > 10)
                    return false;
                hopStart = (pose.Point, forward);
                nav.Diagnostic?.Invoke($"hop-go-{plan.Runway:F0}-{plan.Span:F0}-{plan.Reserve:F0}");
            }
            await GroupAsync(movement, air);
            return true;
        }

        internal void CheckFlight(Mat frame, long sample, double remaining, SeatMovement movement)
        {
            if (!OwnsLaunch || jump == null) return;
            var motion = nav._vision.Motion(frame);
            var command = jump.Next(sample, Environment.TickCount64, motion, remaining,
                mounted: Riding && Environment.TickCount64 - lastRide < 200,
                prompt: jetPrompt);
            switch (command)
            {
                case AirJump.Command.Approach:
                case AirJump.Command.Lost:
                case AirJump.Command.Retry:
                    nav._ct.ThrowIfCancellationRequested();
                    movement.CheckDeadline();
                    nav._game.Press("SPACE");
                    Report(command == AirJump.Command.Approach ? "travel-wing-distance" :
                        command == AirJump.Command.Lost ? "travel-wing-lost" : "travel-air-retry");
                    break;
                case AirJump.Command.Confirm:
                    gliding = true;
                    Report("travel-flight-confirmed");
                    break;
                case AirJump.Command.Release:
                    gliding = true;
                    Report("travel-glide");
                    break;
            }
        }

        internal void CheckLaunchTimeout()
        {
            if (OwnsLaunch && jump == null && Environment.TickCount64 - started > 2100)
            {
                gliding = true;
                Report("travel-glide");
            }
        }

        internal async Task LeaveAsync(SeatMovement movement)
        {
            var ct = nav._ct;
            if (Riding && Environment.TickCount64 - lastRide < 500)
            {
                // Never toggle E on an unclear HUD or if the ride ended naturally.
                bool Seen()
                {
                    using var current = GameVision.CaptureIfAvailable(nav._game, fresh: true);
                    return current != null && nav._vision.IsMain(current) && party.IsTravelSlot(current, riderSlot) &&
                        nav._vision.Motion(current) == SeatMotion.Normal && SkillIcon(current) == Icon.Riding;
                }
                if (Seen())
                {
                    movement.Stop();
                    await Task.Delay(55, ct);
                    if (Seen())
                    {
                        ct.ThrowIfCancellationRequested();
                        nav._game.Press("E");
                        // While coasting off uneven terrain the first input
                        // can be locked out. Retry once only if the same
                        // rider and dismount arrow persist on fresh frames.
                        for (int check = 1; check <= 8; check++)
                        {
                            await Task.Delay(160, ct);
                            if (!Seen()) break;
                            if (check == 4)
                            {
                                using var confirm = GameVision.CaptureIfAvailable(nav._game, fresh: true);
                                if (confirm == null || !nav._vision.IsMain(confirm) ||
                                    !party.IsTravelSlot(confirm, riderSlot) ||
                                    nav._vision.Motion(confirm) != SeatMotion.Normal ||
                                    SkillIcon(confirm) != Icon.Riding || SeatVision.BikeJetPrompt(confirm))
                                    continue;
                                ct.ThrowIfCancellationRequested();
                                nav._game.Press("E");
                                Report("travel-dismount-retry");
                            }
                            if (check == 8) throw new NavigationFailure("未能确认火神已下车。");
                        }
                    }
                }
            }
            Engaged = false;
            Riding = false;
            onFrames = readyFrames = 0;
            Report("travel-return");
        }

        internal async Task HandOffAsync(SeatMovement movement)
        {
            // The named action selects its own actor. Never detour via the
            // previous shield or pickup character just to switch again.
            if (Engaged) await LeaveAsync(movement);
            original = null;
            nav.TravelAvatar = null;
            Report("travel-action");
        }

        internal async Task RestoreAsync(SeatMovement movement)
        {
            if (Engaged) await LeaveAsync(movement);
            if (original == null) return;
            movement.Stop();
            if (original != Rider)
            {
                await party.SelectActiveAvatarAsync(original, _ => { }, nav._ct, retryBlocked: true);
                Report("travel-restore");
            }
            original = null;
            nav.TravelAvatar = null;
        }
    }
}
