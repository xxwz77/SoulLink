namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyGroundAdvance(RouteSegment gate)
    {
        var path = new SeatWaypoint(2, gate.End, "path", "walk", "", "", 0, []);
        var target = path with { Id = 3, Point = new(-20, -5), Type = "target" };
        var line = new RouteCourse(gate);
        var prior = new MotionPrior(gate.End, 1.35);
        var first = new Pose(new(2, 0), 0, SeatMotion.Normal, 10);
        var second = first with { Point = new(-3, -.5) };
        prior.Observe(first, 0, "W");
        prior.Observe(second, 250, "W");
        if (prior.GroundStepStart is not WorldPoint start || start != first.Point ||
            !line.OnNextLeg(path, target, start, second.Point, 10) ||
            line.OnNextLeg(path, target with { Curve = new(new(1, 2), new(2, 1), []) }, start, second.Point, 10) ||
            !line.OnNextLeg(path, target, second.Point, new(-5, -1), 10) ||
            line.OnNextLeg(path, target, start, new(-3, 2), 10) ||
            line.OnNextLeg(path, target, start, new(-.4, -1.5), 10) ||
            line.OnNextLeg(path, target, new(-5, -1), second.Point, 10) ||
            line.OnNextLeg(path, target, start, second.Point, 140) ||
            line.OnNextLeg(path, target with { Point = new(30, 0) }, start, second.Point, 10) ||
            line.OnNextLeg(path, target with { Point = new(-2, 0) }, start, second.Point, 10) ||
            line.OnNextLeg(path, target with { Mode = "climb" }, start, second.Point, 10) ||
            line.OnNextLeg(path, target with { Type = "teleport" }, start, second.Point, 10) ||
            new RouteCourse(gate, true).OnNextLeg(path, target, start, second.Point, 10))
            throw new InvalidDataException("普通途经点的航段切换判定错误。");
        foreach (var keep in new[] { path with { Type = "target" }, path with { Action = "combat_script" },
                     path with { SyncPoint = "wait" }, path with { Commands = [new("wait")] },
                     path with { Mode = "fly" }, path with { Strategy = "wait(1)" }, path with { RouteLog = "log" } })
            if (line.OnNextLeg(keep, target, start, second.Point, 10))
                throw new InvalidDataException("跳过了必须执行的节点。");
        prior.Observe(second with { Point = new(-5, -1) }, 800, "W");
        if (prior.GroundStepStart != null) throw new InvalidDataException("复用了失效的地面位移。");
        Console.WriteLine("Ground advance: bend, adjacent leg, drift, reversal, gaps and required waypoints passed.");
    }

    private static void VerifyForwardTracking()
    {
        var start = new SeatWaypoint(1, new(30, 0), "path", "run", "", "", 0, []);
        var middle = start with { Id = 2, Point = default };
        var end = start with { Id = 3, Type = "target", Point = new(-30, 0) };
        var anchors = new Dictionary<int, SeatTeleportPoint>();
        var arcIn = new CurveHandles(new(-10, 6), new(10, 0), []);
        var arcOut = new CurveHandles(new(-10, 0), new(10, -6), []);
        var back = end with { Type = "path", Point = new(25, .3) };
        bool Reversal(SeatWaypoint gate, SeatWaypoint exit, double hit = .2, double stop = -1.7, double arrow = 5) =>
            new NavigationMap([start, gate, exit], anchors).Controller(1)!
                .ReversalContact(new(3.8, .1), new(hit, 0), new(stop, -.1), arrow);
        if (!Reversal(middle, back) || Reversal(middle, back, hit: 1.5) ||
            Reversal(middle, back, stop: -2.3) || Reversal(middle, back, arrow: 180) ||
            Reversal(middle, end) || Reversal(middle, back with { Mode = "walk" }) ||
            Reversal(middle with { Action = "combat_script" }, back) ||
            Reversal(middle with { Type = "target" }, back) ||
            Reversal(middle with { SyncPoint = "wait" }, back))
            throw new InvalidDataException("折返点未保留实测接触、停稳或动作边界。");
        var coast = new RouteCourse.StoppedStep(new(3, 0), new(-3, 0), 100);
        var confirmed = new Pose(new(-3.1, 0), 0, SeatMotion.Normal, 0);
        if (!coast.Matches(confirmed, 280) || coast.Matches(confirmed, 100) || coast.Matches(confirmed, 1100) ||
            coast.Matches(confirmed with { Point = new(-5, 0) }, 280) ||
            coast.Matches(confirmed with { Motion = SeatMotion.Flying }, 280))
            throw new InvalidDataException("重新定位或刹车后使用了未经静止复核的跨点位移。");
        int crossings = 0;
        foreach (var entry in new CurveHandles?[] { null, arcIn })
        foreach (var exit in new CurveHandles?[] { null, arcOut })
        foreach (int side in new[] { -1, 1 })
        foreach (var keys in new[] { "W", "WA", "A", "SA", "S", "SD", "D", "WD" })
        {
            var node = middle with { Curve = entry };
            var target = end with { Curve = exit };
            var map = new NavigationMap([start, node, target], anchors);
            var current = map.Controller(1)!;
            var onward = map.Controller(2)!;
            var model = new MotionPrior(node.Point, 1.35);
            Pose Fix(double x) => new(new(x, side * .5), 0, SeatMotion.Normal, 0);
            model.Observe(Fix(4), 0, keys);
            model.Observe(Fix(2), 250, keys);
            model.Observe(Fix(-5), 400, keys);
            if (model.Speed != 0 || model.GroundStepStart != Fix(2).Point ||
                !current.OnNextLeg(node, target, Fix(2).Point, Fix(-5).Point, 0) ||
                current.OnNextLeg(node with { SyncPoint = "wait" }, target, Fix(2).Point, Fix(-5).Point, 0) ||
                current.OnNextLeg(node with { Action = "combat_script" }, target, Fix(2).Point, Fix(-5).Point, 0) ||
                current.OnNextLeg(node, target, Fix(2).Point, Fix(-5).Point, 180) ||
                Math.Abs(SeatVision.AngleDifference(onward.Bearing(Fix(-5).Point, 46), 0)) >= 60)
                throw new InvalidDataException("突加速越过直线或曲线连接点时回头，或越过了动作边界。");
            var shortTarget = target with { Point = new(-5, 0), Curve = null };
            var shortLeg = new NavigationMap([start, node, shortTarget], anchors).Controller(1)!;
            if (shortLeg.RoomToRoll(shortTarget, 1, model, 400) ||
                !current.RoomToRoll(target, 1, model, 400))
                throw new InvalidDataException("高速过渡点未给下一目标保留制动距离。");
            // A steering key change resets speed history but preserves the real step.
            model.Observe(Fix(-8), 550, keys == "W" ? "WD" : "W");
            if (model.GroundStepStart != Fix(-5).Point || model.Speed != 0)
                throw new InvalidDataException("换键后丢失实测步长或沿用了预测速度。");
            crossings++;
        }

        // Two almost parallel lanes. The outbound lane runs away from the goal.
        var turn = new CurveHandles(new(-10, 0), new(-10, 0),
            [new(new(0, 0), new(10, 0), new(-2, 0)), new(new(0, 2), new(-2, 0), new(10, 0))]);
        var finish = new WorldPoint(25, 2);
        var curve = new AuthoredCurve(start.Point, finish, turn);
        var course = new RouteCourse(new(start.Point, finish, 1.6, curve));
        var segment = course.Segment;
        double left = double.PositiveInfinity;
        foreach (double x in new[] { 30, 28, 25, 21, 16, 9, 4 })
        {
            var fix = new WorldPoint(x, x == 25 ? 1.1 : .3);
            segment.Progress!.Observe(segment, fix);
            if (segment.Remaining(fix) >= left || segment.Remaining(fix) < 20 ||
                segment.Project(fix).Y > .1 || Math.Abs(SeatVision.AngleDifference(course.Bearing(fix, 50), 0)) >= 65)
                throw new InvalidDataException("贴近返程线时提前判到或反向追逐终点。");
            left = segment.Remaining(fix);
        }
        foreach (var path in new[] { new RouteSegment(start.Point, middle.Point, 1.6),
            new RouteSegment(start.Point, middle.Point, 1.6, new AuthoredCurve(start.Point, middle.Point, arcIn)) })
        {
            var track = new GroundTrack(path, followFile: true);
            var foot = path.Ahead(start.Point, 14);
            foreach (var sign in new[] { -1, 1 })
            for (int axis = 0; axis < 360; axis += 5)
            {
                var here = new WorldPoint(foot.X, foot.Y + sign * 4);
                double actual = axis + track.RejoinChord(here, axis);
                var (sin, cos) = Math.SinCos(actual * Math.PI / 180);
                var after = new WorldPoint(here.X - cos, here.Y - sin);
                if (path.Along(after) <= path.Along(here) || path.Offset(after) >= path.Offset(here))
                    throw new InvalidDataException("方向键取整后没有向前收敛到导航线。");
            }
        }
        var endTrack = new GroundTrack(new RouteSegment(new(9, 0), new(0, 0), 1.6), followFile: true);
        if (!endTrack.Reached(new(1, .5), 1.35) || endTrack.Reached(new(1, .5), 0) ||
            endTrack.Reached(new(-1, 3), 1.35) || endTrack.ApproachEnd(new(9, 3)) ||
            endTrack.ApproachEnd(new(-1, 12)) || GroundTrack.ReturnPulse(3, 0, 2) <= GroundTrack.Pulse(3, 0) ||
            GroundTrack.ReturnPulse(3, 25, 2) != GroundTrack.Pulse(3, 25))
            throw new InvalidDataException("松键后未按实际距离复核到点或短步。");
        foreach (var x in new[] { 1d, 0, -2 })
        foreach (var side in new[] { -4d, 4 })
        for (int axis = 0; axis < 360; axis += 5)
        {
            var point = new WorldPoint(x, side);
            var near = endTrack.ApproachEnd(point);
            var chord = endTrack.ReturnChord(point, axis, near);
            var (sin, cos) = Math.SinCos((axis + chord) * Math.PI / 180);
            var after = new WorldPoint(x - cos, side - sin);
            if (!near || endTrack.Segment.Remaining(after) >= endTrack.Segment.Remaining(point))
                throw new InvalidDataException("终点侧方或越过终点的回线未朝实测目标靠近。");
        }
        Console.WriteLine($"Forward tracking: {crossings} surge crossings, hairpin, 288 rejoin and 432 endpoint chords passed.");
    }

    private static void VerifyPreciseTargets()
    {
        int stops = 0;
        var goal = new WorldPoint(0, 0);
        var start = new WorldPoint(30, 0);
        foreach (var line in new[] { new RouteSegment(start, goal, 1.6),
            new RouteSegment(start, goal, 1.6, new AuthoredCurve(start, goal, new(new(-10, 5), new(10, 0), []))) })
        {
            var target = new GroundTarget(line);
            var fix = new Pose(new(.35, 0), 0, SeatMotion.Normal);
            var past = fix with { Point = new(-.12, 0) };
            const GroundTarget.State wait = GroundTarget.State.Waiting;
            GroundTarget.State Check(Pose pose, long stamp, long latency = 0) =>
                target.Observe(pose, stamp, stamp + latency, 50);
            if (Check(fix, 10) != wait || Check(fix, 100) != wait || Check(fix, 240) != wait ||
                Check(past, 400) != wait || Check(fix, 550) != wait || Check(fix, 710) != wait ||
                Check(fix with { WaitMs = 90 }, 900) != wait || Check(fix, 1050) != wait ||
                Check(fix, 1200) != wait || Check(fix, 1350, 280) != wait || Check(fix, 1500) != wait ||
                Check(fix, 1650) != wait || Check(fix, 1650) != wait || Check(fix, 1800) != wait ||
                Check(fix, 1950) != wait || Check(fix, 2100) != GroundTarget.State.Arrived ||
                Check(fix with { Motion = SeatMotion.Flying }, 2200) != wait)
                throw new InvalidDataException("目标点未连续停稳、重复帧或定位延迟仍放行了动作。");
            if (Check(fix with { Point = new(.75, 0) }, 2300) != wait ||
                Check(fix with { Point = new(.58, 0) }, 2450) != wait || Check(fix, 2600) != wait)
                throw new InvalidDataException("误将缓慢滑行判为目标停稳。");
            foreach (double x in new[] { -5d, -1.5, -.15 })
            {
                target = new GroundTarget(line);
                var missed = fix with { Point = new(x, 0) };
                if (!GroundTarget.ShouldSettle(line, missed.Point, line.Remaining(missed.Point)) ||
                    Check(missed, 100) != wait ||
                    Check(missed with { Point = new(x - .4, 0) }, 250) != GroundTarget.State.Past ||
                    target.Tap(missed.Point, 0) != null)
                    throw new InvalidDataException("确认越位后仍尝试掉头或放行动作。");
            }
            foreach (double speed in new[] { 3d, 6, 10, 14, 18 })
            foreach (double x in new[] { .9, 2.3, 3.5, 7.8 })
            foreach (double y in new[] { -.7, 0, .7 })
            foreach (int coast in new[] { 0, 12 })
            for (int axis = 0; axis < 45; axis += 5)
            {
                target = new GroundTarget(line);
                var p = new WorldPoint(x, y);
                if (!GroundTarget.ShouldSettle(line, p, line.Remaining(p), moving: false))
                    throw new InvalidDataException("目标附近静止起步时未转入受控短步。");
                for (int i = 0; i < 20 && target.Position(p) == GroundTarget.State.Short; i++)
                {
                    if (target.Tap(p, axis) is not { } tap) break;
                    double chord = ChordHeading(axis, tap.First, tap.Second);
                    p = ProjectMotion(p, chord, speed * (tap.Duration + coast) / 1000);
                }
                if (target.Position(p) != GroundTarget.State.Arrived)
                    throw new InvalidDataException($"目标短步修正未停稳 {speed} {x} {y} {axis} {coast} at {p}");
                stops++;
            }
        }

        var straightLine = new RouteSegment(start, goal, 1.6);
        var adjusting = new GroundTarget(straightLine);
        if (adjusting.StrokeBudget(new(7.8, 0), 0, 70) < 120 ||
            adjusting.StrokeBudget(new(7.8, 0), 0, 200) != 0 ||
            adjusting.StrokeBudget(new(2.4, 0), 8, 70) != 0 ||
            adjusting.StrokeBudget(new(1, 2), 3, 0) != 0 ||
            adjusting.StrokeBudget(new(-1, 0), 0, 30) != 0)
            throw new InvalidDataException("连续接近阶段没有保留制动余量。");
        var stalled = new TargetProgress();
        for (int i = 0; i < 7; ++i)
            if (stalled.Check(3 + .5*(i%2)) != (i switch {
                3 => TargetProgress.Action.Confirm, 6 => TargetProgress.Action.Stop, _ => TargetProgress.Action.Continue }))
                throw new InvalidDataException("反复远离目标时未限次复核方向。");
        var edge = new WorldPoint(.82, 0);
        double alternative = adjusting.LandingChord(edge, 0, 0, .96);
        if (Math.Abs(alternative) != 45 ||
            adjusting.Position(ProjectMotion(edge, alternative, .96)) != GroundTarget.State.Arrived ||
            adjusting.LandingChord(new(1.3, 0), 0, 0, .96) != 0)
            throw new InvalidDataException("整步响应会越过终点或修改了安全方向。");
        var discrete = new GroundTarget(straightLine);
        if (discrete.Tap(new(2.74, 0), 0) == null || discrete.Tap(new(1.78, 0), 0) == null ||
            discrete.Tap(edge, 0) is not { } finalStep ||
            discrete.Position(ProjectMotion(edge, ChordHeading(0, finalStep.First, finalStep.Second), .96))
                != GroundTarget.State.Arrived)
            throw new InvalidDataException("连续两个相同步长后仍沿越线方向点按。");
        Pose Rest(double x) => new(new(x, 0), 0, SeatMotion.Normal);
        if (adjusting.Tap(new(6, 0), 0) == null ||
            adjusting.Observe(Rest(4), 100, 110, 50) != GroundTarget.State.Waiting ||
            adjusting.Observe(Rest(4), 200, 210, 50) != GroundTarget.State.Waiting ||
            adjusting.Observe(Rest(4), 300, 310, 50) != GroundTarget.State.Short ||
            adjusting.Tap(new(4, 0), 0) == null ||
            adjusting.Observe(Rest(.4), 600, 610, 550) != GroundTarget.State.Waiting ||
            adjusting.Observe(Rest(.4), 700, 710, 550) != GroundTarget.State.Waiting ||
            adjusting.Observe(Rest(.4), 800, 810, 550) != GroundTarget.State.Waiting ||
            adjusting.Observe(Rest(.4), 900, 910, 550) != GroundTarget.State.Arrived)
            throw new InvalidDataException("中途短步和最终动作的停稳窗口混用。");

        // A slow first step and a faster second one with delayed key-up.
        foreach (double speed in new[] { 6d, 10, 14, 18 })
        foreach (double distance in new[] { 2.3, 3.5, 7.8 })
        for (int axis = 0; axis < 45; axis += 5)
        {
            var controller = new GroundTarget(straightLine);
            var p = new WorldPoint(distance, .7);
            for (int i = 0; i < 20 && controller.Position(p) == GroundTarget.State.Short; i++)
            {
                if (controller.Tap(p, axis) is not { } tap) break;
                double step = speed * (i % 2 == 0 ? .8 * tap.Duration : tap.Duration + 12) / 1000;
                p = ProjectMotion(p, ChordHeading(axis, tap.First, tap.Second), step);
            }
            if (controller.Position(p) != GroundTarget.State.Arrived)
                throw new InvalidDataException("交替变速和松键延迟导致短步越线或停在目标外。");
        }

        // A short final bend defines the side independently of the long
        // approach chord. An earlier branch can cross the same infinite line.
        var bend = new AuthoredCurve([start, new(0, -.25), goal]);
        var sharp = new GroundTarget(new RouteSegment(start, goal, 1.6, bend));
        var folded = new AuthoredCurve([start, new(-1, 0), new(-1, 2), new(0, 2)]);
        var returning = new GroundTarget(new RouteSegment(start, new(0, 2), 1.6, folded));
        if (sharp.Position(new(.25, .12)) != GroundTarget.State.Past ||
            sharp.Position(new(0, -.12)) != GroundTarget.State.Arrived ||
            returning.Position(new(.5, 0)) != GroundTarget.State.Short)
            throw new InvalidDataException("曲线终点使用了错误的来向侧。");
        for (int heading = 0; heading < 360; heading += 5)
        {
            var from = ProjectMotion(goal, heading + 180, 2);
            var entry = ProjectMotion(from, heading + 90, 3);
            var curve = new AuthoredCurve([entry, from, goal]);
            var target = new GroundTarget(new RouteSegment(entry, goal, 1.6, curve));
            var beyond = ProjectMotion(goal, heading, .0000001);
            if (target.Position(beyond) != GroundTarget.State.Past ||
                target.Position(goal) != GroundTarget.State.Arrived || target.Tap(beyond, heading) != null)
                throw new InvalidDataException($"曲线终点方向 {heading}° 忽略了轻微越线。");
        }

        var restriction = new RouteCorridor(2, 2,
            [[new(1.2, .2), new(1.4, .2), new(1.4, .8), new(1.2, .8)]]);
        // Clearance can put an otherwise clear chord inside the exclusion zone.
        var buffered = (restriction with { Rules = [new(Margin: .35)] }).Plan(start, goal, null);
        if (buffered.Allows(new(2,0), new(.6,0)))
            throw new InvalidDataException("目标短步忽略了禁行区的指定安全余量。");
        var corridor = restriction.Plan(start, goal, null);
        var limited = new GroundTarget(new RouteSegment(start, goal, 1.6) { Corridor = corridor });
        if (limited.Tap(new(2, .65), 0) != null || limited.Tap(new(2, 0), 0) == null ||
            limited.Position(new(1.3, .5)) != GroundTarget.State.Outside ||
            limited.Position(new(.3, .7)) != GroundTarget.State.Outside)
            throw new InvalidDataException("目标短步未按实际方向键校验禁行区。");
        Console.WriteLine($"Ground targets: {stops} simulated approaches, overshoot rejection, restricted taps and stationary confirmation passed.");
    }

    private static void VerifyTargetSurges()
    {
        static Pose Fix(double x) => new(new(x, 0), 0, SeatMotion.Normal, 0);
        int stops = 0;
        foreach (int speed in new[] { 24, 36, 48, 72 })
        foreach (int dt in new[] { 80, 150, 250 })
        foreach (int latency in new[] { 20, 100, 220 })
        foreach (int coast in new[] { 90, 240 })
        for (int phase = 0; phase < 10; phase++)
        {
            // The surge is first visible with between zero and one more
            // frame of spare travel after processing and the actual coast.
            double slide = speed * (latency + coast) / 1000d;
            double step = speed * dt / 1000d;
            double x = slide + step * phase / 10 + .1;
            var prior = new MotionPrior(default, 1.35);
            prior.Observe(Fix(x + step + 2), 0, "W");
            prior.Observe(Fix(x + step), 250, "W");
            prior.Observe(Fix(x), 250 + dt, "W");
            var plan = PlanApproach(prior, 250 + dt + latency, x, 1.35, 50, true, precise: true);
            if (prior.Speed != 0 || !prior.HasMeasuredPace || !plan.Ease || !plan.Release)
                throw new InvalidDataException($"突加速后未及时为目标点预制动 {speed} {dt} {latency} {coast} {phase}");
            // Also start further out and follow actual fix intervals up to
            // the first release. Measure where the actor stops, without taps.
            var moving = new MotionPrior(default, 1.35);
            x = 100 + step * phase / 10;
            moving.Observe(Fix(x + 2), 0, "W");
            moving.Observe(Fix(x), 250, "W");
            for (int frame = 1; x > 0; frame++)
            {
                x -= step;
                int stamp = 250 + frame * dt;
                moving.Observe(Fix(x), stamp, "W");
                if (x <= GroundTarget.ApproachDistance ||
                    PlanApproach(moving, stamp + latency, x, 1.35, 0, true, precise: true).Release) break;
            }
            if (x - slide <= 0)
                throw new InvalidDataException($"长距离加速后滑过目标线 {speed} {dt} {latency} {coast} {phase}");
            stops++;
        }
        Console.WriteLine($"Ground targets: {stops} first-surge brakes with capture latency and coast passed.");
    }

    private static void VerifyDynamicBraking()
    {
        VerifyRouteHorizon();
        VerifyTravelInterrupt();
        static Pose Fix(double x) => new(new(x,0), 0, SeatMotion.Normal, 0);
        double lastLead = 0;
        int trials = 0, overshoots = 0, targetStops = 0;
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
                bool targetBraked = false;
                for (int i = 0; i < 600; i++, x -= step)
                {
                    prior.Observe(Fix(x), i*dt, "W");
                    if (!targetBraked && (x <= GroundTarget.ApproachDistance ||
                        PlanApproach(prior, i*dt+latency, Math.Abs(x), 1.35, 0, true, precise: true).Release))
                    {
                        if (x - speed * (.09 + latency / 1000d) < 0)
                            throw new InvalidDataException("精确目标预刹车越过终点。");
                        targetBraked = true;
                        targetStops++;
                    }
                    if (!PlanApproach(prior, i*dt+latency, Math.Abs(x), 2.6, 0, true).Release && x > 0) continue;
                    if (x - speed * (.09 + latency / 1000d) < -2.6) overshoots++;
                    trials++;
                    break;
                }
            }
        }
        Console.WriteLine($"Constant-speed simulated first releases: {trials}, overshoots: {overshoots}, precise stops before gate: {targetStops}.");
        if (trials != 480 || targetStops != 480 || overshoots != 0) throw new InvalidDataException("恒速刹车异常。");
        // Deliberately start with an unknown, much longer coast. Compare
        // identical phases before and after four valid stops, without taps.
        foreach (double radius in new[] { 2.6, 1.6, 1.35 })
            VerifyCoast(radius);

        static void VerifyCoast(double radius)
        {
            int[] missed = [0, 0];
            int early = 0;
            double absoluteError = 0;
            foreach (int speed in new[] { 14, 24, 36, 48, 72 })
            for (int phase = 0; phase < 20; phase++)
            for (int learned = 0; learned <= 1; learned++)
            {
                var pace = new PaceMemory();
                for (int i = 0; i < learned*4; i++)
                    pace.LearnStop(speed, speed * .30, .06, .55);
                var model = new MotionPrior(new(0,0), radius, pace);
                double x = 100 + speed * .15 * phase / 20;
                for (int i = 0; x > 0; i++, x -= speed * .15)
                {
                    model.Observe(Fix(x), i*150, "W");
                    if (PlanApproach(model, i*150+60, x, radius, 0, true).Release) break;
                }
                if (x - speed * .30 < -radius) missed[learned]++;
                if (learned == 0)
                {
                    if (x - speed * .30 > radius) early++;
                    absoluteError += Math.Abs(x - speed * .30);
                }
            }
            Console.WriteLine($"Simulated long coast (r={radius}): cold overshoot {missed[0]}/100, early {early}/100, mean error {absoluteError / 100:F2}, learned overshoot {missed[1]}/100.");
            if (missed[1] != 0 || missed[0] > 17 ||
                radius <= 1.6 && (absoluteError / 100 > 1.6 || early > 30))
                throw new InvalidDataException("未适应较长的松键滑行。");
        }
        // The measured A3 coasts crossed a tight turn, action or flight
        // boundary at ~10 units/s. A through leg must retain its preview.
        var tight = new MotionPrior(new(0,0), 1.35);
        for (int i = 0; i <= 6; i++) tight.Observe(Fix(13 - 1.5*i), i*150, "W");
        if (!PlanApproach(tight, 950, 4, 1.35, 0, true).Release ||
            PlanApproach(tight, 950, 4, 1.35, 15, true).Release)
            throw new InvalidDataException("低速滑行未提前制动或中途误刹。");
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
        var gate = new RouteSegment(new(30, 0), new(0, 0), 1.6);
        foreach (string keys in new[] { "W", "WD", "D", "SD", "S", "SA", "A", "WA" })
        {
            var model = new MotionPrior(gate.End, 1.6);
            model.Observe(Fix(2), 1000, keys);
            model.Observe(Fix(-2), 1250, keys);
            if (!model.PassedStraight(gate) || model.PassedStraight(gate with { Start = new(-30, 0) }) ||
                model.PassedStraight(gate with { Start = new(0, 30) }))
                throw new InvalidDataException($"过点方向判定错误 {keys}");
            model.Observe(Fix(-3), 1350, keys);
            if (model.PassedStraight(gate)) throw new InvalidDataException("复用过期过点记录");
        }
        foreach (var bad in new[] { Fix(-2) with { WaitMs = 50 }, Fix(-2) with { Arrow = 180 },
                     Fix(-2) with { Point = new(-2, 4) }, Fix(-2) with { Arrow = null } })
        {
            var model = new MotionPrior(gate.End, 1.6);
            model.Observe(Fix(2), 0, "WD");
            model.Observe(bad, 250, "WD");
            if (model.PassedStraight(gate) || model.GroundStepStart != null)
                throw new InvalidDataException("无效位移或过点未被拒绝");
        }
        Console.WriteLine("Finish line: eight key chords, 250 ms sampling, reverse, drift and missing fixes passed.");
        VerifyGroundAdvance(gate);
        VerifyForwardTracking();
        VerifyPreciseTargets();
        VerifyTargetSurges();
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

    private static void VerifyMavuikaTravel()
    {
        var path = new SeatWaypoint(2, new(0,0), "path", "dash", "", "", 0, []);
        var next = path with { Id = 3, Point = new(-50, 5) };
        var leg = new RouteSegment(new(60, 0), path.Point, 1.6);
        var course = new RouteCourse(leg);
        var fly = path with { Mode = "fly", Action = "stop_flying" };
        var straight = next with { Point = new(-50, 0) };
        var shield = next with { Action = "combat_script", Strategy = "shield" };
        var pickup = shield with { Type = "target", SyncPoint = "fight_1" };
        var firstPickup = pickup with { Point = new(-21, 0) };
        var takeoff = path with { Action = "combat_script", Commands = [new("keydown", "W"),
            new("click", "right"), new("keyup", "W"), new("keypress", "SPACE")] };
        if (!WalkingLeg.MovementOnly(takeoff) || WalkingLeg.MovementOnly(takeoff with { Strategy = "shield" }) ||
            WalkingLeg.MovementOnly(takeoff with { Commands = [new("keypress", "E")] }))
            throw new InvalidDataException("行走位只能接管纯移动脚本，不得代替指定角色施放技能。");
        var firstLeg = WalkingLeg.Plan(path, firstPickup, false, false);
        var approach = firstLeg.RidingDistance([path, firstPickup, straight], 0);
        if (approach != 21 || !WalkingLeg.RoomToBoard(17, approach) ||
            WalkingLeg.RoomToBoard(4, 69) || WalkingLeg.RoomToBoard(17, 0) ||
            WalkingLeg.Plan(path, fly, false, false).RidingDistance([path, fly, straight], 0) != 0 ||
            WalkingLeg.Plan(shield, path, false, false).RidingDistance([shield, path], 0) != 0)
            throw new InvalidDataException("上车应计入技能点前的路程，不能借用其后的路程。");
        if (!WalkingLeg.Plan(path, shield, false, false).StayMounted ||
            !WalkingLeg.Plan(path, pickup, false, false).StayMounted ||
            WalkingLeg.Plan(shield, path, false, false) != new WalkingLeg(true, true, false, true) ||
            WalkingLeg.Plan(pickup, path, false, false) != new WalkingLeg(true, true, false, true) ||
            WalkingLeg.Plan(path, fly, false, false).StayMounted ||
            WalkingLeg.Plan(path, straight with { Mode = "jump" }, false, false).StayMounted ||
            WalkingLeg.Plan(path, null, false, false).StayMounted ||
            WalkingLeg.Plan(path, straight, false, true).Walk ||
            WalkingLeg.Plan(path, straight, true, false).Walk ||
            WalkingLeg.Plan(path with { Type = "orientation" }, straight, false, false).Walk)
            throw new InvalidDataException("行走位不得抢占拾取、起跳或定向动作，途经点应保留骑行。");
        if (MavuikaTravel.StraightRun([path, straight], 0, course) != 50 ||
            MavuikaTravel.StraightRun([path, next], 0, course) != 0 ||
            MavuikaTravel.StraightRun([path, straight with { Type = "target" }], 0, course) != 0 ||
            MavuikaTravel.StraightRun([path, straight with { Action = "combat_script" }], 0, course) != 0 ||
            MavuikaTravel.StraightRun([path, straight with { SyncPoint = "wait" }], 0, course) != 0)
            throw new InvalidDataException("跳飞距离不得借用非直线、目标点或动作段。");
        if (!MavuikaTravel.Eligible(path, course) || !MavuikaTravel.Eligible(fly, course) ||
            MavuikaTravel.Eligible(fly with { DirectGlide = true }, course) ||
            MavuikaTravel.Eligible(path with { SyncPoint = "wait" }, course) ||
            MavuikaTravel.Eligible(path with { Mode = "walk" }, course) ||
            !MavuikaTravel.Eligible(path with { Mode = "walk" }, course, true) ||
            MavuikaTravel.Eligible(path with { Mode = "walk", Type = "target" }, course, true) ||
            MavuikaTravel.Continuation(path, next with { Mode = "walk" }, leg, true) < 50 ||
            MavuikaTravel.Continuation(path, next with { Mode = "walk", Point = new(-14,0) }, leg, true) != 0 ||
            MavuikaTravel.Eligible(path, new RouteCourse(leg, true)) ||
            MavuikaTravel.Continuation(path, next, leg) < 50 ||
            MavuikaTravel.Continuation(path, next with { Type = "target" }, leg) != 0 ||
            MavuikaTravel.Continuation(path, next with { Point = new(50,0) }, leg) != 0 ||
            MavuikaTravel.Continuation(path, next with { Action = "combat_script" }, leg) != 0 ||
            MavuikaTravel.WorthBoarding(25, 4) || !MavuikaTravel.WorthBoarding(60, 7) ||
            MavuikaTravel.WorthBoarding(60, 12))
            throw new InvalidDataException("火神赶路距离、速度、连续路段或动作隔离判定错误。");
        using var image = new OpenCvSharp.Mat(GameWindow.Height, GameWindow.Width, OpenCvSharp.MatType.CV_8UC3,
            OpenCvSharp.Scalar.All(95));
        void Mark(params (int X, int Y)[] samples)
        {
            image.SetTo(OpenCvSharp.Scalar.All(95));
            foreach (var (x,y) in samples)
                OpenCvSharp.Cv2.Rectangle(image, new OpenCvSharp.Rect(x-1,y-1,3,3), OpenCvSharp.Scalar.All(220), -1);
        }
        if (MavuikaTravel.SkillIcon(image) != MavuikaTravel.Icon.Unknown) throw new InvalidDataException();
        Mark((1700,986),(1702,992),(1688,992),(1699,970));
        if (MavuikaTravel.SkillIcon(image) != MavuikaTravel.Icon.Ready) throw new InvalidDataException();
        Mark((1694,978),(1700,986),(1702,992),(1703,1004),(1695,997),(1708,997));
        if (MavuikaTravel.SkillIcon(image) != MavuikaTravel.Icon.Riding) throw new InvalidDataException();
        Mark((1688,980),(1694,990),(1690,1006),(1708,998),(1718,992));
        if (MavuikaTravel.SkillIcon(image) != MavuikaTravel.Icon.Board) throw new InvalidDataException();
        Mark((1700,986),(1702,992),(1688,992),(1699,983),(1700,998),(1708,992),(1694,978));
        if (MavuikaTravel.SkillIcon(image) != MavuikaTravel.Icon.Ready) throw new InvalidDataException();
        VerifyAirJump();
        Console.WriteLine("Mavuika: opt-in legs, speed, continuous approach, flight, airborne timing and icon states passed.");
    }

    private static void VerifyAirJump()
    {
        const MavuikaTravel.AirJump.Command wait = MavuikaTravel.AirJump.Command.Wait,
            retry = MavuikaTravel.AirJump.Command.Retry, release = MavuikaTravel.AirJump.Command.Release,
            confirmed = MavuikaTravel.AirJump.Command.Confirm;
        var normal = SeatMotion.Normal;
        var flight = SeatMotion.Flying;
        if (!MavuikaTravel.PlanHop(32, 17, 5, 0, 32).CanJump ||
            MavuikaTravel.PlanHop(52, 17, 5, 0, 0).CanJump ||
            MavuikaTravel.PlanHop(65, 25, 5, 0, 0).CanJump ||
            MavuikaTravel.PlanHop(65, 20, 26, 0, 0).CanJump ||
            MavuikaTravel.PlanHop(70, 20, 5, 40, 0).CanJump ||
            !MavuikaTravel.PlanHop(75, 20, 5, 0, 0).CanJump)
            throw new InvalidDataException("跳飞未按车速、制动距离和后续转向预留落地空间。");
        if (MavuikaTravel.GroupGapMs != 200 || MavuikaTravel.PairGapMs != 150 ||
            MavuikaTravel.ThirdGapMs != 100 || MavuikaTravel.HopCycleMs != 1500 ||
            MavuikaTravel.RoomForLaunch(22, 24, 8) ||
            !MavuikaTravel.RoomForLaunch(22, 12, 8) ||
            MavuikaTravel.RoomForLaunch(35, 12, 32))
            throw new InvalidDataException("摩托跳跃节奏或剩余距离预判错误。");
        var entry = new MavuikaTravel.AirJump(0);
        for (int i = 0; i < 10; i++)
        {
            long t = 200 + i * 420;
            if (entry.Next(t,t,normal,91 - 7 * i,true) != wait || !entry.CanRepeat)
                throw new InvalidDataException("摩托喷射中途不应中断。");
        }
        if (entry.Next(4250,4250,normal,22,true) != wait ||
            entry.Next(4690,4690,normal,15,true) != MavuikaTravel.AirJump.Command.Approach ||
            entry.CanRepeat || entry.Next(4850,4850,normal,14,true) != retry ||
            entry.Next(4890,4890,flight,12,false) != wait || entry.CanRepeat ||
            entry.Next(4960,4960,flight,11,false) != confirmed)
            throw new InvalidDataException("距离接翼或开翼确认错误。");
        var lost = new MavuikaTravel.AirJump(1000);
        if (lost.Next(1220,1220,normal,90,false) != wait ||
            lost.Next(1220,1430,normal,90,false) != wait ||
            lost.Next(1440,1440,normal,86,false) != MavuikaTravel.AirJump.Command.Lost ||
            lost.Next(3050,3050,normal,71,false) != release ||
            new MavuikaTravel.AirJump(1000).Next(1250,1250,normal,7,false) != release ||
            new MavuikaTravel.AirJump(1000).Next(1250,1250,SeatMotion.Climbing,70,false) != release)
            throw new InvalidDataException("摩托丢失或重复帧保护错误。");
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
