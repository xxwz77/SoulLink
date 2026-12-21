using System.Numerics;

namespace SoulLink.CoopSeat;

// Offline reconstruction of one jump or one uninterrupted group of fly nodes.
// No frame clock, input, recorded route or search for a different route.
internal static partial class NavAir
{
    private static readonly NavAirProfile Profile = NavAirProfile.Diagnostic;
    private static Vector2 XY(Vector3 p) => new(p.X, p.Y);
    private static Vector2 Target(SeatWaypoint n) => new((float)n.Point.X, (float)n.Point.Y);
    private static Vector2? PlungeCenter(SeatWaypoint n, NavActionPlan plan) =>
        n is { Type: "path", Mode: "fly" } &&
        plan.Landing is { DelayMs: null, FollowedByGround: true } ? Target(n) : null;

    internal static IReadOnlyList<NavLeg> Build(NavSurface map, SeatWaypoint[] group, Vector3 from,
        SeatWaypoint? next = null, Vector2? finalContact = null, Vector2? firstContact = null) =>
        new Flight(map, from, finalContact: finalContact, firstContact: firstContact).Solve(group, next);

    internal static IReadOnlyList<NavLeg> Build(NavSurface map, SeatWaypoint[] group, NavAirEntry entry,
        SeatWaypoint? next = null) => new Flight(map, entry.Foot, entry).Solve(group, next);

    private sealed partial class Flight(NavSurface map, Vector3 from, NavAirEntry? entry = null,
        Vector2? finalContact = null, Vector2? firstContact = null)
    {
        private readonly List<NavLeg> legs = [];
        private Vector3 foot = from, velocity;
        private Vector2 heading;
        private NavContact contact = NavContact.Ground;
        private double remaining = Profile.GlideSeconds;
        private bool held;
        private int id;
        private static readonly SeatCommand Press = new("keypress", "SPACE");

        internal IReadOnlyList<NavLeg> Solve(SeatWaypoint[] group, SeatWaypoint? next)
        {
            try { return SolveCore(group, next); }
            catch (Exception e) when (e is NavCollisionException or InvalidDataException or NotSupportedException)
            {
                if (group.Length != 0) e.Data["NavAirNodeId"] = id;
                throw;
            }
        }

        private IReadOnlyList<NavLeg> SolveCore(SeatWaypoint[] group, SeatWaypoint? next)
        {
            if (group.Length != 0) id = group[0].Id;
            if (group.Length == 0 || !(group.Length == 1 && group[0].Mode == "jump" ||
                group.All(n => n.Mode == "fly")))
                throw new InvalidDataException("空中段必须是一次 jump 或连续 fly 节点。");
            if (firstContact is { } first && (group.Length < 2 || group[0].Type != "path" ||
                !float.IsFinite(first.LengthSquared()) || Vector2.Distance(first, Target(group[0])) > 1.35f ||
                Vector2.Dot(first - XY(foot), Target(group[0]) - XY(foot)) <= 0))
                throw new InvalidDataException("连续滑翔首节点不在原路径到达范围内。");
            if (entry is { } air)
            {
                if (group[0].Mode != "fly" || !(air.FallSeconds > 0) || !double.IsFinite(air.FallSeconds) ||
                    !(air.RemainingGlideSeconds > 0 && air.RemainingGlideSeconds <= Profile.GlideSeconds) ||
                    !float.IsFinite(air.Velocity.LengthSquared()) || air.Velocity.Z > 0 ||
                    Math.Abs(air.Velocity.Z + Profile.Gravity * air.FallSeconds) > .0001 ||
                    air.Velocity.Z < -Profile.MaxFallSpeed || XY(air.Velocity).Length() > Profile.GlideSpeed)
                    throw new InvalidDataException("脚本离地入口缺少可信的下落状态。");
                var origin = new Vector3(XY(foot) - XY(air.Velocity) * (float)air.FallSeconds,
                    (float)(foot.Z + .5 * Profile.Gravity * air.FallSeconds * air.FallSeconds));
                if (XY(foot) == XY(origin))
                    throw new InvalidDataException("脚本离地入口没有移动方向。");
                map.CheckFallDeparture(origin, XY(foot));
                if (map.AirTouch(origin, XY(foot), air.FallSeconds, 0, Profile.Gravity).HasValue)
                    throw new InvalidDataException("脚本入口已在开翼前落地。");
                map.CheckArc(origin, foot, air.FallSeconds, Profile.Gravity);
                map.CheckAirCoverage(origin, foot, air.FallSeconds, Profile.Gravity);
                map.CheckAir(foot, foot, 0);
                contact = NavContact.Air;
                velocity = air.Velocity;
                remaining = air.RemainingGlideSeconds;
                if (XY(velocity) != default) heading = Vector2.Normalize(XY(velocity));
            }
            else map.CheckGround(foot, foot);

            for (int i = 0; i < group.Length; i++)
            {
                var n = group[i];
                id = n.Id;
                var after = i + 1 < group.Length ? group[i + 1] : next;
                var plan = NavActions.Read(n, after);
                if (!plan.Moves || n.DirectGlide || n.Curve != null || n.Corridor != null ||
                    n.SyncPoint.Length != 0)
                    throw new NotSupportedException($"节点 {id} 的空中入口、曲线或条件动作尚不能复核。");
                // The caller verifies the original incoming arrival interval.
                // Earlier nodes and every action continue to refer to the file.
                Vector2 target = i == 0 && firstContact.HasValue ? firstContact.Value :
                    i == group.Length - 1 && finalContact.HasValue ? finalContact.Value : Target(n);
                float distance = Vector2.Distance(XY(foot), target);
                if (!float.IsFinite(distance) || distance > 1000)
                    throw new InvalidDataException($"节点 {id} 空中目标无效。");
                if (contact == NavContact.Ground)
                    Launch(n.Mode, target, Target(n), after?.Mode == "climb");
                else if (i == 0)
                    Space(Press, "flight-entry", null);
                if (contact == NavContact.Glide)
                    GlideTo(target);
                if (contact == NavContact.Climb && firstWall is { } barrier)
                {
                    try
                    {
                        float stamina = (float)(240 * remaining / Profile.GlideSeconds);
                        var plunge = PlungeCenter(n, plan);
                        var climb = preparedGrip ?? NavClimb.BuildAttached(map, id, foot, target, barrier.Hit.Face, stamina, plunge);
                        preparedGrip = null;
                        NavClimb.CheckAttached(map, id, foot, target, barrier.Hit.Face, stamina, climb, plunge);
                        legs.AddRange(climb);
                        remaining -= climb.Sum(l => l.Climb?.StaminaCost ?? 0) * Profile.GlideSeconds / 240;
                        foot = climb[^1].Points[^1];
                        contact = climb[^1].Air?.Exit ?? NavContact.Ground;
                        velocity = contact == NavContact.Air ? climb[^1].Air!.ExitVelocity : default;
                    }
                    catch (Exception e) when (e is NotSupportedException or InvalidDataException)
                    {
                        barrier.Data["NavAirAttach"] = $"从 {foot} 尝试攀附失败。{e.Message}";
                        throw barrier;
                    }
                }
                if (contact == NavContact.Ground)
                {
                    try { Walk(target); }
                    catch (NavCollisionException) when (n.Mode == "jump" && remaining == Profile.GlideSeconds &&
                        legs[^1] is { Motion: NavMotion.Jump, Air.Exit: NavContact.Ground } &&
                        Vector2.Distance(XY(foot), Target(n)) <= 3.6f)
                    {
                        // JumpApproach suppresses another pulse while closing
                        // in. W can reach a wall on foot after landing. Require
                        // the complete approach and a real grounded grip.
                        var tail = NavClimb.Build(map, id, foot, target);
                        if (!tail.Any(l => l.Motion == NavMotion.Climb)) throw;
                        NavClimb.Check(map, id, foot, target, tail);
                        legs.AddRange(tail);
                        remaining -= tail.Sum(l => l.Climb?.StaminaCost ?? 0) * Profile.GlideSeconds / 240;
                        foot = tail[^1].Points[^1];
                    }
                }
                if (XY(foot) != target)
                    throw new NotSupportedException($"节点 {id} 空中轨迹未抵达原路线。");
                // MoveNodeAsync cannot carry a jump chord into a different
                // ground mode. On ordinary arrival it releases movement and
                // requires a second near-target fix after a 90 ms delay.
                // PaceMemory starts at a 140 ms cadence. Only permit natural
                // contact in this bounded diagnostic window, with no new key.
                if (n is { Mode: "jump", Type: "path" } && plan.After.IsEmpty &&
                    after is { Type: "path" or "target", Mode: "walk" or "run" or "dash" } &&
                    contact == NavContact.Glide && XY(velocity) == default)
                {
                    const double confirmation = .09 + .14;
                    if (map.AirTouch(foot, target, confirmation, velocity.Z, 0).HasValue)
                        Advance(confirmation, target, 0, NavMotion.Glide, "jump-arrival");
                }

                if (plan.SkippedAvatarBranch)
                {
                    legs.Add(new(id, NavMotion.Interact, [foot, foot])
                    {
                        DurationMs = 0, ActionIndex = 0, AvatarBranchOnly = true,
                        Air = new(velocity, velocity, 0, remaining, contact, contact, NavSpaceEffect.None, "avatar-branch")
                    });
                }
                for (int j = 0; j < plan.After.Length; j++)
                {
                    var action = plan.After[j];
                    if (action.Kind == NavActionKind.StopFlying && plan.Landing is { } land)
                    {
                        Marker(action.Command, j, "stop_flying", contact, NavSpaceEffect.None, velocity);
                        var indicator = contact == NavContact.Glide ? SeatMotion.Flying : SeatMotion.Normal;
                        foreach (var input in land.InitialInputs(indicator, hasController: true))
                            Command(input, j, "LandAsync");
                    }
                    else Command(action.Command, j, "script");
                }
                if (held) throw new NotSupportedException("未确认脚本结束时 SPACE 的释放状态。");
            }
            if (contact != NavContact.Ground)
                throw new NotSupportedException($"节点 {id} 离地状态尚未结束，缺少落地或抓墙接续 {foot}。");
            map.CheckGround(foot, foot);
            return legs.AsReadOnly();
        }

        private void Walk(Vector2 target)
        {
            if (XY(foot) == target) return;
            foreach (var leg in NavGround.Build(map, id, foot, target))
            {
                NavGround.Check(map, leg);
                legs.Add(leg);
                foot = leg.Points[^1];
            }
        }

        private void Launch(string mode, Vector2 target, Vector2 authored, bool toClimb)
        {
            // MoveNodeAsync starts forward input before its fly pulse (300 ms).
            // A verified long approach may extend the run to 540 ms. For jump
            // into climb, RunUpToClimb requires at least 100 ms at distance >6.
            bool fly = mode == "fly";
            float distance = Vector2.Distance(XY(foot), authored);
            if (!float.IsFinite(distance) || distance <= 2.6f || target == XY(foot))
                throw new NotSupportedException($"节点 {id} 缺少可确认的起跳行程。");
            heading = Vector2.Normalize(target - XY(foot));
            float run = fly ? distance > 15 ? .54f : .30f : toClimb && distance > 6 ? .10f : 0;
            if (run * Profile.HorizontalSpeed >= Vector2.Distance(XY(foot), target))
                throw new NotSupportedException($"节点 {id} 在助跑结束前越过诊断到达点。");
            if (run > 0) RunUp(run);
            for (int jumps = 0; jumps < 32; jumps++)
            {
                float launchSpeed = Math.Min(Profile.HorizontalSpeed,
                    Vector2.Distance(XY(foot), target) * Profile.Gravity / (2 * Profile.JumpSpeed));
                velocity = new(heading * launchSpeed, 0);
                Space(Press, fly ? "fly-pulse" : "jump-pulse", null);
                // JumpIfDue has a >=200ms latch. Fly has >=300ms and stops
                // issuing pulses after flight. A normal flat jump may never
                // have enough separation to open the wings.
                double tick = fly ? .30 : .20, elapsed = 0;
                for (int k = 0; contact == NavContact.Air && k < 64; k++)
                {
                    float left = Vector2.Distance(XY(foot), target);
                    // JumpApproach suppresses further pulses on the final
                    // 3.6 m of forward progress. Keep that last arc intact
                    // so a sloping landing is checked against its own sole.
                    bool finish = left <= launchSpeed * tick ||
                        !fly && Vector2.Distance(XY(foot), authored) <= launchSpeed * tick + 3.6;
                    double dt = finish ? left / launchSpeed : tick;
                    if (dt < 1e-5)
                        throw new NotSupportedException($"节点 {id} 到达时仍在腾空，不能直接落地。");
                    var destination = finish ? target : XY(foot) + XY(velocity) * (float)dt;
                    // A policy poll with insufficient clearance generates
                    // no wing event. If the foot will land before the next
                    // poll, keep the last descending arc and its stance
                    // together instead of resetting the body at the poll.
                    if (!finish && velocity.Z - Profile.Gravity * dt <= 0 &&
                        !map.CanOpenAt(new(destination, (float)(foot.Z + velocity.Z * dt -
                            .5 * Profile.Gravity * dt * dt)), Profile.OpeningClearance))
                    {
                        double look = Math.Min(left / launchSpeed, dt + tick);
                        var ahead = look < dt + tick ? target : XY(foot) + XY(velocity) * (float)look;
                        if (map.AirTouch(foot, ahead, look, velocity.Z, Profile.Gravity).HasValue)
                            (dt, destination) = (look, ahead);
                    }
                    elapsed += Advance(dt, destination, Profile.Gravity, NavMotion.Jump, "ballistic");
                    if (contact == NavContact.Climb)
                    {
                        LandOnLip(target);
                        if (contact != NavContact.Climb || !Slide(target, authored, fly, tick, ref elapsed)) return;
                        if (XY(foot) == target) return;
                        heading = Vector2.Normalize(target - XY(foot));
                        break;
                    }
                    if (contact == NavContact.Ground) break;
                    if (!finish && velocity.Z <= 0 && (fly || Vector2.Distance(XY(foot), authored) > 3.6f) &&
                        map.CanOpenAt(foot, Profile.OpeningClearance))
                    {
                        Space(Press, fly ? "fly-pulse" : "jump-pulse", null);
                        return;
                    }
                }
                if (contact != NavContact.Ground)
                    throw new NotSupportedException($"节点 {id} 未确认首次落地。");
                if (elapsed < tick)
                {
                    double release = (tick - elapsed) * Profile.HorizontalSpeed;
                    if (release >= Vector2.Distance(XY(foot), target)) return;
                    Walk(XY(foot) + heading * (float)release);
                }
                if (XY(foot) == target || Vector2.Distance(XY(foot), authored) <= (fly ? 2.6f : 3.6f)) return;
            }
            throw new NotSupportedException($"节点 {id} 超出可复核的连续跳跃次数。");
        }

        // A planted leading foot may finish a jump onto a low lip. The
        // preceding ballistic arc must already have stopped at the first
        // body contact. Only that same face can witness the transfer.
        private void LandOnLip(Vector2 target)
        {
            if (firstWall is not { } barrier || legs[^1].Air is not { Wall: { } face } previous ||
                legs[^1].Motion != NavMotion.Jump) return;
            try
            {
                var path = map.JumpStep(foot, target, velocity, face);
                map.CheckJumpStep(path, target, velocity, face);
                float speed = XY(velocity).Length();
                double travel = Vector2.Distance(XY(foot), XY(path[^1]));
                if (!(travel > 0 && speed > 0)) return;
                double seconds = travel / speed;
                legs[^1] = legs[^1] with { Air = previous with { Exit = NavContact.Air } };
                legs.Add(new(id, NavMotion.Step, path)
                {
                    DurationMs = (int)Math.Round(seconds * 1000),
                    Uncertainty = "按前脚触沿、后脚收步试算，角色踏沿能力及耗时未校准。",
                    Air = new(velocity, default, seconds, remaining, NavContact.Air, NavContact.Ground,
                        NavSpaceEffect.None, "jump-step") { Wall = face }
                });
                foot = path[^1];
                velocity = default;
                contact = NavContact.Ground;
                firstWall = null;
            }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException or NavCollisionException)
            {
                barrier.Data["NavAirStep"] = e.Message;
            }
        }

        private void GlideTo(Vector2 target)
        {
            var delta = target - XY(foot);
            if (delta == default) return;
            Vector2 forward = Vector2.Normalize(delta);
            double angle = heading == default ? 0 :
                Math.Acos(Math.Clamp((double)Vector2.Dot(heading, forward), -1, 1)) * 180 / Math.PI;
            if (angle > .25)
            {
                if (XY(velocity).Length() > .001f)
                    throw new NotSupportedException("尚未减速，无法在节点处直接改变滑翔方向。");
                Advance(angle / Profile.TurnRateDegrees, XY(foot), 0, NavMotion.Glide, "glide-turn");
                if (contact != NavContact.Glide) return;
            }
            heading = forward;
            // Remain on the original projection. Brake to zero at a script,
            // a waypoint turn or a landing input. While braking, keep sinking.
            double distance = delta.Length();
            double v = XY(velocity).Length();
            const double acceleration = 18;
            if (v * v / (2 * acceleration) > distance)
                throw new NotSupportedException($"节点 {id} 缺少滑翔减速距离。");
            double peak = Math.Min(Profile.GlideSpeed, Math.Sqrt(acceleration * distance + v * v / 2));
            double up = (peak - v) / acceleration;
            double down = peak / acceleration;
            double coast = Math.Max(0, (distance - (v + peak) * up / 2 - peak * down / 2) / peak);
            Ramp(up, v, peak, false);
            if (contact == NavContact.Glide && coast > 1e-6)
                Advance(coast, XY(foot) + forward * (float)(peak * coast), 0, NavMotion.Glide, "glide");
            Ramp(down, peak, 0, true);

            void Ramp(double duration, double start, double end, bool finish)
            {
                if (duration <= 0 || contact != NavContact.Glide) return;
                var dest = finish ? target : XY(foot) + forward * (float)(duration * (start + end) / 2);
                Advance(duration, dest, 0, NavMotion.Glide, "glide-speed", forward * (float)end);
            }
        }

        private void Marker(SeatCommand command, int? index, string trigger, NavContact before,
            NavSpaceEffect space, Vector3 previous)
        {
            legs.Add(new(id, NavMotion.Interact, [foot, foot])
            {
                ActionIndex = index, Command = command, Uncertainty = NavAirProfile.Uncalibrated,
                Air = new(previous, velocity, 0, remaining, before, contact, space, trigger)
            });
        }

        private void Space(SeatCommand key, string trigger, int? index)
        {
            var before = contact;
            var previous = velocity;
            var result = NavActions.Space(key, held, contact,
                contact == NavContact.Air && map.CanOpenAt(foot, Profile.OpeningClearance));
            held = result.Held;
            switch (result.Effect)
            {
                case NavSpaceEffect.Jump:
                    map.CheckGround(foot, foot);
                    contact = NavContact.Air;
                    velocity.Z = Profile.JumpSpeed;
                    break;
                case NavSpaceEffect.OpenWings:
                    if (remaining <= 0 || velocity.Z > 0)
                        throw new NotSupportedException($"节点 {id} 缺少可确认的开翼条件。");
                    contact = NavContact.Glide;
                    // Deployment arrests the fall. No positive vertical impulse
                    // or change in horizontal velocity is allowed here.
                    velocity.Z = -Profile.GlideSink;
                    break;
                case NavSpaceEffect.CloseWings:
                    contact = NavContact.Air;
                    break;
                case NavSpaceEffect.None: break;
                default: throw new NotSupportedException($"节点 {id} 无法确认空格动作的接触状态。");
            }
            Marker(key, index, trigger, before, result.Effect, previous);
        }

        private void Command(SeatCommand command, int index, string trigger)
        {
            if (command.Key == "SPACE")
            {
                Space(command, trigger, index);
                if (command.Name == "hold") Wait(command.A, index, trigger);
                return;
            }
            if (command.Name == "wait")
            {
                Marker(command, index, trigger, contact, NavSpaceEffect.None, velocity);
                Wait(command.A, index, trigger);
                return;
            }
            if (command is { Name: "mousehold", Key: "left", A: 65 } && trigger == "LandAsync")
            {
                Marker(command, index, trigger, contact, NavSpaceEffect.None, velocity);
                if (contact == NavContact.Ground) return;
                if (contact == NavContact.Air && XY(velocity) == default &&
                    !map.CanOpenAt(foot, Profile.OpeningClearance))
                {
                    // A grounded LandAsync delay may trigger a second ordinary
                    // jump. A mouse input near the floor proves no plunge.
                    // Keep only its unpowered ballistic landing as a diagnostic.
                    legs[^1] = legs[^1] with { Uncertainty = "近地左键的攻击响应未确认，按原跳跃惯性试算落地。" };
                    Advance(1, XY(foot), Profile.Gravity, NavMotion.Jump, trigger);
                    if (contact != NavContact.Ground)
                        throw new NotSupportedException("近地攻击输入后无法确认落地。");
                    return;
                }
                if (!map.CanOpenAt(foot, Profile.OpeningClearance) || XY(velocity).Length() > .001f)
                    throw new NotSupportedException($"节点 {id} 尚未确认下落攻击的高度或水平减速。");
                var before = velocity;
                velocity = -Vector3.UnitZ * Profile.PlungeSpeed;
                Advance(8, XY(foot), 0, NavMotion.Plunge, trigger, previous: before);
                if (contact != NavContact.Ground)
                    throw new NotSupportedException($"节点 {id} 下落攻击未触及可站立表面。");
                return;
            }
            throw new NotSupportedException($"节点 {id} 的空中动作 {command.Name} 尚不能验证。");
        }

        private void Wait(int milliseconds, int index, string trigger)
        {
            if (milliseconds is < 0 or > 60000) throw new InvalidDataException("空中等待时长无效。");
            double left = milliseconds / 1000d;
            while (left > 1e-8 && contact != NavContact.Ground)
            {
                double g = contact == NavContact.Glide || velocity.Z <= -Profile.MaxFallSpeed ? 0 : Profile.Gravity;
                double dt = g == 0 ? left : Math.Min(left, (velocity.Z + Profile.MaxFallSpeed) / g);
                var mode = contact == NavContact.Glide ? NavMotion.Glide :
                    velocity.Z > 0 ? NavMotion.Jump : NavMotion.Fall;
                left -= Advance(dt, XY(foot) + XY(velocity) * (float)dt, g, mode, trigger);
            }
            if (left > 1e-8)
            {
                int ms = (int)Math.Round(left * 1000);
                legs.Add(new(id, NavMotion.Wait, [foot, foot])
                {
                    DurationMs = ms, ActionIndex = index, Uncertainty = NavAirProfile.Uncalibrated,
                    Air = new(default, default, left, remaining, contact, contact, NavSpaceEffect.None, trigger)
                });
            }
        }

        private NavCollisionException? firstWall;
        private IReadOnlyList<NavLeg>? preparedGrip;
        private double Advance(double seconds, Vector2 target, double gravity, NavMotion motion,
            string trigger, Vector2? finalXY = null, Vector3? previous = null, Vector3? departure = null)
        {
            Vector3 final = new(finalXY ?? XY(velocity), (float)(velocity.Z - gravity * seconds));
            double rate = NavSurface.AirRate(velocity, final);
            var hit = map.AirTouch(foot, target, seconds, velocity.Z, gravity, rate);
            double dt = hit ?? seconds;
            double z = foot.Z + velocity.Z * dt - .5 * gravity * dt * dt;
            Vector3 end = hit.HasValue ? map.AirLanding(foot, target, NavSurface.AirDistance(dt / seconds, rate), z)
                : new(target, (float)z);
            Vector3 outgoing = hit.HasValue ? Vector3.Lerp(velocity, final, (float)(dt / seconds)) : final;
            rate = NavSurface.AirRate(velocity, outgoing);
            if (outgoing.Z < -Profile.MaxFallSpeed - .001)
                throw new NotSupportedException("未分段处理下落限速。");
            var exit = hit.HasValue ? NavContact.Ground : contact;
            try { map.CheckArc(foot, end, dt, gravity, rate, departure); }
            catch (NavCollisionException obstruction) when (motion is NavMotion.Jump or NavMotion.Glide &&
                trigger is "ballistic" or "glide" or "glide-speed")
            {
                Vector2 axis = XY(end) - XY(foot);
                double length = axis.Length();
                if (!(length > .015)) throw;
                double reach = Vector2.Dot(XY(obstruction.Hit.FootAtContact) - XY(foot),
                    Vector2.Normalize(axis));
                // A blocked run-up already ended one skin before the same
                // wall. Subtracting that skin again can erase the entire
                // jump prefix. Bisect the measured free interval in this
                // case. The shortened arc and grip still need full sweeps.
                bool atWall = legs.Count >= 2 && legs[^1].Air?.Space == NavSpaceEffect.Jump &&
                    legs[^2].Air is { Trigger: "runup-contact", Wall: { } runWall } &&
                    runWall == obstruction.Hit.Face;
                double distance = atWall && reach <= .015 ? reach / 2 : reach - .015;
                if (!(distance > 0 && distance < length)) throw;
                double scale = distance / length;
                double time = NavSurface.AirTime(scale, rate);
                dt *= time;
                end = new(XY(foot) + axis * (float)scale,
                    (float)(foot.Z + velocity.Z * dt - .5 * gravity * dt * dt));
                outgoing = Vector3.Lerp(velocity, outgoing, (float)time);
                rate = NavSurface.AirRate(velocity, outgoing);
                map.CheckArc(foot, end, dt, gravity, rate);
                firstWall = obstruction;
                obstruction.Data["NavAirMotion"] = $"{motion} ({trigger}) {foot} → {end}，末速度 {outgoing}";
                exit = NavContact.Climb;
            }
            if (motion == NavMotion.Glide && (remaining -= dt) < -1e-7)
                throw new NotSupportedException($"节点 {id} 滑翔体力不足。");
            map.CheckAirCoverage(foot, end, dt, gravity, rate);
            if (exit == NavContact.Ground) map.CheckGround(end, end);
            legs.Add(new(id, motion, NavSurface.AirSamples(foot, end, dt, gravity, rate))
            {
                DurationMs = (int)Math.Round(dt * 1000), Uncertainty = NavAirProfile.Uncalibrated,
                Air = new(previous ?? velocity, outgoing, dt, remaining, contact, exit, NavSpaceEffect.None, trigger)
                { Wall = exit == NavContact.Climb ? firstWall?.Hit.Face : null }
            });
            foot = end;
            contact = exit;
            velocity = exit == NavContact.Ground ? default : outgoing;
            return dt;
        }
    }
}
