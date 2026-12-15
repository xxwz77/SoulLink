namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyDynamicBraking()
    {
        VerifyRouteHorizon();
        VerifyTravelInterrupt();
        static Pose Fix(double x) => new(new(x,0), 0, SeatMotion.Normal, 0);
        double lastLead = 0;
        int trials = 0, overshoots = 0;
        foreach (int speed in new[] { 3, 6, 10, 14, 24, 36, 48, 72 })
        {
            var model = new MotionPrior(new(0,0), 2.6);
            for (int i = 0; i <= 6; i++)
                model.Observe(Fix(100 - speed * i * .15), 150*i, "W");
            if (Math.Abs(model.Speed-speed) > .01 || model.Lead(900) <= lastLead ||
                model.Lead(970) <= model.Lead(900) ||
                PlanApproach(model, 900, 7, 2.6, 0, true).Release != (speed >= 36) ||
                PlanApproach(model, 900, 7, 2.6, 32, true).Release ||
                PlanApproach(model, 900, 2.8, 2.6, 0, false).PulseMs is < 24 or > 175)
                throw new InvalidDataException($"动态提前量异常 {speed}");
            lastLead = model.Lead(900);
            // Vary the phase within a frame. Compare actual stopping position
            // with the far edge of the arrival circle, before any corrective taps.
            foreach (int dt in new[] { 80, 150, 250 })
            foreach (int latency in new[] { 20, 80 })
            for (int phase = 0; phase < 10; phase++)
            {
                var prior = new MotionPrior(new(0,0), 2.6);
                double step = speed * dt / 1000d;
                double x = 100 + step * phase / 10;
                for (int i = 0; i < 600; i++, x -= step)
                {
                    prior.Observe(Fix(x), i*dt, "W");
                    if (!PlanApproach(prior, i*dt+latency, Math.Abs(x), 2.6, 0, true).Release && x > 0) continue;
                    if (x - speed * (.09 + latency / 1000d) < -2.6) overshoots++;
                    trials++;
                    break;
                }
            }
        }
        Console.WriteLine($"Constant-speed simulated first releases: {trials}, overshoots: {overshoots}.");
        if (trials != 480 || overshoots != 0) throw new InvalidDataException("恒速刹车异常。");
        // Deliberately start with an unknown, much longer coast. Compare
        // identical phases before and after four valid stops, without taps.
        int[] missed = [0, 0];
        foreach (int speed in new[] { 14, 24, 36, 48, 72 })
        for (int phase = 0; phase < 20; phase++)
        for (int learned = 0; learned <= 1; learned++)
        {
            var pace = new PaceMemory();
            for (int i = 0; i < learned*4; i++)
                pace.LearnStop(speed, speed * .30, .06, .55);
            var model = new MotionPrior(new(0,0), 2.6, pace);
            double x = 100 + speed * .15 * phase / 20;
            for (int i = 0; x > 0; i++, x -= speed * .15)
            {
                model.Observe(Fix(x), i*150, "W");
                if (PlanApproach(model, i*150+60, x, 2.6, 0, true).Release) break;
            }
            if (x - speed * .30 < -2.6) missed[learned]++;
        }
        Console.WriteLine($"Simulated long coast, past far edge at first release: cold {missed[0]}/100, after learning {missed[1]}/100.");
        if (missed[0] <= missed[1]) throw new InvalidDataException("未适应较长的松键滑行。");
        var surge = new MotionPrior(new(0,0), 2.6);
        surge.Observe(Fix(100), 0, "W");
        surge.Observe(Fix(98.2), 300, "W");
        surge.Observe(Fix(92.8), 450, "W");
        if (surge.Speed != 0 || surge.ApproachSpeed(450) < 35)
            throw new InvalidDataException("突加速必须预留刹车距离并等待确认。");
        surge.Observe(Fix(87.4), 600, "W");
        if (Math.Abs(surge.Speed-36) > .01) throw new InvalidDataException("未跟上速度变化。");
        surge.Observe(Fix(91), 750, "W");
        if (surge.ApproachSpeed(750) != 0) throw new InvalidDataException("反向漂移参与测速。");
        var crossing = new MotionPrior(new(10,0), 3);
        crossing.Observe(Fix(15), 0, "W");
        crossing.Observe(Fix(5), 150, "W");
        if (!crossing.CrossedGoal) throw new InvalidDataException("高速直线经过普通路径点未识别。");
        crossing.Observe(Fix(4), 250, "W");
        if (crossing.CrossedGoal) throw new InvalidDataException("上一帧的经过证据未清除。");
        var memory = new PaceMemory();
        memory.LearnStop(36, 7.2, .04, .5);
        if (memory.CoastSeconds <= .09 || new PaceMemory().CoastSeconds != .09)
            throw new InvalidDataException("松键滑行学习或隔离失败。");
        var stop = new StopObservation(new(20,0),0);
        if (stop.Stable(new(18,0),120) || stop.Stable(new(16,0),240) ||
            stop.Stable(new(16,0),340) || !stop.Stable(new(16,0),440))
            throw new InvalidDataException("滑行停稳判定异常。");
        var a = new SeatWaypoint(1, new(20,0), "path", "dash", "", "", 0, []);
        var b = a with { Id = 2, Point = new(10,0) };
        var c = a with { Id = 3, Point = new(0,0) };
        if (PreviewDistance([a,b,c],0) != 20 || PreviewDistance([a,b with { SyncPoint = "wait" },c],0) != 10 ||
            PreviewDistance([a,b,c with { Point = new(10,10) }],0) != 10 ||
            PreviewDistance([a,b with { Mode = "fly" },c],0) != 0)
            throw new InvalidDataException("提前量跨越同步点、拐角或移动模式变化。");
    }

    private static void VerifyRouteHorizon()
    {
        var a = new SeatWaypoint(1, new(-25,0), "path", "dash", "", "", 0, []);
        var b = a with { Id = 2, Point = new(0,0) };
        var c = a with { Id = 3, Point = new(10,4) };
        var d = c with { Id = 4, Point = new(10,12) };
        var route = RouteHorizon.Read([a,b,c,d], 1)!;
        var speed = new MotionPrior(b.Point, 3);
        for (int i = 0; i < 5; ++i)
            speed.Observe(new Pose(new(-31 + 6 * i,0), 180, SeatMotion.Normal, 180), 150*i, "W");

        if (!route.AllowsCarry || route.StopCredit <= 0 || !route.SlowForBend(7, 3, speed, 600) ||
            route.SlowForBend(40, 3, speed, 600) || route.Aim(new(-6,0),3,speed,600) is not WorldPoint goal ||
            goal.X <= 0 || goal.Y <= 0 || goal.DistanceTo(b.Point) > 3 ||
            route.Aim(new(-6,4),3,speed,600) != null)
            throw new InvalidDataException("跨节点前视超出到点范围或未提前识别弯道。");
        var sharp = RouteHorizon.Read([a,b,c with { Point = new(0,10) }],1)!;
        if (sharp.AllowsCarry || sharp.StopCredit != 0 || sharp.Aim(new(-6,0),3,speed,600) != null ||
            RouteHorizon.Read([a,b with { Action = "combat_script" },c],1) != null ||
            RouteHorizon.Read([a,b with { SyncPoint = "wait" },c],1) != null ||
            RouteHorizon.Read([a,b,c with { Mode = "fly" }],1) != null ||
            RouteHorizon.Read([a,b,c with { SyncPoint = "wait" },d],1)!.StopCredit != b.Point.DistanceTo(c.Point))
            throw new InvalidDataException("前视越过急弯、动作、联机等待或动作模式切换。");
    }

    private static void VerifyTravelInterrupt()
    {
        byte[] active = Enumerable.Range(0, 144).Select(i => (byte)((i & 1) == 0 ? 225 : 25)).ToArray();
        byte[] inactive = active.Select(p => (byte)(250 - p)).ToArray();
        var json = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            soullink_travel_interrupt = new
            {
                action = "switch", slot = 3, x = 1780, y = 940, width = 12, height = 12,
                active_gray = Convert.ToBase64String(active), inactive_gray = Convert.ToBase64String(inactive)
            }
        });
        var profile = TravelInterruptProfile.Read(json)!;
        var tracker = new TravelInterruptSession(profile);
        if (profile.Key != "3" || profile.Observe(active) != true || profile.Observe(inactive) != false ||
            profile.Observe(new byte[144]) != null || tracker.Observe(true) || tracker.Observe(null) ||
            tracker.Observe(true) || !tracker.Observe(true))
            throw new InvalidDataException("赶路技能状态必须由两帧明确证据确认。");

        tracker.MarkSent();
        if (tracker.Observe(true) || tracker.Observe(true) || tracker.MayTry ||
            tracker.Observe(false) || tracker.MayTry || tracker.Observe(null) || tracker.MayTry ||
            tracker.Observe(false) || tracker.Observe(false) || !tracker.ConfirmedInactive || !tracker.MayTry)
            throw new InvalidDataException("赶路打断不能在同一激活期间反复发按键。");

        byte[] Route(string action) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            info = json,
            positions = new[]
            {
                new { id = 1, type = "teleport", move_mode = "walk", x = 10, y = 5, action = "", action_params = "" },
                new { id = 2, type = "target", move_mode = "run", x = 11, y = 7, action,
                    action_params = action == "combat_script" ? "j" : "" }
            }
        });
        if (SeatRoute.ReadFileRoute(Route(""), "", out _)[0].TravelInterrupt?.Key != "3")
            throw new InvalidDataException("公式化授权未从用户指定路线装载。");
        try { SeatRoute.ReadFileRoute(Route("combat_script"), "", out _); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("切换角色会改变后续简易策略的角色绑定。");
    }
}
