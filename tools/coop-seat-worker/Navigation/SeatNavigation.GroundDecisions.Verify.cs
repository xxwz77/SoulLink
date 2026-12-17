namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyFollowingCamera()
    {
        var reference = new ArrowReference();
        reference.Reset(0);
        reference.ObserveCamera(new(10,0), 0, 1, 0, 300);
        if (reference.CanFollow(310)) throw new InvalidDataException("单帧视角不能接管转向。");
        reference.ObserveCamera(new(9,0), 0, 1, 0, 440);
        if (!reference.CanFollow(445) || reference.CanFollow(800) ||
            reference.Plan(24, now:450, routeTrim:true) == 0 || reference.CanFollow(700))
            throw new InvalidDataException("镜头转向未经时效或反馈复核。");
        reference.ObserveCamera(new(8,0), 24, 1, 0, 600);
        reference.ObserveCamera(new(7,0), 24, 1, 0, 740);
        if (!reference.CanFollow(745)) throw new InvalidDataException("实际镜头回执未被采纳。");
        for (int goal = -180; goal <= 180; goal++)
        {
            double camera = 0;
            double? held = null;
            for (int i = 0; i < 9; i++)
            {
                var (key, turn) = RouteCourse.FollowCamera(goal, camera, held);
                if (Math.Abs(turn) > 24 || Math.Abs(SeatVision.AngleDifference(goal,camera+key)) > 36.01 ||
                    Math.Abs(SeatVision.AngleDifference(goal,camera+key+turn)) > 36.01)
                    throw new InvalidDataException("转向时按键偏离路线。");
                camera += turn;
                held = key;
            }
            if (held != 0 || Math.Abs(SeatVision.AngleDifference(goal,camera)) > 6)
                throw new InvalidDataException("长段未转为正向移动。");
        }
    }

    private static void VerifyGroundDecisions()
    {
        static void Check(bool ok, string detail)
        {
            if (!ok) throw new InvalidDataException("地面导航回归失败 · " + detail);
        }
        var action = new SeatWaypoint(9, new(0,0), "target", "dash", "combat_script", "fight_3", 0,
            [new("attack", A:20)]) { Strategy = "actor" };
        var wait = action with { Id = 10, SyncPoint = "fight_4", Strategy = null, Commands = [new("wait", A:500)] };
        var plain = action with { SyncPoint = "", Action = "", Strategy = null, Commands = [] };
        var line = new RouteSegment(new(10,0), new(0,0), 1.6);
        Check(WaitAtSamePoint(action, wait) && !WaitAtSamePoint(action,wait with { EditorLayer = "other" }) &&
            !WaitAtSamePoint(action,wait with { Commands = [new("keydown","W")] }) &&
            !WaitAtSamePoint(action,wait with { Point = new(.01,0) }), "同坐标只等待");
        Check(AllowTapLanding(action, wait, line) && AllowTapLanding(plain, null, line) &&
            !AllowTapLanding(action, null, line) && !AllowTapLanding(plain, wait with { Mode = "jump" }, line)
            && !AllowTapLanding(plain with { SyncPoint = "meeting" }, null, line), "目标分类");
        static Pose Rest(double x) => new(new(x,0), 0, SeatMotion.Normal, 0);
        var hold = new GroundTarget(new(new(0,0), new(0,0), 1.6), waitOnly:true);
        Check(hold.Observe(Rest(.93), 100, 120, 50) == GroundTarget.State.Waiting &&
            hold.Observe(Rest(.92), 245, 260, 50) == GroundTarget.State.Waiting &&
            hold.Observe(Rest(.93), 410, 430, 50) == GroundTarget.State.Arrived &&
            hold.Position(new(1.5,0)) == GroundTarget.State.Short, "09 第10点等待前复核");
        foreach (bool allow in new[] { false, true })
        {
            var stop = new GroundTarget(line, allow);
            Check(stop.Position(new(-.1,0)) == GroundTarget.State.Past, "禁止无依据越线");
            Check(stop.Tap(new(.81,0),0) != null, "最后一步");
            Check(stop.Observe(Rest(-.1),100,110,50) == GroundTarget.State.Waiting &&
                stop.Observe(Rest(-.1),100,120,50) == GroundTarget.State.Waiting &&
                stop.Observe(Rest(-.1),130,450,50) == GroundTarget.State.Waiting &&
                stop.Observe(Rest(-.1),500,520,450) == GroundTarget.State.Waiting, "重复及延迟帧");
            Check(stop.Observe(Rest(-.1),650,675,450) == (allow ? GroundTarget.State.Waiting : GroundTarget.State.Past),
                "单侧限制");
            if (allow) Check(stop.Observe(Rest(-.1),805,825,450) == GroundTarget.State.Arrived &&
                stop.Position(new(-.3,0)) == GroundTarget.State.Past &&
                stop.Position(new(-.1,.81)) == GroundTarget.State.Past, "停稳及误差边界");
        }
        var path = plain with { Type = "path" };
        var turn = path with { Point = new(20,0) };
        var course = new RouteCourse(line, successor: new(default, turn.Point,1.6));
        var straight = new RouteCourse(line, successor: new(default,new(-15,0),1.6));
        var exit = turn with { Point = new(-15,0) };
        Check(course.StopAhead(path, turn) && straight.StopAhead(path,exit with { Mode = "fly" }) &&
            straight.StopAhead(action with { Type = "path" },exit) && !straight.StopAhead(path,exit),
            "折返与动作提前减速");
        Check(course.TryCorrection(new(6,1),45) && !course.TryCorrection(new(6,.97),45) &&
            !course.TryCorrection(new(6,1),180) && course.TryCorrection(new(4,1),45), "受阻方向局部记忆");
        VerifyFollowingCamera();
        Console.WriteLine("Ground decisions: repeated wait, action barriers, fresh landing and camera feedback passed.");
    }
}
