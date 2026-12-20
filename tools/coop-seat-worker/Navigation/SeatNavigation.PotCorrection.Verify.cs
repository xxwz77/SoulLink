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
