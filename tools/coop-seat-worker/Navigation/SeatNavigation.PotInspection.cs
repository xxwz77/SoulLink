namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Official solo runs only. Program verifies the signed game's original route
    // bytes before enabling these fixed corridors and trial points.
    internal bool InspectBundledPots { get; set; }
    internal bool GuardedSolo { get; set; }
    internal Func<string, CancellationToken, Task>? ChangeSoloAvatar { get; set; }
    private bool GatherSolo => GuardedSolo && InspectBundledPots && Rendezvous == null &&
        ChangeSoloAvatar != null && Avatar == "尼可";

    private static IReadOnlyList<SeatCommand> SoloGatherCommands(SeatWaypoint node)
    {
        if (node.Strategy != null)
        {
            var lift = SeatRoute.Compile(node.Strategy, "万叶");
            return UsesPotLift("万叶", node, lift) ? lift : [];
        }
        return InspectionCommands(node.Commands);
    }

    private static IReadOnlyList<SeatCommand> InspectionCommands(IReadOnlyList<SeatCommand> commands, bool roleStrategy = false) =>
        commands.Where(command => command.Name == "wait" || !roleStrategy &&
            (command is { Name: "click", Key: "right" } ||
             command.Name is "keydown" or "keyup" or "keypress" or "hold" &&
             command.Key is "W" or "A" or "S" or "D" or "SPACE" or "SHIFT" or "CTRL")).ToArray();

    private static readonly WorldPoint WestAisle = new(2766.4,9409.0);
    private static readonly WorldPoint WestFace = new(2762.5, 9411.5);
    private static readonly WorldPoint WestApproach = new(2762.4, 9418.5);
    private static readonly WorldPoint RoofFlight = new(2685.0, 9453.3);
    private static readonly WorldPoint RoofDeck = new(2685.2, 9440.8);
    private static readonly WorldPoint GateGround = new(2708.5, 9486.4);
    private static readonly WorldPoint DoorFoot = new(2674.0, 9465.6);
    private static readonly WorldPoint DoorLanding = new(2667.9, 9459.5);
    private static readonly WorldPoint DoorCenter = new(2665.8, 9456.8);
    private static readonly WorldPoint EastStairEntry = new(2648.8, 9449.7);
    private static readonly WorldPoint EastStairTurn = new(2649.1, 9449.7);
    private static readonly WorldPoint RoofInside = new(2662.5, 9426.8);
    private static readonly WorldPoint IceLanding = new(2692.5, 9390.9);
    // 10.16: successful trajectories cross Y=9383 at X=3027..3028.
    // The pillar catches the old diagonal from X=3029.5.
    private static readonly WorldPoint SnowBypass = new(3027.35,9383.2);
    private static bool BeforePillar(WorldPoint here) => here.X > 3028.45 && here.Y > 9383.15;

    private static readonly WorldPoint RackRunUp = new(2693.7, 9325.65);
    private static readonly WorldPoint RackCrate = new(2689.1, 9325.55);
    private static readonly WorldPoint RackPlatform = new(2686.35, 9325.7);

    private static bool WestDescent(SeatWaypoint[] nodes) =>
        nodes.Length == 11 && nodes[0].Type == "teleport" && nodes[1].Point.DistanceTo(new(2792.19, 9459.08)) < .1 &&
        Transit(nodes[1]) && nodes[2] is { Type: "orientation", SyncPoint: "", Commands:
            [{ Name: "keydown", Key: "W" }, { Name: "wait", A: 620 }, { Name: "keyup", Key: "W" }, { Name: "wait" }] } &&
        nodes[3] is { Action: "", SyncPoint: "", Commands.Count: 0 } &&
        WestLedge(nodes[3], nodes[4]) && nodes[4].Mode == "walk";

    // This is the snow shelf behind the last pot. Keep lateral drift
    // and uncertain locations on the passive glide-down path.
    // Aim inside the observed glide window. Keep the independent landing
    // boundary below fixed even when the steering reference changes.
    private static readonly WorldPoint SnowGlideAim = new(3029,9386.2);
    private static readonly SoulRoute.Landing SnowLanding =
        new(new(3028.6,9385.2),2.3,new(3028.24,9377.12),8.5,9385.5,2400,1);
    private static bool SnowDropClear(WorldPoint point) => SnowLanding.Contains(point);

    internal bool ShelterOnFailure { get; private set; }
    internal bool InspectionAvatarChanged { get; private set; }

    private async Task CheckInspectionAvatarAsync()
    {
        if (!InspectBundledPots || !GuardedSolo || VerifyStrategyAvatar == null) return;
        if (await VerifyStrategyAvatar(Avatar, _ct) == Avatar) return;
        InspectionAvatarChanged = true;
        Shots?.Stage("avatar-changed");
        throw new NavigationFailure("出战角色变化，终止本轮并前往 99 神像");
    }

    private long? _lastSprintTap;
    private async Task HoldPacedAsync(SeatMovement movement, WorldPoint goal, string first,
        string? second, bool sprint)
    {
        sprint &= !movement.LimitSprint;
        if (!sprint || _routeMap?.HoldSprint(goal) == true)
        {
            movement.Hold(first,second,sprint);
            return;
        }
        long now = Environment.TickCount64;
        if (_lastSprintTap is long last && now-last < 1000)
        {
            movement.Hold(first,second,false);
            return;
        }
        _lastSprintTap = now;
        movement.Hold(first,second,true);
        try { await Task.Delay(85,_ct); }
        finally
        {
            if (_ct.IsCancellationRequested || !movement.Moving) movement.Stop();
            else movement.Hold(first,second,false);
        }
    }

    // An entire straight uses one heading. Only its entry and the separate
    // final approach may turn. A failed pass releases all movement first.
    private async Task RunStraightGroundAsync(SeatMovement movement, WorldPoint goal)
    {
        for (int attempt=0;attempt<3;++attempt)
        {
            movement.Stop();
            _bearing.Reset();
            Shots?.Stage("straight-align");
            var start = await ReadPositionAsync(true,checkpoint:true);
            if (start.Motion != SeatMotion.Normal || start.Forward is not double axis)
                throw new NavigationFailure("直道起点未站稳",stuck:true);
            if (start.Point.DistanceTo(goal) <= (goal == DoorFoot ? 3.6 : 6.2)) return;
            double turn = SeatVision.AngleDifference(TargetHeading(start.Point,goal),axis);
            if (Math.Abs(turn) > 32)
            {
                var key = DirectionKeys(turn);
                movement.Hold(key.First,key.Second,false);
                try { await Task.Delay(365,_ct); }
                finally { movement.Stop(); }
                await Task.Delay(95,_ct);
                start = await ReadPositionAsync(false,destination:goal);
                if (start.Motion != SeatMotion.Normal || start.Arrow is not double heading)
                    continue;
                axis = heading;
                await CenterAsync(axis);
            }
            var origin = start.Point;
            var bearing = TargetHeading(origin,goal);
            var trim = SeatVision.AngleDifference(bearing,axis);
            if (Math.Abs(trim) > 32) continue;
            // Middle-click can still be animating after the arrow has settled.
            // Establish the real W direction before declaring a locked straight.
            if (Math.Abs(trim) >= 3)
            {
                await Task.Delay(200,_ct);
                _game.Move((int)Math.Round(trim*10.2),0);
                await Task.Delay(170,_ct);
            }
            Shots?.Stage("straight-check");
            movement.Hold("W",null,false);
            await Task.Delay(325,_ct);
            var probe = await ReadPositionAsync(false,movement,goal);
            Shots?.Pose(probe.Point,probe.Arrow,probe.Point.DistanceTo(goal),movement.Keys);
            if (probe.Motion != SeatMotion.Normal || probe.Arrow is not double observed ||
                BrakeForHeading(probe.Arrow,bearing))
            {
                StopForHeading(movement);
                await Task.Delay(230,_ct);
                continue;
            }
            double residual = SeatVision.AngleDifference(TargetHeading(probe.Point,goal),observed);
            if (Math.Abs(residual)>6 && probe.Point.DistanceTo(goal)>10)
            {
                movement.Stop();
                Shots?.Stage("straight-entry");
                _game.Move((int)Math.Round(Math.Clamp(residual,-25,25)*9.2),0);
                await Task.Delay(160,_ct);
            }
            origin = probe.Point;
            bearing = TargetHeading(origin,goal);
            _bearing.Reset(bearing);
            var last = origin;
            var best = origin.DistanceTo(goal);
            long progress = Environment.TickCount64;
            var track = _routeMap?.ActiveSegment is { } active && active.End == goal
                ? active : new RouteSegment(origin,goal,1.6);
            var recovery = new GroundTrack(track);
            double endRadius = goal == GateGround ? 3.6 : goal == DoorFoot ? 3.3 : 6.2;
            var prediction = new MotionPrior(goal, endRadius, groundPace);
            bool aligned = false, carry = false;
            Shots?.Stage(goal == DoorFoot ? "main-road" : "straight-run");
            try
            {
                while (Environment.TickCount64-progress < 6000)
                {
                    _ct.ThrowIfCancellationRequested();
                    string? pace = aligned ? _routeMap?.Pace(goal,best) : null;
                    await HoldPacedAsync(movement,goal,"W",null,pace is "sprint" or "dash");
                    var sample = await ReadPositionAsync(false,movement,goal, prediction: prediction);
                    double left = sample.Point.DistanceTo(goal);
                    Shots?.Pose(sample.Point,sample.Arrow,left,movement.Keys);
                    // Emergency release takes priority over an arrival, a
                    // straight hold, a pace transition and a progress retry.
                    if (sample.Motion == SeatMotion.Normal && (BrakeForHeading(sample.Arrow,bearing) ||
                        track.Offset(sample.Point) > 4.5 || recovery.NeedsCorrection(sample.Point,Environment.TickCount64)))
                    {
                        await CorrectGroundAsync(recovery,movement);
                        break;
                    }
                    if (sample.Motion != SeatMotion.Normal) break;
                    if (left > endRadius && await BrakeAsync(prediction, sample, movement, goal, endRadius))
                        return; // The regular approach resumes on a new fix.
                    if (left <= endRadius)
                    {
                        if (goal == DoorFoot && movement.Moving && sample.Arrow is double roadAxis &&
                            CanAccelerate(roadAxis,bearing))
                        {
                            _bearing.Reset(roadAxis);
                            movement.Hold("W",null,false);
                            carry = true;
                        }
                        return;
                    }
                    if (!movement.Moving || sample.WaitMs > 0)
                    {
                        // A capture gap releases input. Require a fresh stable pair
                        // before resuming W, and never turn during this check.
                        movement.RecoverFromStall();
                        movement.Stop();
                        await Task.Delay(95,_ct);
                        var fresh = await ReadPositionAsync(false,destination:goal);
                        if (BrakeForHeading(fresh.Arrow,bearing) ||
                            track.Offset(fresh.Point) > 4.5)
                        {
                            StopForHeading(movement);
                            break;
                        }
                        if (fresh.Motion != SeatMotion.Normal || fresh.Point.DistanceTo(sample.Point)>1.5 ||
                            !CanAccelerate(fresh.Arrow,bearing) || fresh.Point.DistanceTo(goal) > best+1)
                            break;
                        last = fresh.Point;
                        if (last.DistanceTo(goal) < best-.5)
                        {
                            best = last.DistanceTo(goal);
                            progress = Environment.TickCount64;
                        }
                        aligned = false;
                        Shots?.Stage("straight-resume");
                        continue;
                    }
                    if (left > best+1.5) break;
                    if (left < best-.5) { best=left; progress=Environment.TickCount64; }
                    if (last.DistanceTo(sample.Point)<1.6) continue;
                    aligned = CanAccelerate(sample.Arrow,bearing) &&
                        CanAccelerate(TargetHeading(last,sample.Point),bearing);
                    last=sample.Point;
                }
            }
            finally
            {
                if (!carry)
                {
                    movement.Stop();
                    _bearing.Reset();
                }
            }
            Shots?.Stage("straight-abort");
            Overlay?.Log("直道中断，松键后重新定位");
            await Task.Delay(230,_ct);
        }
        throw new NavigationFailure("直道重新定位后仍受阻",stuck:true);
    }

    // Align once on verified ground. The straight itself is W only.
    // Landing, shot evidence and the final short approach still use the original target.
    private async Task StraightApproachAsync(SeatMovement movement, WorldPoint goal, bool stairs)
    {
        movement.Stop();
        _bearing.Reset();
        var start = await ReadPositionAsync(true, checkpoint: true);
        if (start.Motion != SeatMotion.Normal || start.Forward is not double initial)
            throw new NavigationFailure("直行起点不在地面");
        var origin = start.Point;
        var foot = stairs ? EastStairTurn : new WorldPoint(2787,9452);
        var track = new GroundTrack(new(foot, goal, 1.6));
        var prediction = new MotionPrior(goal, stairs ? 1.6 : 2.45, groundPace);
        if (origin.DistanceTo(foot) > (stairs ? 3.3 : 4))
        {
            origin = await CorrectGroundAsync(track, movement);
            if (origin.DistanceTo(goal) <= (stairs ? 1.6 : 2.45)) return;
            await FaceAsync(goal);
            initial = _bearing.Forward ?? TargetHeading(origin,goal);
        }
        double axis = initial;
        double straight = stairs ? 130 : TargetHeading(origin,goal);
        {
            // Align with a short movement, then let middle-click follow the
            // actual character direction. Large mouse deltas are unreliable.
            var turn = stairs ? DirectionKeys(SeatVision.AngleDifference(straight, initial)) :
                (First: "S", Second: (string?)null);
            Shots?.Stage(stairs ? "stair-align" : "west-back");
            movement.Hold(turn.Item1, turn.Item2, false);
            try
            {
                await Task.Delay(305, _ct);
                movement.Hold(turn.Item1, turn.Item2, false);
                await Task.Delay(120, _ct);
            }
            finally { movement.Stop(); }
            await Task.Delay(110, _ct);
            var back = await ReadPositionAsync(false, destination: goal);
            if (back.Motion != SeatMotion.Normal || back.Arrow is not double heading ||
                Math.Abs(SeatVision.AngleDifference(TargetHeading(back.Point, goal), heading)) > 60)
                throw new NavigationFailure(stairs ? "未对准楼梯" : "后退转身未对准坡道");
            await CenterAsync(heading);
            axis = heading;
            if (!stairs)
            {
                // Turn after S and middle-click, using the actual post-step origin.
                // The following descent uses W only.
                straight = TargetHeading(back.Point, goal);
                var trim = Math.Clamp(SeatVision.AngleDifference(straight,heading),-28,28);
                if (Math.Abs(trim) >= 4)
                {
                    await Task.Delay(200,_ct);
                    _game.Move((int)Math.Round(trim * 10.2),0);
                    await Task.Delay(170,_ct);
                    axis = heading + trim;
                }
            }
            else
            {
                var trim = SeatVision.AngleDifference(straight, heading);
                if (Math.Abs(trim) > 30) throw new NavigationFailure("楼梯入口受推挤，取消斜行");
                if (Math.Abs(trim) >= 5)
                {
                    await Task.Delay(200,_ct);
                    _game.Move((int)Math.Round(trim * 10.2), 0);
                    await Task.Delay(170, _ct);
                }
                axis = straight;
            }
            origin = back.Point;
        }
        _bearing.Reset(axis);
        Shots?.Stage(stairs ? "stair-straight" : "west-descent");
        int aligned = 0;
        long since = Environment.TickCount64;
        var last = origin;
        double best = origin.DistanceTo(goal);
        long progress = since;
        try
        {
            while (Environment.TickCount64 - since < 8500)
            {
                _ct.ThrowIfCancellationRequested();
                bool fast = _routeMap?.Pace(goal,best) is null or "sprint";
                await HoldPacedAsync(movement,goal,"W", null, fast && stairs && aligned >= 1 && best > 7 && last.X + last.Y <= 12100.1);
                var sample = await ReadPositionAsync(false, movement, goal, 1.25, prediction: prediction);
                var here = sample.Point;
                double distance = here.DistanceTo(goal);
                Shots?.Pose(here, sample.Arrow, distance, movement.Keys);
                bool outside = stairs ? here.Y < 9436.5 || here.Y > 9450.5 || Math.Abs(here.X + here.Y - 12099.0) > 4.5
                    : here.Y > 9466.5 || here.Y < 9449.5;
                if (sample.Motion == SeatMotion.Normal && (BrakeForHeading(sample.Arrow,straight) || outside ||
                    distance > best + 2.6 || Environment.TickCount64 - progress > 1600 ||
                    track.NeedsCorrection(here,Environment.TickCount64)))
                {
                    last = await CorrectGroundAsync(track,movement);
                    best = last.DistanceTo(goal);
                    if (best <= (stairs ? 1.6 : 2.45)) break;
                    await FaceAsync(goal);
                    straight = TargetHeading(last,goal);
                    aligned = 0;
                    progress = Environment.TickCount64;
                    continue;
                }
                if (sample.Motion == SeatMotion.Climbing || sample.Motion == SeatMotion.Flying)
                    throw new NavigationFailure("直行路段出现攀爬或飞行");
                if (await BrakeAsync(prediction, sample, movement, goal, stairs ? 1.6 : 2.45)) break;
                if (GuardedSolo && stairs && CurrentShield is { } shield &&
                    shield.Needed(Environment.TickCount64, 9000))
                {
                    const int id = 12;
                    if (SafeShieldSite(id, here))
                    {
                        await ShieldAsync(new SeatWaypoint(id, here, "path", "walk", "", "", 0, []), movement);
                        progress = Environment.TickCount64;
                    }
                }
                if (!stairs && distance <= 3.25 && here.X >= goal.X - 3.1) break;
                if (distance <= (stairs ? 1.6 : 2.45) || (stairs ? here.X >= 2661.6 || here.Y <= 9439.6 : here.X >= goal.X - 1.5)) break;
                if (distance < best - .45) { best = distance; progress = Environment.TickCount64; }
                if (last.DistanceTo(here) < 1.9 || sample.Arrow is not double actual) continue;
                var travel = TargetHeading(last, here);
                last = here;
                aligned = Math.Abs(SeatVision.AngleDifference(travel,actual)) <= 24 &&
                    Math.Abs(SeatVision.AngleDifference(straight,actual)) <= (stairs ? 7 : 10) ? aligned+1 : 0;
                _bearing.Reset(actual);
            }
        }
        finally { movement.Stop(); }
        await Task.Delay(140, _ct);
    }

    // Six map units ahead, projected onto the normal of x+y=12082.
    // A sudden change in the arrow can precede the measured displacement.
    private static bool RailCourseClear(WorldPoint last, WorldPoint here, double? arrow)
    {
        if (arrow is not double h || last.DistanceTo(here) < 1.3 ||
            Math.Abs(SeatVision.AngleDifference(h, TargetHeading(last, here))) > 26 ||
            Math.Abs(SeatVision.AngleDifference(h, 130)) > 30) return false;
        var ahead = (here.X + here.Y - 12082) / Math.Sqrt(2) +
            6 * Math.Sin((h - 135) * Math.PI / 180);
        // The inner snow path has no railing. Only the outer edge is
        // bounded by the fitted failure samples.
        return ahead <= 3.85;
    }

    private async Task RunThroughDoorAsync(SeatMovement movement)
    {
        if (_lastPosition is not WorldPoint start || start.DistanceTo(DoorFoot) > 3.8 ||
            _bearing.Forward is not double axis)
            throw new NavigationFailure("门前定位未确认");
        var goal = new WorldPoint(2665.95, 9440.75);
        long since = Environment.TickCount64;
        bool inside = false;
        double insideBearing = 90;
        var last = start;
        double direction = TargetHeading(start, DoorCenter);
        double trim = SeatVision.AngleDifference(direction, axis);
        var track = new GroundTrack(new(start, DoorCenter, 1.4));
        if (Math.Abs(trim) > 46)
        {
            movement.Stop();
            _bearing.Reset();
            await FaceAsync(DoorCenter);
            trim = 0;
        }
        if (Math.Abs(trim) > 4)
        {
            _game.Move((int)Math.Round(trim * 8.8), 0);
            await Task.Delay(170, _ct);
        }
        Overlay?.Log("直上台阶，进入平台内侧");
        Shots?.Stage("door-run");
        bool sprint = false;
        try
        {
            while (Environment.TickCount64 - since < 8500)
            {
                await HoldPacedAsync(movement,inside ? goal : DoorCenter,"W",null,sprint);
                var pose = await ReadPositionAsync(false, movement, goal, 1.5);
                var here = pose.Point;
                Shots?.Pose(here, pose.Arrow, here.DistanceTo(goal), movement.Keys);
                bool doorway = !inside && here.X is >= 2664.2 and <= 2667.4 && here.Y is >= 9455 and <= 9459.1;
                bool outside = here.X < 2663.5 || here.X > 2678 ||
                    here.Y > 9470 || here.Y < 9437 || here.Y < 9454 && here.X >= 2668;
                if (pose.Motion == SeatMotion.Normal && !doorway && (outside ||
                    BrakeForHeading(pose.Arrow,inside ? insideBearing : direction) ||
                    track.NeedsCorrection(here,Environment.TickCount64)))
                {
                    last = await CorrectGroundAsync(track,movement);
                    var aim = inside ? goal : DoorCenter;
                    if (last.DistanceTo(aim) > 1.3) await FaceAsync(aim);
                    if (inside) insideBearing = TargetHeading(last,aim);
                    else direction = TargetHeading(last,aim);
                    sprint = false;
                    continue;
                }
                if (pose.Motion != SeatMotion.Normal) throw new NavigationFailure("门口未确认稳定地面");
                if (inside && here.Y <= 9445) return;
                if (doorway)
                {
                    inside = true;
                    track = new GroundTrack(new(here,goal,1.4));
                    Overlay?.Log("已上平台，转向门内直道");
                    Shots?.Stage("door-inside");
                    var facing = pose.Arrow ?? axis;
                    var side = DirectionKeys(SeatVision.AngleDifference(90, facing));
                    movement.Hold(side.Item1, side.Item2, false);
                    await Task.Delay(275, _ct);
                    movement.Stop();
                    var turned = await ReadPositionAsync(false, destination: goal);
                    if (turned.Arrow is not double h || Math.Abs(SeatVision.AngleDifference(h,90)) > 28)
                        throw new NavigationFailure("未对准门内直道");
                    await CenterAsync(h);
                    insideBearing = TargetHeading(turned.Point,new(2665.8,9446.5));
                    var angle = SeatVision.AngleDifference(insideBearing,h);
                    if (Math.Abs(angle) > 3)
                    {
                        await Task.Delay(205,_ct);
                        _game.Move((int)Math.Round(angle*10.2),0);
                        await Task.Delay(155,_ct);
                    }
                    last = turned.Point;
                    sprint = CanAccelerate(h,insideBearing) && Math.Abs(angle)<=6;
                    continue;
                }
                if (here.DistanceTo(last) < 1.5 || pose.Arrow is not double arrow)
                {
                    sprint = false;
                    continue;
                }
                var course = TargetHeading(last, here);
                last = here;
                if (Math.Abs(SeatVision.AngleDifference(course, arrow)) > 28) { sprint = false; continue; }
                double desired = inside ? TargetHeading(here, goal) : TargetHeading(here, DoorCenter);
                double error = SeatVision.AngleDifference(desired, arrow);
                if (Math.Abs(error) > 45) throw new NavigationFailure("门前偏航");
                sprint = Math.Abs(error) <= 14 && (inside ? here.Y > 9448 : here.DistanceTo(DoorCenter) > 5);
                if (inside && GuardedSolo && CurrentShield is { } shield && shield.Needed(Environment.TickCount64, 9000))
                    await ShieldAsync(new SeatWaypoint(8, here, "path", "walk", "", "", 0, []), movement);
            }
            throw new NavigationFailure("门前冲刺受阻");
        }
        finally { movement.Stop(); _bearing.Reset(); }
    }

    // The nearest waypoint is on the rail itself. Steering back to it
    // halfway through the jump pulls the runner into the gap on the right.
    // The first moving sample predicts which side of the snow opening
    // the runner will reach. Keep the later displacement check independent.
    private static double RailEntryTrim(WorldPoint point, double heading)
    {
        double lateral = (point.X + point.Y - 12082) / Math.Sqrt(2);
        double ahead = lateral + 8 * Math.Sin((heading - 135) * Math.PI / 180);
        if (ahead is >= -3.06 and <= 2.08 && heading is >= 115 and <= 140) return 0;
        double aim = Math.Clamp(130 - lateral * 6, 119, 139);
        return Math.Clamp(SeatVision.AngleDifference(aim, heading), -26, 26);
    }

    private static bool InsideRailOpening(WorldPoint here, WorldPoint origin, double? arrow) =>
        here is { X: >= 2659 and < 2663.5, Y: >= 9413 and <= 9417.2 } &&
        here.X + here.Y < 12080 && arrow is >= 80 and <= 150 &&
        origin.DistanceTo(here) >= 1.3 &&
        Math.Abs(SeatVision.AngleDifference(TargetHeading(origin, here), arrow.Value)) <= 30;

    // Strategy windows own the movement keys. There is no callback into
    // Locate, the course follower or the overlay projection until the
    // caller reads the next fresh pose. Renew the existing input watchdog.
    private async Task HoldStraightAsync(SeatMovement movement, int ms, bool sprint = false)
    {
        while (ms > 0)
        {
            _ct.ThrowIfCancellationRequested();
            movement.Hold("W", null, sprint);
            int slice = Math.Min(ms,250);
            await Task.Delay(slice,_ct);
            ms -= slice;
        }
    }

    private async Task ClimbToLipAsync(SeatMovement movement, bool rack = false)
    {
        Overlay?.Log("已抓墙，持续向上");
        Shots?.Stage(rack ? "rack-climb" : "west-climb");
        long since = Environment.TickCount64, impulse = since;
        int normal = 0;
        try
        {
            while (Environment.TickCount64 - since < 11500)
            {
                await HoldStraightAsync(movement,normal == 0 ? 310 : 115);
                using var frame = GameVision.CaptureIfAvailable(_game,true);
                if (frame == null || !_vision.IsMain(frame)) break;
                var motion = _vision.Motion(frame);
                if (motion == SeatMotion.Flying) break;
                if (motion == SeatMotion.Normal)
                {
                    if (++normal == 2) break;
                    continue;
                }
                normal = 0;
                if (Environment.TickCount64 - impulse >= 680)
                {
                    _game.Press("SPACE");
                    impulse = Environment.TickCount64;
                }
            }
        }
        finally { movement.Stop(); }
        Overlay?.Log("重新定位，核对平台落脚点");
        Shots?.Stage(rack ? "rack-reacquire" : "west-reacquire");
        _bearing.Reset();
        _weatherMap?.Interrupt();
    }

    private async Task CrossIceRailAsync(SeatMovement movement)
    {
        var start = await ReadPositionAsync(true, checkpoint: true);
        if (start.Motion != SeatMotion.Normal || start.Forward is not double axis ||
            start.Point.DistanceTo(new(2661.33, 9421.52)) > 4)
            throw new NavigationFailure("越栏前站位未确认");
        var snow = new WorldPoint(2673, 9408.7);
        // Approach the open side of the crate first. Moving at 145–150°
        // from the pot leaves the character against the box, where turning
        // the camera has no measurable effect on the minimap triangle.
        var turn = DirectionKeys(SeatVision.AngleDifference(107, axis));
        Shots?.Stage("rail-align");
        movement.Hold(turn.Item1, turn.Item2, false);
        try { await Task.Delay(535, _ct); }
        finally { movement.Stop(); }
        await Task.Delay(110, _ct);
        var ready = await ReadPositionAsync(false, destination: snow);
        if (ready.Motion != SeatMotion.Normal || ready.Arrow is not double heading ||
            Math.Abs(SeatVision.AngleDifference(107, heading)) > 34 || ready.Point.Y > 9421.5 ||
            ready.Point.Y < 9416 || ready.Point.X + ready.Point.Y > 12083.5)
            throw new NavigationFailure("箱旁朝向未确认");
        Shots?.Pose(ready.Point, heading, ready.Point.DistanceTo(snow), "stop");
        await CenterAsync(heading);
        double aim = Math.Clamp(TargetHeading(ready.Point, snow), 125, 139);
        double trim = SeatVision.AngleDifference(aim, heading);
        if (Math.Abs(trim) >= 5)
        {
            _game.Move((int)Math.Round(trim * 10.1), 0);
            await Task.Delay(310, _ct);
        }
        _bearing.Reset(aim);
        Shots?.Stage("rail-straight");
        long since = Environment.TickCount64;
        bool jumped = false;
        int adjustments = 0;
        long adjustedAt = 0;
        var correctionOrigin = ready.Point;
        bool inside = false;
        double chord = 0;
        double forward = aim;
        var last = ready.Point;
        try
        {
            while (Environment.TickCount64 - since < 5900)
            {
                var keys = DirectionKeys(chord);
                movement.Hold(keys.First, keys.Second, false);
                var sample = await ReadPositionAsync(false, movement, snow, 2);
                var here = sample.Point;
                Shots?.Pose(here, sample.Arrow, here.DistanceTo(snow), movement.Keys);
                if (sample.Motion != SeatMotion.Normal || here.X < 2657 || here.Y > 9425 ||
                    here.X > 2678 || here.Y < 9404 || here.X + here.Y > 12085)
                    throw new NavigationFailure("冰坡越栏偏离，停止前进");
                if (here.Y <= 9412 && here.X >= 2669.5) return;
                if (!jumped && !inside && InsideRailOpening(here, ready.Point, sample.Arrow))
                {
                    // The approach is already past the end of the rail. Re-anchor
                    // on the open floor before steering toward the snow.
                    movement.Stop();
                    forward = sample.Arrow!.Value;
                    await CenterAsync(forward);
                    Shots?.Stage("snow-inside");
                    inside = true;
                    last = here;
                    chord = Math.Clamp(Math.Round(SeatVision.AngleDifference(TargetHeading(here, snow), forward) / 45) * 45, -45, 90);
                    continue;
                }
                if (inside)
                {
                    if (last.DistanceTo(here) < 2.5) continue;
                    forward = MeasuredAxis(last, here, sample.Arrow, chord, forward);
                    double delta = SeatVision.AngleDifference(TargetHeading(here, snow), forward);
                    chord = Math.Clamp(TravelDirection(delta, here.DistanceTo(snow), 2, chord), -45, 90);
                    last = here;
                    continue;
                }
                if (jumped) continue;
                if (sample.Arrow is double facing && here.Y >= 9416 && here.X < 2666 &&
                    here.DistanceTo(correctionOrigin) >= .55 && Environment.TickCount64 - adjustedAt >= 330)
                {
                    double correction = RailEntryTrim(here, facing);
                    if (Math.Abs(correction) >= 6)
                    {
                        if (adjustments >= 2) throw new NavigationFailure("越栏前朝向未收敛");
                        Shots?.Stage("rail-trim");
                        _game.Move((int)Math.Round(correction * 8.5), 0);
                        adjustments++;
                        correctionOrigin = here;
                        adjustedAt = Environment.TickCount64;
                        await Task.Delay(175, _ct);
                        continue;
                    }
                }
                if (here.DistanceTo(ready.Point) < 1.35 || here.DistanceTo(correctionOrigin) < .55) continue;
                if (adjustments > 0 && (sample.Arrow is not double checkedHeading ||
                    Math.Abs(RailEntryTrim(here, checkedHeading)) >= 6))
                {
                    if (here.Y < 9416 || here.X >= 2666) throw new NavigationFailure("纠偏后未对准雪坡");
                    continue;
                }
                // A trim invalidates the old displacement baseline. Require
                // fresh travel before comparing the arrow or starting a jump.
                if (adjustments > 0 && correctionOrigin.DistanceTo(here) < 1.3) continue;
                if (!RailCourseClear(correctionOrigin, here, sample.Arrow))
                    throw new NavigationFailure("越栏前小地图箭头与雪坡通道不符");
                if (here.X >= 2663 && here.Y <= 9419.6)
                {
                    movement.Hold("W", null, true);
                    await Task.Delay(115, _ct);
                    Shots?.Stage("ice-rail-hop");
                    _game.Press("SPACE");
                    jumped = true;
                    Overlay?.Log("越栏，保持直行");
                    await HoldStraightAsync(movement,535);
                    Shots?.Stage("rail-reacquire");
                    continue;
                }
            }
            throw new NavigationFailure("冰坡越栏受阻");
        }
        finally { movement.Stop(); _bearing.Reset(); }
    }

    private static double RoofEntryHeading(WorldPoint start) =>
        Math.Clamp(TargetHeading(start, new(2681.5, 9440.65)), 16, 40);

    private enum RoofStep { Ground, Contact, Up, Lip, Landed, Rejoin, Blocked, Unsafe }

    private sealed class RoofProgress(RouteSegment line)
    {
        private readonly LineReturnWatch returnWatch = new();
        private double best = double.PositiveInfinity;
        private long lastProgress;
        private long? attached, normalSince;

        public RoofStep Observe(WorldPoint here, SeatMotion motion, long now)
        {
            var foot = line.Project(here);
            double remaining = foot.DistanceTo(line.End);
            if (motion == SeatMotion.Flying || here.DistanceTo(foot) > 4.5 ||
                here.X > 2688 || here.Y > 9446 || here.X < 2660 || here.Y < 9423)
                return RoofStep.Unsafe;
            if (motion == SeatMotion.Climbing)
            {
                normalSince = null;
                returnWatch.Reset();
                if (attached == null) { attached = now; return RoofStep.Contact; }
                return now-attached.Value >= 9000 ? RoofStep.Blocked : RoofStep.Up;
            }
            if (attached != null)
            {
                // One missing climb icon is common on the overhang.
                normalSince ??= now;
                if (now-normalSince.Value < 250) return RoofStep.Lip;
                attached = normalSince = null;
                best = remaining;
                lastProgress = now;
                return RoofStep.Landed;
            }
            if (remaining < best-.5) { best = remaining; lastProgress = now; }
            if (returnWatch.Expired(line,here,now)) return RoofStep.Rejoin;
            return now-lastProgress >= 6000 ? RoofStep.Blocked : RoofStep.Ground;
        }
    }

    // Cross the joint head-on. A lateral key on the lip can turn into a
    // sideways climb, and a point directly below the roof has the same XY.
    private async Task CrossSecondRoofAsync(SeatMovement movement)
    {
        movement.Stop();
        _bearing.Reset();
        var start = await ReadPositionAsync(true, checkpoint: true);
        if (start.Motion != SeatMotion.Normal || start.Forward is not double axis ||
            start.Point.DistanceTo(RoofDeck) > 4.5)
            throw new NavigationFailure("首段屋面未站稳");
        if (_routeMap?.ActiveSegment is not { } line || line.End != RoofInside)
            throw new NavigationFailure("屋脊导航线未确认");
        var target = RoofEntryHeading(start.Point);
        var turn = SeatVision.AngleDifference(target, axis);
        if (Math.Abs(turn) > 105) throw new NavigationFailure("第二段屋脊方向异常");
        if (Math.Abs(turn) > 45 && start.Point.X > 2683.1)
        {
            // A large mouse turn on the first roof can be applied over
            // several frames. Face along the ridge before pressing W.
            var keys = DirectionKeys(turn);
            Shots?.Stage("roof-face");
            movement.Hold(keys.Item1, keys.Item2, false);
            try { await Task.Delay(310, _ct); }
            finally { movement.Stop(); }
            await Task.Delay(110, _ct);
            // A single blurred arrow on the lip is not a stable turn.
            _bearing.Reset();
            var facing = await ReadPositionAsync(true, destination: RoofInside, checkpoint: true);
            if (facing.Arrow is not double h || facing.Motion != SeatMotion.Normal ||
                facing.Point.DistanceTo(start.Point) > 3.1)
                throw new NavigationFailure("屋脊方向未能确认");
            target = RoofEntryHeading(facing.Point);
            turn = SeatVision.AngleDifference(target,h);
            if (Math.Abs(turn) > 32) throw new NavigationFailure("屋脊对准异常");
            // The checkpoint above has already recentered on the verified arrow.
        }
        if (Math.Abs(turn) >= 5)
        {
            _game.Move((int)Math.Round(turn * 10.1), 0);
            await Task.Delay(330, _ct);
        }
        _bearing.Reset(target);
        Shots?.Stage("roof-forward");
        long since = Environment.TickCount64, lastTrim = since, lastClimbJump = since;
        var progress = new RoofProgress(line);
        bool jumped = false;
        int retries = 0;
        try
        {
            while (Environment.TickCount64 - since < 26000)
            {
                movement.Hold("W", null, false);
                var sample = await ReadPositionAsync(false, movement, RoofInside, 2.4);
                var here = sample.Point;
                var distance = here.DistanceTo(RoofInside);
                Shots?.Pose(here, sample.Arrow, distance, movement.Keys);
                long now = Environment.TickCount64;
                var step = progress.Observe(here,sample.Motion,now);
                if (step == RoofStep.Unsafe)
                {
                    StopForHeading(movement);
                    throw new NavigationFailure("屋脊离开安全范围，停止前进");
                }
                if (step == RoofStep.Blocked)
                    throw new NavigationFailure(sample.Motion == SeatMotion.Climbing
                        ? "屋脊持续攀爬 9 秒仍未翻越" : "屋面沿线 6 秒未前进",stuck:true);
                if (step is RoofStep.Contact or RoofStep.Up)
                {
                    if (step == RoofStep.Contact)
                    {
                        await CenterAsync(sample.Arrow ?? target);
                        Shots?.Stage("roof-up");
                        Overlay?.Log("已抓墙，持续向上");
                        jumped = true;
                    }
                    movement.Hold("W", null, false);
                    if (step == RoofStep.Contact || now-lastClimbJump >= 1050)
                    {
                        _ct.ThrowIfCancellationRequested();
                        _game.Press("SPACE");
                        lastClimbJump = Environment.TickCount64;
                    }
                    continue;
                }
                if (step == RoofStep.Lip) continue;
                if (step == RoofStep.Landed)
                {
                    Shots?.Stage("roof-landed");
                    _bearing.Reset();
                    _weatherMap?.Interrupt();
                    lastTrim = now;
                    continue;
                }
                // Release before another hop or steering command. A climbing
                // triangle belongs to the wall, so only compare on stable ground.
                double course = !jumped && here.X > 2682.3 ? RoofEntryHeading(here) :
                    TargetHeading(line.Start,line.End);
                bool brake = now-lastTrim > 400 && distance > 3.8 && BrakeForHeading(sample.Arrow,course);
                if (brake || step == RoofStep.Rejoin)
                {
                    if (brake) StopForHeading(movement);
                    else
                    {
                        movement.Stop();
                        _game.ReleaseAll();
                        _bearing.Reset();
                    }
                    if (++retries > 2) throw new NavigationFailure("屋面两次重试后未回到导航线",stuck:true);
                    Shots?.Stage($"roof-line-retry-{retries}");
                    if (!brake) Overlay?.Log("偏离导航线 5 秒，重新定位");
                    var fresh = await ReadPositionAsync(true,checkpoint:true);
                    if (fresh.Motion != SeatMotion.Normal || fresh.Forward is not double axisNow ||
                        line.Offset(fresh.Point) > 4.5)
                        throw new NavigationFailure("屋面重试站位未确认",stuck:true);
                    double aimBack = !jumped && fresh.Point.X > 2682.3 ? RoofEntryHeading(fresh.Point) :
                        TargetHeading(fresh.Point,line.Ahead(fresh.Point,6));
                    await TurnAsync(SeatVision.AngleDifference(aimBack,axisNow),opening:true);
                    progress = new RoofProgress(line);
                    lastTrim = Environment.TickCount64;
                    continue;
                }
                if (distance <= 2.7) return;
                if (!jumped && here.X <= 2682.3 && here.X >= 2678)
                {
                    // The outside edge is just below the ridge. The far goal
                    // alone cannot distinguish it from the safe takeoff line.
                    if (here.Y < 9440.5 + (here.X - 2681.5) * .65 - 1.05)
                        throw new NavigationFailure("屋脊起跳线偏外，停止越边");
                    Shots?.Stage("roof-hop");
                    _game.Press("SPACE");
                    jumped = true;
                    Overlay?.Log("越过屋脊，保持直行");
                    await HoldStraightAsync(movement,560);
                    Shots?.Stage("roof-reacquire");
                    continue;
                }
                if (sample.Arrow is double direction && now - lastTrim > 400 && distance > 3.8)
                {
                    if (jumped && line.Offset(here) <= line.Tolerance &&
                        !BrakeForHeading(direction,TargetHeading(line.Start,line.End))) continue;
                    double aim = !jumped && here.X > 2682.3 ? RoofEntryHeading(here) :
                        TargetHeading(here,line.Ahead(here,7));
                    double error = SeatVision.AngleDifference(aim, direction);
                    if (Math.Abs(error) > 10 && Math.Abs(error) < 88)
                    {
                        _game.Move((int)Math.Round(Math.Clamp(error, -35, 35) * 8.5), 0);
                        lastTrim = now;
                    }
                }
            }
            throw new NavigationFailure("屋脊直行超时");
        }
        finally { movement.Stop(); _bearing.Reset(); }
    }

    private async Task AlignBrokenWallAsync(SeatMovement movement)
    {
        movement.Stop();
        _bearing.Reset();
        var edge = new WorldPoint(2664.83, 9456.67);
        var start = await ReadPositionAsync(true, checkpoint: true);
        if (start.Motion != SeatMotion.Normal || start.Forward is not double axis ||
            start.Point.DistanceTo(edge) > 2)
            throw new NavigationFailure("断墙起点未确认");
        // E can turn the character back towards the pursuers. Face the
        // opening on the platform, then align the camera behind the actor.
        var turn = DirectionKeys(SeatVision.AngleDifference(180, axis));
        Shots?.Stage("roof-align");
        movement.Hold(turn.Item1, turn.Item2, false);
        try { await Task.Delay(320, _ct); }
        finally { movement.Stop(); }
        await Task.Delay(140, _ct);
        var ready = await ReadPositionAsync(false, destination: RoofFlight);
        if (ready.Motion != SeatMotion.Normal || ready.Point.X > 2668 ||
            ready.Point.DistanceTo(edge) > 3.4 || ready.Arrow is not double heading ||
            Math.Abs(SeatVision.AngleDifference(180, heading)) > 27)
            throw new NavigationFailure("断墙起飞方向偏离，停止起跳");
        await CenterAsync(heading);
        Shots?.Stage("roof-centered");
        Shots?.Pose(ready.Point, heading, ready.Point.DistanceTo(RoofFlight), movement.Keys);
        var trim = SeatVision.AngleDifference(175, heading);
        if (Math.Abs(trim) > 5)
        {
            _game.Move((int)Math.Round(trim * 8.8), 0);
            await Task.Delay(270, _ct);
            _bearing.Reset(175);
        }
    }

    private static void ApplyInspectionGuides(SeatWaypoint[] nodes)
    {
        if (nodes.Length == 11 && nodes[8].Point == WestRail &&
            nodes[9] is { Id: 10, Type: "target", SyncPoint: "fight_3" } &&
            nodes[9].Point.DistanceTo(new(2765.60, 9403.01)) < .1)
        {
            nodes[9] = nodes[9] with { Mode = "walk" };
            if (nodes[7].Point == WestRunUp && Transit(nodes[7]) && Transit(nodes[8]))
            {
                nodes[7] = nodes[7] with { Point = WestApproach };
                nodes[8] = nodes[8] with { Point = WestFace };
            }
            // End the scripted step early enough for the existing two-frame landing check.
            if (WestLedge(nodes[3], nodes[4]) && nodes[2].Commands is
                [{ Name: "keydown", Key: "W" }, { Name: "wait", A: 620 }, { Name: "keyup", Key: "W" }, { Name: "wait", A: 1000 }])
                nodes[2] = nodes[2] with { Commands = [.. nodes[2].Commands.Take(3), new("wait", A: 220)] };
        }

        if (nodes.Length != 35 || !IsIceGate(nodes[4], nodes[5])) return;
        if (nodes[6] is { Id: 7 } && Transit(nodes[6]) && nodes[6].Point == new WorldPoint(2666.6,9454.2) &&
            nodes[7].Point.DistanceTo(new(2665.95,9440.75)) < .1)
            nodes[6] = nodes[6] with { Point = DoorCenter };
        if (nodes[9] is { Id: 10, Action: "" } && Transit(nodes[9]) &&
            nodes[9].Point.DistanceTo(new(2648.26, 9458.00)) < .1 &&
            nodes[10] is { Id: 11, Action: "" } && Transit(nodes[10]) &&
            nodes[10].Point == new WorldPoint(2649.2, 9440.04))
        {
            nodes[9] = nodes[9] with { Point = EastStairEntry, Mode = "walk" };
            nodes[10] = nodes[10] with { Point = EastStairTurn };
        }
        if (nodes[15].Point == new WorldPoint(2682.7, 9452.2) && Transit(nodes[15]) &&
            nodes[16].Point == new WorldPoint(2682.5, 9440.7) && Transit(nodes[16]) &&
            nodes[15].Mode == "fly" && nodes[16].Mode == "fly")
        {
            nodes[15] = nodes[15] with { Point = RoofFlight };
            nodes[16] = nodes[16] with { Point = RoofDeck };
        }
        if (nodes[17] is { Id: 18, Action: "" } && Transit(nodes[17]) &&
            nodes[17].Point.DistanceTo(new(2663.73, 9425.98)) < .1)
            nodes[17] = nodes[17] with { Point = RoofInside, Mode = "walk" };
        if (nodes[20].Point == IceBend && nodes[21] is { Id: 22, Mode: "jump", Action: "" } &&
            Transit(nodes[21]) && nodes[21].Point.DistanceTo(new(2694.03, 9388.98)) < .1)
            nodes[21] = nodes[21] with { Point = IceLanding };
        if (nodes[27] is { Id: 28, Action: "" } && Transit(nodes[27]) &&
            nodes[27].Point == new WorldPoint(2692.3, 9324.6) &&
            nodes[28] is { Id: 29, Mode: "jump", Action: "" } && Transit(nodes[28]) &&
            nodes[28].Point == RackTop)
        {
            nodes[27] = nodes[27] with { Point = RackRunUp };
            nodes[28] = nodes[28] with { Point = RackPlatform };
        }
    }

    // Steer through the surveyed ice corridor on the inside before leaving
    // the narrow shelf. The final jump still happens only inside its run-up.
    private static readonly PotLane InspectionIceLane = new(22, IceBend, IceLanding, true, 2.1, .8,
        [(0, 2684.0), (1.3, 2685.4), (2.7, 2687.0), (4.3, 2689.25), (6.5, 2692.5)]);

    // Beyond the inside of the railing, continue to the pot. Do not
    // turn the runner back toward the takeoff point on the outer lip.
    private static bool InsideIcePlatform(WorldPoint p) =>
        p is { X: >= 2691 and <= 2696.7, Y: >= 9384.8 and <= 9388.9 };

    private static WorldPoint InspectionIceAim(WorldPoint here)
    {
        if (here.X >= 2689.5 && here.Y <= 9392.3) return new(2693.4, 9388.1);
        double outerLimit = 2687.4 + Math.Max(0, 9396.3 - here.Y);
        return here.X >= outerLimit - .3 ? new(here.X - .85, here.Y - 1.8) :
            InspectionIceLane.Aim(here, out _);
    }

    private static bool InspectionJumpAligned(WorldPoint here, WorldPoint goal, double? arrow) =>
        arrow is double bearing && Math.Abs(SeatVision.AngleDifference(TargetHeading(here, goal), bearing)) <= 27;

    // On the crate the wall-side gap shares the shelf's X coordinate.
    // Aim inside the board, not straight ahead along the wall.
    private static readonly WorldPoint RackInner = new(2686.35, 9324.85);
    // Y decreases towards the right board. Check the approach against the
    // usable front edge, not the bearing back to the middle of the crate.
    private const double RackBoardEdge = 9324.30;
    private const double RackFront = 2690.20;
    private enum RackEntry { Approach, Jump, Realign, Stop }

    private static RackEntry PlanRackEntry(WorldPoint here, double? arrow)
    {
        if (here.X > 2692.4) return RackEntry.Approach;
        if (here.X < 2689.7) return RackEntry.Stop;
        if (arrow is double heading && !BrakeForHeading(heading,0) &&
            here.Y is >= RackBoardEdge and <= 9327.5)
        {
            double atLip = here.Y - Math.Max(0,here.X-RackFront)*Math.Tan(heading*Math.PI/180);
            if (atLip is >= RackBoardEdge and <= 9327.0)
            {
                // Shorten the jump on the outer strip beside the ice.
                if (here.Y < 9325.1 && here.X > 2691.9) return RackEntry.Approach;
                return RackEntry.Jump;
            }
        }
        return here.X < 2690.8 ? RackEntry.Stop : RackEntry.Realign;
    }

    private static bool RackJumpDue(WorldPoint here, WorldPoint goal, double? arrow) =>
        goal == RackCrate ? PlanRackEntry(here,arrow) == RackEntry.Jump :
        here.X - goal.X is >= .6 and <= 3.4 &&
        here.Y is >= RackBoardEdge and <= 9326.95 &&
        (here.Y > 9326.25
            ? arrow is >= 10 and <= 52 && InspectionJumpAligned(here, RackInner, arrow)
            : InspectionJumpAligned(here, here.Y < 9324.85 ? RackInner : goal, arrow));

    // A crate-stage success must cross the front of each shelf. In particular
    // the stalled first-floor position cannot satisfy the second stage.
    private static bool RackStageArrived(WorldPoint here, WorldPoint goal, double distance, bool jumped) =>
        jumped && (goal == RackCrate
            ? here.X is >= 2688.9 and <= RackFront && here.Y is >= RackBoardEdge and <= 9326.95
            : RackSafe(here));

    // The left seam runs along Y=9326.5. Once over the front lip,
    // accept the interior instead of correcting back toward that seam.
    private static bool RackSafe(WorldPoint point) =>
        point is { X: >= 2683.2 and <= 2686.95, Y: >= 9323.4 and <= 9325.95 };
    private static readonly WorldPoint RackSafeCenter = new(2685.0, 9324.6);

    // At this rack a planar minimap match also occurs on snow under the
    // boards. Test both ground patches to avoid counting the character.
    internal static bool SnowUnderRack(OpenCvSharp.Mat frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return false;
        bool Snow(int start)
        {
            int count = 0, samples = 0;
            for (int y = 751; y < 942; y += 4)
            for (int x = start; x < start + 235; x += 4)
            {
                var pixel = frame.At<OpenCvSharp.Vec3b>(y,x);
                if (pixel.Item0 > 138 && pixel.Item1 > 108 && pixel.Item0 - pixel.Item2 > 20) count++;
                samples++;
            }
            return count > samples * .19;
        }
        return Snow(610) && Snow(1075);
    }

    // Looking into the hall (+Y), larger X is the open left side.
    private static bool InsideRackDoor(WorldPoint p) =>
        p is { X: >= 2679.5 and <= 2683.5, Y: >= 9328.45 and <= 9333.5 };

    private async Task JumpRackDoorAsync(SeatMovement movement)
    {
        movement.Stop();
        _bearing.Reset();
        var start = await ReadPositionAsync(true, checkpoint:true);
        if (start.Motion != SeatMotion.Normal || start.Forward is not double axis ||
            start.Point is not { X: >= 2681.1 and <= 2684.8, Y: >= 9323.1 and <= 9326.9 })
            throw new NavigationFailure("木架门前站位未确认，取消越门",stuck:true);

        // Align on the boards. Never use lateral steering while crossing the gap.
        double heading = Math.Clamp(270 + SeatVision.AngleDifference(
            TargetHeading(start.Point,RackAisle),270),270,295);
        double turn = SeatVision.AngleDifference(heading,axis);
        Overlay?.Log("对准门中偏右，跳到石地");
        Shots?.Stage("rack-door-align");
        Shots?.Pose(start.Point, start.Arrow,start.Point.DistanceTo(RackAisle),"stop");
        if (Math.Abs(turn)>4)
        {
            _game.Move((int)Math.Round(turn * 10.1),0);
            await Task.Delay(315,_ct);
        }
        _bearing.Reset(heading);
        try
        {
            Shots?.Stage("rack-door-jump");
            await HoldStraightAsync(movement,135);
            _ct.ThrowIfCancellationRequested();
            _game.Press("SPACE");
            await HoldStraightAsync(movement,715);
        }
        finally { movement.Stop(); _bearing.Reset(); }
        Shots?.Stage("rack-door-land");
        WorldPoint? last = null;
        for (int tick=0; tick<8; ++tick)
        {
            await Task.Delay(135,_ct);
            var after = await ReadPositionAsync(destination:RackAisle);
            Shots?.Pose(after.Point,after.Arrow,after.Point.DistanceTo(RackAisle),"stop");
            if (after.Motion != SeatMotion.Normal || !InsideRackDoor(after.Point))
            {
                last=null;
                continue;
            }
            if (last is WorldPoint prior && after.Point.DistanceTo(prior)<1.1) return;
            last=after.Point;
        }
        throw new NavigationFailure("门内落脚点未确认，停止冲刺",stuck:true);
    }

    private async Task VerifyRackSurfaceAsync()
    {
        Shots?.Stage("rack-surface");
        await Task.Delay(210, _ct);
        for (int i = 0; i < 2; ++i)
        {
            _ct.ThrowIfCancellationRequested();
            if (i > 0) await Task.Delay(145, _ct);
            using var frame = GameVision.CaptureIfAvailable(_game, true);
            if (frame == null) throw new NavigationFailure("木架落点画面不可用，未确认上架");
            if (!SnowUnderRack(frame)) return;
        }
        throw new NavigationFailure("木架下方连续出现积雪，未确认上架，停止绕行");
    }
}
