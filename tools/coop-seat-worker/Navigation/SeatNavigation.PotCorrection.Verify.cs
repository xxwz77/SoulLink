namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyPotCorrection(SeatWaypoint[] route)
    {
        var start = route[1].Point;
        var orientation = route[2];
        if (orientation is not { Id: 3, Type: "orientation" } || !MovesCamera(orientation.Commands) ||
            PotRejoin(orientation, null, start, start) != PotCorrection.Resume ||
            PotRejoin(orientation, null, null, start) != PotCorrection.Replay ||
            PotRejoin(orientation, null, start, new(start.X + 2, start.Y)) != PotCorrection.Replay ||
            PotRejoin(orientation, null, start, orientation.Point) != PotCorrection.Replay)
            throw new InvalidDataException("07 线第 3 节点重试前必须仍在已核实的起步点。");

        var leg = new RouteSegment(new(30, 0), default, 1.6);
        var course = new RouteCourse(leg);
        var target = route[4] with { Point = default };
        if (PotRejoin(target, course, start, new(16, .8)) != PotCorrection.Resume ||
            PotRejoin(target, course, start, new(16, 4)) != PotCorrection.Rejoin ||
            PotRejoin(target, course, start, new(16, -4)) != PotCorrection.Rejoin ||
            PotRejoin(target, course, start, new(16, 9)) != PotCorrection.Replay ||
            PotRejoin(target, course, start, new(-.1, 0)) != PotCorrection.Replay ||
            PotRejoin(target, course, start, new(double.NaN, 0)) != PotCorrection.Replay ||
            PotRejoin(target, new RouteCourse(leg, true), start, new(17, 1)) != PotCorrection.Replay ||
            CanCorrectPotLeg(route[3], course) || CanCorrectPotLeg(target with { Mode = "fly" }, course) ||
            IsRecoverablePotMotion(new TimeoutException()) || IsRecoverablePotMotion(new OperationCanceledException()) ||
            IsRecoverablePotMotion(new NavigationFailure("当前原神 UID 与本轮派单账号不符")) ||
            !IsRecoverablePotMotion(new NavigationFailure("移动无进展", stuck: true)))
            throw new InvalidDataException("罐子纠偏不得越过目标、跨段或重试无关异常。");
#if SOLO_MAP_REPLAY
        VerifyPotRetryAsync(start, orientation).GetAwaiter().GetResult();
#endif
    }

#if SOLO_MAP_REPLAY
    private static async Task VerifyNearbyStopAsync()
    {
        // A3 samples before and after a stop line. Only the simulated response
        // to the short key press is synthetic. No route identifier enters control.
        await Replay(new(2470.21, 9279.65), new(2475.85, 9286.73), new(2476.913, 9287.996), "path", 1);
        await Replay(new(3026.48, 9383.23), new(3028.24, 9377.12), new(3028.302, 9377.094), "target", 0);
        await Replay(new(10,0), default, new(-8,0), "target", 1);
        await Replay(new(10,0), default, new(-1.1,0), "target", 3);
        await VerifyPivotAsync();
        await VerifyReleaseAsync();
        var counts = new PrecisionAttempts();
        if (counts.Confirm(true, 1.15, 101) || counts.Confirm(true, 1.15, 101) ||
            counts.Confirm(false, 1.15, 110) || counts.Confirm(true, 1.05, 121) || !counts.Confirm(true, 1, 131))
            throw new InvalidDataException("目标点未按三次独立靠近计数。");
        var segment = new RouteCourse(new RouteSegment(new(10,0), default, 1.6));
        var transit = new SeatWaypoint(1, default, "path", "walk", "", "", 0, []);
        var next = transit with { Id = 2, Point = new(-15,0) };
        if (!segment.CanContinueFrom(transit, next, new(-8,0)) ||
            segment.CanContinueFrom(transit with { Type = "target" }, next, new(-8,0)) ||
            segment.CanContinueFrom(transit, next with { Mode = "fly" }, new(-8,0)) ||
            !segment.CanContinueFrom(transit, next, new(-5,0)) ||
            !segment.CanContinueFrom(transit, next with { Point = new(0,15) }, new(-5,0)) ||
            segment.CanContinueFrom(transit, next, new(-7,5)))
            throw new InvalidDataException("错误跨过执行边界。");
        Console.WriteLine("Local stop recovery: measured overshoot and stationary arrival passed.");

        static async Task Replay(WorldPoint from, WorldPoint goal, WorldPoint observed, string type, int expected)
        {
            var node = new SeatWaypoint(1, goal, type, type == "path" ? "dash" : "walk",
                "combat_script", "", 0, []);
            var course = new RouteCourse(new RouteSegment(from, goal, 1.6));
            if (!CanReturnLocally(node, course, observed) ||
                CanReturnLocally(node, course, new(goal.X + 9, goal.Y)) ||
                CanReturnLocally(node with { Mode = "fly" }, course, observed))
                throw new InvalidDataException("回归距离或动作边界错误。");
            var keys = new List<string>();
            var game = SoloCheck.GroundReplay(keys);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var nav = new SeatNavigation(AppContext.BaseDirectory, game, stop.Token)
                { _lastPosition = from, _confirmedMapLayer = "MapBack_07" };
            using var movement = new SeatMovement(game);
            int entered = 0, pulses = 0, settled = 0, samples = 0;
            nav.Diagnostic = code =>
            {
                if (code.StartsWith("pot-local-step-")) pulses++;
                if (code == (expected == 3 ? "pot-local-three" : "pot-local-settled")) settled++;
            };
            nav._replayFix = () =>
            {
                samples++;
                nav._lastMeasuredLayer = nav._confirmedMapLayer;
                nav._bearing.Reset(0);
                return new(pulses == 0 || expected == 3 ? observed : goal, 0, SeatMotion.Normal, 0);
            };
            await nav.RunPotMotionAsync(node, movement, course, null, () =>
            {
                entered++;
                throw new NavigationFailure("越过停止线") { RetryMotion = true };
            });
            if (entered != 1 || pulses != expected || settled != 1 || samples < 4 ||
                movement.Moving || (keys.Count == 0) != (expected == 0))
                throw new InvalidDataException("近端纠偏没有按复测结果停稳，或重新执行了整段。");
        }
    }

    private static async Task VerifyReleaseAsync()
    {
        var keys = new List<string>();
        var game = SoloCheck.GroundReplay(keys);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var nav = new SeatNavigation(AppContext.BaseDirectory, game, stop.Token)
            { _confirmedMapLayer = "City_6104", _lastMeasuredLayer = "City_6104" };
        using var movement = new SeatMovement(game);
        var track = new GroundTrack(new(new(25, 0), default, 1.6), true, true);
        var pose = new Pose(new(21, 2.7), 0, SeatMotion.Normal, 0);
        if (track.CanRelease(pose with { Motion = SeatMotion.Flying }) ||
            track.CanRelease(pose with { Point = new(2, 0) }) ||
            new GroundTrack(track.Segment, true).CanRelease(pose))
            throw new InvalidDataException("不能在空中、到点或未授权路段跳跃。");
        var interrupted = new BlockedSteps();
        for (int i = 0; i < 8; i++)
            if (interrupted.Observe(default, default, 0) || interrupted.Observe(default, new(.4,0), 150))
                throw new InvalidDataException("转镜头或被推开时误触发脱困。");
        var events = new List<string>();
        nav.Diagnostic = events.Add;
        nav._replayFix = () => keys.Contains("tap-SPACE") ? pose with { Point = new(19,0) } : pose;
        var result = await nav.CorrectGroundAsync(track, movement);
        if (result != new WorldPoint(19,0) || movement.Moving || keys.Count(x => x == "tap-SPACE") != 1 ||
            !events.Contains("route-release-jump") || events.Contains("route-release-side"))
            throw new InvalidDataException("连续短按卡住后应原地跳跃脱困并复核，不回传。");
        nav._replayFix = () => pose;
        if (!await nav.ReleaseGroundContactAsync(track, movement, pose) || !events.Contains("route-release-side") ||
            await nav.ReleaseGroundContactAsync(track, movement, pose) || movement.Moving)
            throw new InvalidDataException("脱困重复起跳、未尝试侧绕或超出本段预算。");
        var review = new RouteSurfaceReview(
            [0,0,8, 10,0,8, 0,10,8, 1, 0,0,2, 10,0,2, 0,10,2, 1, 0,0,2.4f, 10,0,2.4f, 0,10,2.4f, -1],
            [new(1, [new(0,0,2),new(8,0,2)], "Ground"),new(2,[new(0,0,8),new(8,0,8)], "Ground")]);
        if (review.GroundZ(1, new(3,1), SeatMotion.Normal) != 2 ||
            review.GroundZ(2, new(3,1), SeatMotion.Normal) != 8 ||
            review.GroundZ(1, new(3,1), SeatMotion.Climbing) != null ||
            review.GroundZ(3, new(3,1), SeatMotion.Normal) != null)
            throw new InvalidDataException("同一平面坐标串层或误取展示模型。");
        Console.WriteLine("Stall release: measured jump, bounded side step, layered surface review passed.");
    }

    private static async Task VerifyPivotAsync()
    {
        var from = new WorldPoint(2662.512,9341.337);
        var to = new WorldPoint(2666.12,9339.06);
        var node = new SeatWaypoint(1, to, "path", "walk", "", "", 0, []);
        var course = new RouteCourse(new RouteSegment(from, to, 1.6));
        var lost = new NavigationFailure("未确认镜头") { RetryMotion = true, CameraUnconfirmed = true };
        var recovery = new PotRouteRecovery { Checkpoint = 1 };
        if (recovery.CanRestart(lost, true, false, default))
            throw new InvalidDataException("原地转向不得触发回传。");
        var keys = new List<string>();
        var game = SoloCheck.GroundReplay(keys);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var nav = new SeatNavigation(AppContext.BaseDirectory, game, stop.Token)
            { _lastPosition = from, _confirmedMapLayer = "City_6104" };
        using var movement = new SeatMovement(game);
        int calls = 0, pivots = 0;
        nav.Diagnostic = code => { if (code == "camera-pivot") pivots++; };
        nav._replayFix = () =>
        {
            nav._lastMeasuredLayer = nav._confirmedMapLayer;
            return pivots == 0 ? new(from, null, SeatMotion.Normal, 275) :
                new(ProjectMotion(from, 140, .45), null, SeatMotion.Normal, 140);
        };
        await nav.RunPotMotionAsync(node, movement, course, null, () =>
        {
            if (calls++ == 0) throw lost;
            return Task.CompletedTask;
        });
        if (calls != 2 || pivots != 1 || movement.Moving || keys.Count < 6 ||
            keys[^2] != "+middle" || keys[^1] != "-middle" || nav._bearing.Forward != 140)
            throw new InvalidDataException("缺少路线方向短按或松键后的中键回正。");
    }

    private static async Task VerifyPotRetryAsync(WorldPoint start, SeatWaypoint orientation)
    {
        var keys = new List<string>();
        var game = SoloCheck.GroundReplay(keys);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var nav = new SeatNavigation(AppContext.BaseDirectory, game, stop.Token) { _lastPosition = start };
        using var movement = new SeatMovement(game);
        int attempts = 0, samples = 0;
        double axis = TargetHeading(start, orientation.Point);
        nav._replayFix = () => new(start, axis, ++samples == 1 ? SeatMotion.Flying : SeatMotion.Normal, axis);
        Task Face()
        {
            if (++attempts == 1)
            {
                movement.Hold("W", null, false);
                throw new NavigationFailure("大角度转向后未能确认镜头方向，已停止后续动作") { RetryMotion = true };
            }
            if (movement.Moving || samples < 3) throw new InvalidDataException("朝向重试未等待地面稳定。");
            return nav.FaceAsync(orientation.Point, scripted: true);
        }
        await nav.RunPotMotionAsync(orientation, movement, null, null, Face);
        if (attempts != 2 || !keys.SequenceEqual(["+W", "-W"]))
            throw new InvalidDataException("07 转向恢复应松键且不得代执行冲刺脚本。");

        attempts = 0;
        nav.Rendezvous = _ => throw new InvalidDataException("纠偏重复触发同步。");
        var failed = new NavigationFailure("位置不稳定") { RetryMotion = true };
        try
        {
            await nav.RunPotMotionAsync(orientation, movement, null, null, () => { attempts++; throw failed; });
            throw new InvalidDataException("耗尽重试后丢失真实异常。");
        }
        catch (NavigationFailure ex) when (ex == failed && attempts == 4) { }

        attempts = 0;
        nav.PotRestartProgress = _ => stop.Cancel();
        try
        {
            await nav.RunPotMotionAsync(orientation, movement, null, null, () => { attempts++; throw failed; });
            throw new InvalidDataException("取消后仍然重试。");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && attempts == 1 && !movement.Moving) { }
    }
#endif
}
