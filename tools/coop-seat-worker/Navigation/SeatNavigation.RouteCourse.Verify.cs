using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyRouteCourse()
    {
        VerifyMavuikaTravel();
        VerifyAuthoredCurve();
        if (!RouteCourse.CanWaitForFix(new(20,0), new(19,0), new(0,0), 100, 0) ||
            RouteCourse.CanWaitForFix(new(20,0), new(19,0), new(0,0), 156, 0) ||
            RouteCourse.CanWaitForFix(new(20,0), new(19,0), new(0,0), 100, null) ||
            RouteCourse.CanWaitForFix(new(20,0), new(19,0), new(13,0), 100, 0) ||
            RouteCourse.CanWaitForFix(new(20,0), new(20,1), new(0,0), 100, 0))
            throw new InvalidDataException("短时丢帧未限制在已确认的直线中段。");
        if (!RouteCourse.CanWaitForFix(new(20,0), new(17,0), new(0,0), 300, 0, true) ||
            RouteCourse.CanWaitForFix(new(20,0), new(17,0), new(0,0), 301, 0, true) ||
            RouteCourse.CanWaitForFix(new(20,0), new(16.9,0), new(0,0), 280, 0, true) ||
            RouteCourse.CanWaitForFix(new(20,0), new(17,0), new(10,0), 200, 0, true) ||
            RouteCourse.CanWaitForFix(new(20,0), new(17,0), new(0,0), 200, 180, true))
            throw new InvalidDataException("惯性定位未限制超时、偏航、距离和靠近终点。");
        using (var first = new Mat(212,212,MatType.CV_8UC3,Scalar.All(125)))
        using (var second = first.Clone())
        {
            if (GroundFlow.Agrees(first, second, 2, 1)) throw new InvalidDataException("无纹理不能续行。");
            var random = new Random(9377);
            for (int i = 0; i < 140; i++)
            {
                var p = new Point(random.Next(14,195), random.Next(14,195));
                var color = Scalar.All(random.Next(25,225));
                Cv2.Circle(first,p,3,color,-1);
                Cv2.Circle(second,new Point(p.X+3,p.Y-1),3,color,-1);
            }
            if (!GroundFlow.Agrees(first, second, 3, -1) || GroundFlow.Agrees(first, second, -3, 1) ||
                GroundFlow.Agrees(first, first, 1, 0) || GroundFlow.Agrees(first, second, 0, 3))
                throw new InvalidDataException("地形光流未区分前进、反向、静止或横移。");
            using var frame = new Mat(240,300,MatType.CV_8UC3,Scalar.Black);
            using var roi = new Mat(frame, SeatVision.MiniMap);
            using var flow = new GroundFlow();
            WorldPoint flowGoal = new(30, -10);
            var prior = new MotionPrior(flowGoal, 1.35);
            first.CopyTo(roi);
            flow.Remember(frame, prior, 1000);
            second.CopyTo(roi);
            WorldPoint? Trace(long ms, double bearing, WorldPoint target, long fix = 1000) =>
                flow.Track(frame, prior, fix, ms, default, target, 1, 0, bearing);
            if (Trace(500, 162, flowGoal) is not WorldPoint result || result.DistanceTo(new(3,-1)) > .2 ||
                Trace(500, 0, flowGoal) != null || Trace(500, 162, new(10,-3)) != null ||
                Trace(500, 162, flowGoal, 1001) != null || Trace(GroundFlow.BridgeMs + 1, 162, flowGoal) != null)
                throw new InvalidDataException("地形续行未校验实测位置、方向、接近距离或有效时间。");
        }
        using (var atlas = new Mat(104,104,MatType.CV_32FC1))
        using (var mask = new Mat(84,84,MatType.CV_8UC1, Scalar.White))
        using (var scores = new Mat())
        {
            var random = new Random(2714);
            for (int y = 0; y < atlas.Height; y++)
                for (int x = 0; x < atlas.Width; x++) atlas.Set(y,x,(float)random.Next(-30,31));
            using var source = new Mat(atlas, new Rect(12,7,84,84));
            using var data = source.Clone();
            using var wrong = new Mat(atlas, new Rect(3,16,42,42));
            using var covered = new Mat(data, new Rect(0,0,42,42));
            wrong.CopyTo(covered);
            if (!PotMinimapWeather.MatchBlocks(atlas, data, mask, scores, out var pos) || pos != new Point(12,7))
                throw new InvalidDataException("小地图单区块遮挡带偏了定位。");
            mask.SetTo(Scalar.Black);
            Cv2.Rectangle(mask, new Rect(42,42,42,42), Scalar.White, -1);
            if (PotMinimapWeather.MatchBlocks(atlas, data, mask, scores, out _))
                throw new InvalidDataException("小地图单区块不足以确认位置。");
        }
        if (!RouteCourse.RunUpToClimb(0, 12, 145, 145) ||
            !RouteCourse.RunUpToClimb(140, 11, 145, 125) ||
            RouteCourse.RunUpToClimb(150, 11, 145, 155) ||
            RouteCourse.RunUpToClimb(280, 10, 145, null) ||
            RouteCourse.RunUpToClimb(0, 5, 145, 125))
            throw new InvalidDataException("跳跃接攀爬的助跑没有按方向、时间和距离收敛。");
        var reacquire = new SeatRetry();
        WorldPoint beforeScript = new(3059,9416), afterScript = new(3064,9397);
        if (reacquire.Confirm(afterScript, 100, 0, 5d/3) ||
            reacquire.SearchAnchor(beforeScript, 95) != afterScript ||
            reacquire.SearchAnchor(beforeScript, 851) != beforeScript ||
            reacquire.SearchAnchor(new(3100,9416), 95) != new WorldPoint(3100,9416) ||
            !reacquire.Confirm(afterScript, 105, 95, 5d/3))
            throw new InvalidDataException("脚本位移后，新搜索窗未随待复核点移动。");
        reacquire.Miss();
        if (reacquire.SearchAnchor(beforeScript, 150) != beforeScript)
            throw new InvalidDataException("失配后仍以未确认的候选点定位。");
        var landing = new AirTrack(new(3041.1113,9391.1825), new(3025.7451,9384.5029));
        var inbound = new Pose(new(3029,9385), 20, SeatMotion.Flying, 20);
        var edge = inbound with { Point = new(3027,9384), Arrow = 15 };
        if (landing.ClosingOnLanding(inbound, 0) ||
            !landing.ClosingOnLanding(edge, 300) ||
            landing.ClosingOnLanding(edge with { Arrow = 180 }, 320) ||
            landing.ClosingOnLanding(edge with { Point = new(3026,9386.6) }, 340) ||
            landing.ClosingOnLanding(edge, 750) ||
            landing.ClosingOnLanding(edge with { WaitMs = 200 }, 810))
            throw new InvalidDataException("滑翔收翼未区分连续接近、反向、横切和定位中断。");
        var wall = new RouteCourse.WallTraversal();
        static Pose Sample(SeatMotion mode, double x, double y, double arrow = 130) =>
            new(new(x, y), arrow, mode, arrow);
        var climb = Sample(SeatMotion.Climbing, 2683.5, 9449.9);
        if (wall.HoldUp(climb with { Motion = SeatMotion.Flying }, 0) || !wall.HoldUp(climb, 100) ||
            !wall.HoldUp(Sample(SeatMotion.Normal, 2682.8, 9449.1, 0), 300) ||
            !wall.HoldUp(Sample(SeatMotion.Normal, 2683, 9449, 135), 1005) ||
            !wall.HoldUp(Sample(SeatMotion.Climbing, 2684.3, 9450.6), 13400) ||
            !wall.HoldUp(Sample(SeatMotion.Normal, 2684.3, 9450.6), 13500) ||
            wall.HoldUp(Sample(SeatMotion.Normal, 2684.3, 9449.9, 135), 14641) || !wall.Cleared || wall.Attached ||
            !wall.HoldUp(climb, 14900) || wall.HoldUp(climb with { Motion = SeatMotion.Flying }, 15000) || wall.Cleared)
            throw new InvalidDataException("飞行触墙未保持向上攀爬，或未在翻越后重新辨向。");
        if (!wall.HoldUp(Sample(SeatMotion.Climbing, 2763, 9414, 115), 0) ||
            !wall.HoldUp(Sample(SeatMotion.Normal, 2763, 9414, 115), 500) ||
            wall.HoldUp(Sample(SeatMotion.Normal, 2763.6, 9412.7, 120), 1203))
            throw new InvalidDataException("独立翻越样本未通过。");

        var approachNode = new SeatWaypoint(74, new(7954.14,8773.84), "path", "climb", "", "", 0, []);
        var approachLine = new RouteSegment(new(7956.46,8772.12), approachNode.Point, 1.6);
        var approachRoute = new RouteCourse(approachLine);
        if (!approachRoute.ShortApproach(approachNode) ||
            approachRoute.ShortApproach(approachNode with { Action = "combat_script" }) ||
            new RouteCourse(approachLine, true).ShortApproach(approachNode) ||
            approachRoute.MissedApproach(approachLine.Start, 1.7, 1.35) ||
            !approachRoute.MissedApproach(new(7950.4,8775.5), 1.7, 1.35))
            throw new InvalidDataException("短攀爬段越点后未停止或干扰了脚本。");

        var afterClimb = new RouteCourse.WallTraversal();
        var foot = Sample(SeatMotion.Normal, 2683.9, 9450.2, 115);
        if (!afterClimb.HoldUp(Sample(SeatMotion.Climbing, 2681.5, 9448.5, 135), 0) ||
            !afterClimb.HoldUp(Sample(SeatMotion.Normal, 2681.5, 9448.5, 135), 200) ||
            afterClimb.HoldUp(foot, 600) ||
            afterClimb.RetryApproach(foot, 4.9, 1.35, true, 750, true) ||
            afterClimb.RetryApproach(foot, 4.9, 1.35, true, 1810, true) ||
            !afterClimb.RetryApproach(foot, 4.9, 1.35, true, 1920, true) || !afterClimb.Cleared ||
            afterClimb.RetryApproach(foot, 4.9, 1.35, true, 2030, true) ||
            afterClimb.RetryApproach(foot, 3.7, 1.35, true, 3300, true))
            throw new InvalidDataException("翻墙后地面受阻只允许有限越障，不得连续重新起飞。");

        if (wall.RetryApproach(climb with { Motion = SeatMotion.Normal }, 5, 1.35, true, 1400) ||
            wall.RetryApproach(climb with { Motion = SeatMotion.Normal }, 4, 1.35, true, 2520) ||
            wall.RetryApproach(climb with { Motion = SeatMotion.Normal }, 4, 1.35, true, 3510) ||
            !wall.RetryApproach(climb with { Motion = SeatMotion.Normal }, 4, 1.35, true, 3750) || wall.Cleared ||
            wall.RetryApproach(climb with { Motion = SeatMotion.Normal }, 4, 1.35, true, 6000))
            throw new InvalidDataException("上墙后失去图标，需区分正常越沿和滑回墙脚。");
        using (var hud = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black))
        {
            foreach (var p in new Point[] { new(1599,987), new(1599,1001), new(1616,974), new(1614,992) })
                Cv2.Circle(hud, p, 3, Scalar.White, -1);
            if (SeatVision.ClimbIcons(hud)) throw new InvalidDataException("单侧图标被误判为攀爬。");
            foreach (var p in new Point[] { new(1702,987), new(1701,996), new(1720,974), new(1715,993) })
                Cv2.Circle(hud, p, 3, Scalar.White, -1);
            if (!SeatVision.ClimbIcons(hud)) throw new InvalidDataException("未识别上下攀爬图标。");
            hud.SetTo(Scalar.White);
            if (SeatVision.ClimbIcons(hud)) throw new InvalidDataException("亮色背景被误判为攀爬。");
        }

        var lip = new RouteCourse.WallTraversal();
        var wallLeg = new RouteSegment(new(2686.3594,9446.0273), new(2675.665,9440.6748), 1.6);
        var caught = Sample(SeatMotion.Climbing, 2676.5,9444.5,40);
        if (!lip.HoldUp(caught, 0) || lip.TrimWall(caught, wallLeg, 0) != null ||
            lip.TrimWall(caught, wallLeg, 7900) != null || lip.TrimWall(caught, wallLeg, 8300) != "D" ||
            lip.TrimWall(caught, wallLeg, 8650) != "D" || lip.TrimWall(caught, wallLeg, 8900) != null ||
            lip.TrimWall(caught with { WaitMs = 80 }, wallLeg, 11000) != null ||
            lip.TrimWall(caught, wallLeg, 11100) != null ||
            lip.TrimWall(caught with { Point = wallLeg.Project(caught.Point) }, wallLeg, 13500) != null ||
            lip.TrimWall(caught with { Motion = SeatMotion.Normal }, wallLeg, 15500) != null)
            throw new InvalidDataException("飞行贴墙微调未限制方向、时长或定位条件。");

        var roof = new RouteCourse.WallTraversal();
        if (!roof.HoldUp(Sample(SeatMotion.Climbing, 2683, 9449), 0) ||
            !roof.HoldUp(Sample(SeatMotion.Normal, 2683, 9449), 500) ||
            !roof.HoldUp(Sample(SeatMotion.Normal, 2683.5, 9449.1), 2320) ||
            roof.HoldUp(Sample(SeatMotion.Normal, 2684, 9448.6), 2570) || !roof.Cleared)
            throw new InvalidDataException("屋檐翻身期间提前停止。");
        var cornerWall = new RouteCourse.WallTraversal();
        if (!cornerWall.HoldUp(Sample(SeatMotion.Climbing, 2676, 9444, 295), 0) ||
            !cornerWall.HoldUp(Sample(SeatMotion.Normal, 2676, 9444, 295), 100) ||
            cornerWall.HoldUp(Sample(SeatMotion.Normal, 2675.2, 9443.4, 40), 330) ||
            !cornerWall.Cleared || cornerWall.Attached)
            throw new InvalidDataException("屋角转向后未及时结束强制前进。");
        var jumpApproach = new RouteCourse.JumpApproach();
        var blockedJump = new RouteCourse.JumpApproach();
        var blockedPose = new Pose(new(2689.5, 9324.5), 0, SeatMotion.Normal, 340);
        var jumpHeading = TargetHeading(blockedPose.Point, new(2686.833, 9323.6953));
        if (blockedJump.RecheckHeading(blockedPose, jumpHeading, 3.1, true, 100) ||
            blockedJump.RecheckHeading(blockedPose with { WaitMs = 50 }, jumpHeading, 3.1, true, 900) ||
            blockedJump.RecheckHeading(blockedPose, jumpHeading, 3.1, true, 1000) ||
            blockedJump.RecheckHeading(blockedPose with { Arrow = 20 }, jumpHeading, 3.1, true, 1800) ||
            blockedJump.RecheckHeading(blockedPose, jumpHeading, 3.1, true, 1900) ||
            blockedJump.RecheckHeading(blockedPose, jumpHeading, 3.1, true, 2400) ||
            !blockedJump.RecheckHeading(blockedPose, jumpHeading, 3.1, true, 2750) ||
            blockedJump.RecheckHeading(blockedPose, jumpHeading, 3.1, true, 3600))
            throw new InvalidDataException("跳跃段在移动、重定位或重复受阻时错误重置视角。");
        if (jumpApproach.Approaching(6, 0, 0) || !jumpApproach.Approaching(3.2, 0, 100) ||
            !jumpApproach.Approaching(2.5, 0, 700) || !jumpApproach.Approaching(2.4, 0, 1100) ||
            jumpApproach.Approaching(2.5, 0, 1500) || jumpApproach.Approaching(2.4, 90, 1600))
            throw new InvalidDataException("跳跃接近终点时未区分前进、受阻与定位间断。");
        int legs = 0;
        foreach (var id in PotRoutes.Hashes.Keys)
        {
            var path = PotRoutes.Resolve(Path.Combine(AppContext.BaseDirectory, "Assets", "routes"), id);
            var nodes = SeatRoute.Read(path, "万叶");
            var catalog = new SeatTeleportCatalog(AppContext.BaseDirectory);
            var teleports = nodes.Where(n => n.Type == "teleport").ToDictionary(n => n.Id,
                n => catalog.Resolve(n.Point, n.Action == "force_tp"));
            var map = new NavigationMap(nodes, teleports);
            static WorldPoint Rotate(WorldPoint p) => new(12000 - p.Y, p.X - 8000);
            var transformed = nodes.Select(v => v with { Id = v.Id + 700, Point = Rotate(v.Point) }).ToArray();
            var shiftedMap = new NavigationMap(transformed, teleports.ToDictionary(p => p.Key + 700,
                p => p.Value with { Marker = Rotate(p.Value.Marker), Arrival = Rotate(p.Value.Arrival) }));
            WorldPoint? last = null;
            foreach (var (node, index) in nodes.Select((node, index) => (node, index)))
            {
                if (node.Type == "teleport") { last = teleports[node.Id].Arrival; continue; }
                if (node.Type == "orientation") continue;
                var course = map.Controller(index)!;
                if (course.Segment.Start != last || course.Segment.End != node.Point)
                    throw new InvalidDataException($"{id} 线节点 {node.Id} 未使用文件中的原始线段。");
                var rotated = shiftedMap.Controller(index)!;
                if (rotated.Segment.Start != Rotate(course.Segment.Start) || rotated.Segment.End != Rotate(node.Point))
                    throw new InvalidDataException("平移、旋转、重新编号后线路被改写。");
                if (course.Segment.Start.DistanceTo(node.Point) > 1)
                {
                    foreach (int i in new[] { 0, 1, 2, 3 })
                    {
                        var p = course.Segment.Ahead(course.Segment.Start, 1 + i * 1.7);
                        p = new(p.X + 2.2, p.Y - i * .7);
                        var original = course.Follow(new(p, 0, SeatMotion.Normal), 9, 190 * i, true);
                        var changed = rotated.Follow(new(Rotate(p), 90, SeatMotion.Normal), 9, 190 * i, true);
                        if (Math.Abs(SeatVision.AngleDifference(changed, original + 90)) > .001)
                            throw new InvalidDataException("变换坐标后跟线控制不一致。");
                    }
                }
                last = node.Point;
                legs++;
            }
        }
        Console.WriteLine($"Original route endpoints: {legs} movement legs across {PotRoutes.Hashes.Count} files passed.");
        var a = new SeatWaypoint(1, new(40, 0), "path", "dash", "", "", 0, []);
        var b = a with { Id = 2, Point = new(0, 0) };
        var c = b with { Id = 3, Point = new(-10, 0) };
        var shortWalk = b with { Mode = "walk" };
        var corner = new RouteCourse(new(new(3, 0), b.Point, 1.6));
        var exitLeg = c with { Point = new(8, 16) };
        if (!corner.AtShortCorner(shortWalk, exitLeg, new(1.55, .1), new(1.5, .1)) ||
            corner.AtShortCorner(shortWalk, exitLeg with { Curve = new(new(1, 2), new(2, 1), []) },
                new(1.55, .1), new(1.5, .1)) ||
            corner.AtShortCorner(shortWalk with { Type = "target" }, exitLeg, new(1.5, 0), new(1.5, 0)) ||
            corner.AtShortCorner(shortWalk with { Action = "log_output" }, exitLeg, new(1.5, 0), new(1.5, 0)) ||
            corner.AtShortCorner(shortWalk with { SyncPoint = "wait" }, exitLeg, new(1.5, 0), new(1.5, 0)) ||
            corner.AtShortCorner(shortWalk, null, new(1.5, 0), new(1.5, 0)) ||
            corner.AtShortCorner(shortWalk, exitLeg, new(1.4, .8), new(1.4, .8)) ||
            corner.AtShortCorner(shortWalk, exitLeg, new(1.4, 0), new(1.74, 0)))
            throw new InvalidDataException("短段停滞放行必须保留目标、同步点和动作点。");
        var projection = new RouteProjection([a with { Type = "teleport" }, b,
            b with { Type = "orientation" }, c, a with { Type = "teleport" }, b], 1, false, a.Point, reviewed: false);
        var beforeMove = projection.ProjectRoute(new(25, 2), .5, 0);
        projection.Observe(null, new(26, 0), .5, 0);
        projection.Observe(null, new(29, 0), .5, 0);
        projection.Observe(null, new(8, 5), .5, 0);
        if (projection.Passed != new WorldPoint(26, 0))
            throw new InvalidDataException("灰色进度受回退或偏离影响。");
        projection.ConfirmArrival(2);
        if (projection.Passed != b.Point) throw new InvalidDataException("到达未完成灰色线段。");
        projection.Advance(4);
        if (projection.Passed != null) throw new InvalidDataException("进度提前跨过节点。");
        var afterMove = projection.ProjectRoute(new(25, 5), .5, 0);
        if (beforeMove.Length != 3 || afterMove.Length != 3 || beforeMove[0].X != 138 ||
            beforeMove[1].X != 218 || beforeMove[2].X != 238 ||
            beforeMove.Where((p,i) => p.X != afterMove[i].X || p.Y + 6 != afterMove[i].Y).Any())
            throw new InvalidDataException("横向偏离后原路线投影被截断、弯折或跨传送点。");
        var anchors = new Dictionary<int, SeatTeleportPoint> { [a.Id] = new("", "", a.Point, new(39,1)) };
        var line = new NavigationMap([a, b, c], anchors).Controller(1)!;
        var file = SeatRoute.ReadFileRoute("""
            {"info":{},"positions":[{"id":1,"type":"teleport","move_mode":"walk","x":40,"y":0},
            {"id":2,"type":"orientation","move_mode":"walk","x":12,"y":0,"action":"combat_script",
             "action_params":"万叶 keydown(W),wait(0.5),keyup(W)"},
            {"id":3,"type":"path","move_mode":"walk","x":0,"y":0}]}
            """u8.ToArray(), "", out _);
        var namedMap = new NavigationMap(file, anchors);
        var executed = file[1] with { Commands = SeatRoute.Compile(file[1].Strategy!, "万叶", file: true,
            team: new HashSet<string> { "万叶" }) };
        if (!MovesCamera(executed.Commands) || namedMap.Controller(2)!.ScriptedEntry ||
            !namedMap.Controller(2, RouteCourse.MovesOrigin(executed))!.ScriptedEntry ||
            namedMap.Controller(2, false)!.ScriptedEntry || namedMap.Segment(2)!.Value.Start != new WorldPoint(39, 1))
            throw new InvalidDataException("具名策略位移或固定导航线错误。");
        if (!line.RollingCorner(b, c with { Point = new(0, 10) }) ||
            line.RollingCorner(b with { Action = "combat_script" }, c) ||
            line.RollingCorner(b with { SyncPoint = "wait" }, c) ||
            line.RollingCorner(b, c with { Mode = "fly" }) || line.RollingCorner(b, a) ||
            line.Segment.Start != a.Point || !line.Straight(b, c) ||
            line.Straight(b, c with { Point = new(-10, 1) }) ||
            line.Straight(b, c with { Point = new(0, 10) }) ||
            line.Straight(b, c with { Mode = "jump" }) ||
            line.Straight(b with { Action = "combat_script" }, c) ||
            line.Straight(b with { SyncPoint = "wait" }, c) ||
            line.Bearing(new(3, .2), 20) != 0 ||
            new NavigationMap([a, c with { Type = "orientation" }, b], anchors).Controller(2)!.Segment.Start != a.Point ||
            new NavigationMap([a, c with { Type = "orientation", Commands = [new("keydown", "W"), new("keyup","W")] }, b],
                anchors).Controller(2) is not { ScriptedEntry: true, Segment.Start.X: 40 } ||
            new NavigationMap([a with { Type = "teleport" }, b], anchors).Controller(1)!.Segment.Start != new WorldPoint(39, 1))
            throw new InvalidDataException("路线转角、动作或传送落点改变了当前线段。");

        // 07: a climb at the jump node, then an arrow pointing almost
        // perpendicular to the target. Never use the ledge as a new origin.
        var jump = a with { Point = new(2764.3418, 9410.7949), Mode = "jump" };
        var goal = b with { Point = new(2765.5996, 9403.0137), Type = "target" };
        var ledge = new WorldPoint(2767.1, 9412.3);
        var west = new NavigationMap([jump, goal], anchors).Controller(1)!;
        var lamp = new RouteCourse(new(new(2661.71, 9454.07), new(2665.95,9440.75), 1.6), incoming: 38);
        if (lamp.ContactCorrection(new(2661.5,9454.5)) is not (>= 170 and <= 180) ||
            lamp.ContactCorrection(new(2665.95,9440.75)) != null ||
            lamp.ContactCorrection(new(2668,9454.5)) != null ||
            line.ContactCorrection(new(30,0)) != null)
            throw new InvalidDataException("受阻纠偏未受原线和转角约束。");
        var blocked = new Pose(new(2660.9,9454.5), 107, SeatMotion.Normal, 110);
        if (!lamp.ContactAligned(blocked, 0) || lamp.ContactAligned(blocked, 90) ||
            lamp.ContactAligned(blocked with { WaitMs = 100 }, 0) ||
            lamp.ContactAligned(blocked with { Forward = 210, Arrow = 210 }, 0))
            throw new InvalidDataException("贴墙方向未同时核对按键、箭头和当前路线。");
        var drift = new Pose(ledge, 45, SeatMotion.Normal, 160);
        double aim = west.Bearing(ledge, 5);
        if (west.Segment.Start != jump.Point || west.Landed(SeatMotion.Climbing) ||
            !west.Landed(SeatMotion.Normal) || west.Landed(SeatMotion.Normal) ||
            west.LostHeading(drift, true, aim, 0) || west.LostHeading(drift, true, aim, 180) ||
            west.LostHeading(drift with { WaitMs = 240 }, true, aim, 420) ||
            west.LostHeading(drift, true, aim, 500) || west.LostHeading(drift, true, aim, 700) ||
            west.LostHeading(drift, true, aim, 810) || !west.LostHeading(drift, true, aim, 910) || west.LostHeading(drift, false, aim, 980))
            throw new InvalidDataException("翻墙后未重新确认方向，或把定位间断当成了连续偏航。");

        // DEV 07: the measured first turn was about 70 degrees for a 151
        // degree command. At the fifth point the same approach ran into crates.
        foreach (var (from, goalPoint, initial) in new (WorldPoint, WorldPoint, double)[]
        {
            (new(2787,9452), new(2792.1895,9459.0771), 25),
            (new(2805,9462), new(2801.7422,9463.4063), 185)
        })
        {
            double desired = TargetHeading(from,goalPoint);
            double distance = from.DistanceTo(goalPoint);
            var (chord, trim) = RouteCourse.Select(desired,initial,distance,null,false);
            double actual = initial + chord + trim * 70 / 151;
            if (Math.Abs(trim) > 22.5 || distance < 4 && trim != 0 ||
                Math.Abs(SeatVision.AngleDifference(desired,actual)) > 18)
                throw new InvalidDataException("07 起步或短距离反向接近仍依赖大幅转镜。");
        }
        foreach (int side in new[] { -1, 1 })
        {
            var path = new RouteSegment(new(60,0), new(0,0), 1.6);
            var adaptive = new RouteCourse(path);
            Pose At(double x, double y) => new(new(x, side * y), 0, SeatMotion.Normal, 0);
            adaptive.Follow(At(58, 3), 10, 0, true);
            var returning = adaptive.Follow(At(56, 2), 10, 200, true);
            var widening = adaptive.Follow(At(54, 3), 10, 400, true);
            if (side * returning <= 0 || Math.Abs(returning) >= Math.Abs(adaptive.Bearing(At(56,2).Point,10)) ||
                Math.Abs(widening) <= Math.Abs(adaptive.Bearing(At(54,3).Point,10)) ||
                adaptive.Follow(At(53, 2) with { WaitMs = 350 }, 10, 600, true) != adaptive.Bearing(At(53,2).Point,10))
                throw new InvalidDataException("持续跟线未随偏移趋势收放修正或沿用了中断前位移。");
            var dynamicTrack = new GroundTrack(path, followFile: true);
            for (int sample = 0; sample < 25; sample++)
                if (dynamicTrack.NeedsCorrection(At(58 - sample, 5 - sample * .15).Point, sample * 100, 11))
                    throw new InvalidDataException("角色正向前收敛时中断了移动。");
        }
        int arcs = 0;
        foreach (var speed in new[] { 4d, 8d, 15d })
        foreach (int turn in new[] { -90, -45, -30, -10, 0, 10, 30, 45, 90 })
        foreach (double remaining in new[] { 1.5, 2.2, 3, 6 })
        {
            var (sin, cos) = Math.SinCos(turn * Math.PI / 180);
            var nextArc = c with { Point = new(-10 * cos, -10 * sin) };
            var arcPose = new Pose(new(remaining, 0), 0, SeatMotion.Normal);
            double heading = line.CurveBearing(0, arcPose, speed, 1.35, b, nextArc);
            bool expected = turn != 0 && Math.Abs(turn) <= 45 && remaining < Math.Clamp(speed * .55, 3.5, 9);
            if (expected != (heading != 0) || heading * turn < 0 ||
                Math.Abs(Math.Sin(heading * Math.PI / 180) * remaining) > 1.35 * .75 + .0001 ||
                line.CurveBearing(0, arcPose, speed, 1.35, b with { Action = "combat_script" }, nextArc) != 0 ||
                line.CurveBearing(0, arcPose, speed, 1.35, b, nextArc with { Mode = "jump" }) != 0 ||
                line.CurveBearing(0, arcPose with { WaitMs = 80 }, speed, 1.35, b, nextArc) != 0)
                throw new InvalidDataException("曲线跟随越过原节点、动作点或急转弯。");
            arcs++;
        }
        Console.WriteLine($"Polyline approach: {arcs} turn / speed / distance combinations passed.");
        var stale = new Pose(new(10,0), 0, SeatMotion.Normal, 90);
        if (line.LostHeading(stale, true, 0, 0) || line.LostHeading(stale, true, 0, 180) ||
            line.LostHeading(stale with { Point = new(8.7,0) }, true, 0, 420))
            throw new InvalidDataException("实际位移正确时被滞后的方向箭头打断。");
        var glide = new AirTrack(new(3041.1113,9391.1825), new(3025.7451,9384.5029));
        var airborne = new Pose(new(3041,9391), 60, SeatMotion.Flying, 15);
        if (glide.StartTrim(airborne) is < 7 or > 11 || glide.StartTrim(airborne) != 0)
            throw new InvalidDataException("连续滑翔时未在本段起步校正余角或重复转向。");
        var approach = new RouteSegment(new(3041.1113,9391.1825), new(3025.7451,9384.5029), 1.6);
        var finalGlide = new AirTrack(approach.Start, approach.End, landing: true);
        var sidePass = airborne with { Point = new(3030,9386), Arrow = 0 };
        if (finalGlide.LandingTrim(new(3033,9386), sidePass with { WaitMs = 250 }, 320) != 0 ||
            finalGlide.LandingTrim(new(3033,9386), sidePass with { Arrow = 45 }, 360) != 0 ||
            finalGlide.LandingTrim(new(3033,9386), sidePass, 400) != 15 ||
            finalGlide.LandingTrim(new(3033,9386), sidePass, 500) != 0 ||
            finalGlide.LandingTrim(new(3033,9386), sidePass with { Point = new(3030,9385) }, 950) != 0)
            throw new InvalidDataException("接近落点时未按连续实测位移约束滑翔微调。");
        var underLip = new RouteCourse.WallTraversal();
        var under = Sample(SeatMotion.Climbing,3027,9386,330);
        if (!underLip.HoldUp(under, 0) || underLip.TrimWall(under, approach, 0, true) != null ||
            underLip.TrimWall(under, approach, 4600, true) != "D")
            throw new InvalidDataException("停在落点下方未向落点沿墙微调。");
        var measured = new ArrowReference();
        measured.Reset(5);
        if (measured.Observe(new(0,0),0,10) || measured.Observe(new(0,-2),90,120,90) ||
            !measured.Observe(new(0,-4),90,260,90) || measured.Forward != 0)
            throw new InvalidDataException("换键时使用了上一段位移，或把侧向移动误作镜头方向。");

        // Exercise arbitrary headings between the eight key directions. Feed
        // each correction back through mouse quantization and noisy fixes.
        double worst = 0;
        int runs = 0;
        for (int degrees = 0; degrees < 360; degrees += 5)
        foreach (var speed in new[] { 4d, 8, 12, 16 })
        foreach (var sensitivity in new[] { 4.7, 4.8, 4.9, 6.6, 9, 10.65, 12 })
        foreach (var side in new[] { -1, 0, 1 })
        {
            double rad = degrees * Math.PI / 180;
            double x = Math.Cos(rad), y = Math.Sin(rad);
            var start = new WorldPoint(60*x, 60*y);
            var track = new RouteCourse(new(start, new(0, 0), 1.6));
            var point = new WorldPoint(start.X - side*y, start.Y + side*x);
            var camera = new ArrowReference();
            camera.Reset(degrees + 103);
            double actual = degrees + 103;
            int turns = 0;
            double? held = null;
            for (int frame = 0; frame < 200 && point.DistanceTo(new(0,0)) > 1.35; frame++)
            {
                double noise = .18 * Math.Sin(frame * 1.7);
                var fix = new WorldPoint(point.X + y*noise, point.Y - x*noise);
                var sample = new Pose(fix, camera.Forward, SeatMotion.Normal, actual + held,
                    VerifiedForward: held.HasValue && !camera.NeedsConfirmation);
                var (chord, trim) = RouteCourse.Select(track.Follow(sample, speed, frame * 100, held.HasValue,
                    ground: !camera.NeedsConfirmation), camera.Forward!.Value,
                    point.DistanceTo(new(0,0)), held, camera.NeedsConfirmation);
                held = chord;
                if (trim != 0)
                {
                    actual += camera.Plan(trim, now: frame * 100, routeTrim: true) / sensitivity;
                    turns++;
                }
                double heading = (actual + chord) * Math.PI / 180;
                point = new(point.X - .1*speed*Math.Cos(heading), point.Y - .1*speed*Math.Sin(heading));
                camera.Observe(point, actual + chord, 100 * frame + 90, chord);
                worst = Math.Max(worst, track.Segment.Offset(point));
            }
            if (point.DistanceTo(new(0,0)) > 1.35 || turns > 5 || worst > 1.35)
                throw new InvalidDataException($"直线航向回归失败，方向 {degrees}，速度 {speed}，灵敏度 {sensitivity}，侧偏 {side}，转向 {turns}，最大偏移 {worst:F2}");
            runs++;
        }
        Console.WriteLine($"Route segments: {runs} simulated straight runs, peak offset {worst:F2}. Corners, actions, lost fixes and climb passed.");
    }

    private static void VerifyAuthoredCurve()
    {
        const string json = """
            {"info":{"map_name":"Teyvat"},"positions":[
              {"id":1,"x":0,"y":0,"type":"teleport","move_mode":"walk","soullink_layer":"cave"},
              {"id":2,"x":40,"y":0,"type":"target","move_mode":"walk","action":"log_output","action_params":"finish",
               "soullink_layer":"cave","soullink_curve":[{"x":0,"y":24},{"x":0,"y":24}]}]}
            """;
        static SeatWaypoint[] Read(string route) =>
            SeatRoute.ReadFileRoute(System.Text.Encoding.UTF8.GetBytes(route), "万叶", out _);
        var nodes = Read(json);
        var anchors = new Dictionary<int, SeatTeleportPoint> { [1] = new("", "", new(0,0), new(0,0)) };
        var map = new NavigationMap(nodes, anchors);
        var course = map.Controller(1)!;
        var mid = new WorldPoint(20,18);
        var leg = course.Segment;
        var bend = nodes[1] with { Type = "path", Mode = "run", Action = "", RouteLog = null };
        var plain = bend with { Curve = null };
        var line = new RouteCourse(leg with { Curve = null });
        var next = plain with { Id = 3, Point = new(80, 0) };
        var curvedNext = next with { Curve = bend.Curve };
        if (!line.Straight(plain, next) || line.Straight(plain with { LandingDelay = 1 }, next) ||
            course.Straight(bend, next) || line.Straight(plain, curvedNext) ||
            course.RollingCorner(bend, next) || line.RollingCorner(plain, curvedNext) ||
            RouteHorizon.Read([plain, curvedNext], 0) != null || PreviewDistance([plain, curvedNext], 0) != 0 ||
            MavuikaTravel.Eligible(bend, course) || MavuikaTravel.StraightRun([plain, curvedNext], 0, line) != 0 ||
            WalkingLeg.Plan(plain, curvedNext, false, false).StayMounted ||
            WalkingLeg.Plan(bend, next, false, false).Ride)
            throw new InvalidDataException("曲线或落地等待被当成普通直线连续通过。");
        var overlay = new RouteProjection(nodes, 1, false, default(WorldPoint), reviewed:false, navigationMap:map);
        var projected = overlay.ProjectRoute(default, 1, 0);
        if (nodes.Length != 2 || nodes[1].Action != "log_output" || nodes[1].Curve == null ||
            leg.Offset(mid) > .01 || leg.Offset(new(20,0)) < 10 ||
            leg.Ahead(mid, 4).X < 23 || leg.Ahead(mid, 200) != nodes[1].Point ||
            Math.Abs(SeatVision.AngleDifference(course.Bearing(default, 4), TargetHeading(default,new(0,1)))) > 12 ||
            new GroundTrack(leg,true).NeedsCorrection(mid, 5000) ||
            overlay.ActiveSegment?.Curve != leg.Curve || projected.Length != 33 ||
            projected[16] != RouteProjection.Project(default, mid, 1, 0))
            throw new InvalidDataException("手绘曲线的原始节点、动作、转向或偏航投影不一致。");
        var multi = Read(json.Replace("\"soullink_curve\":", """
            "soullink_bends":[{"x":10,"y":8,"in":{"x":-3,"y":0},"out":{"x":3,"y":0}},
                              {"x":28,"y":-6,"in":{"x":-4,"y":0},"out":{"x":4,"y":0}}],"soullink_curve":
            """));
        var multiLeg = new NavigationMap(multi, anchors).Segment(1)!.Value;
        if (multi.Length != 2 || multi[1].Curve?.Bends.Length != 2 ||
            multiLeg.Offset(new(10,8)) > .001 || multiLeg.Offset(new(28,-6)) > .001 ||
            multiLeg.Along(new(10,8)) >= multiLeg.Along(new(28,-6)) || multiLeg.End != nodes[1].Point)
            throw new InvalidDataException("多弯曲线丢失形状或改变了路线节点。");
        anchors[1] = anchors[1] with { Arrival = new(2, 1) };
        var shifted = new NavigationMap(nodes, anchors).Segment(1)!.Value;
        if (shifted.Start != new WorldPoint(2,1) || shifted.Offset(shifted.Start) > .01)
            throw new InvalidDataException("曲线没有使用实际传送落点。");
        foreach (var invalid in new[] { json.Replace("24", "1e500"), json.Replace("target", "teleport"),
            json.Replace("walk", "fly"), json.Replace("cave\",\"soullink_curve", "other\",\"soullink_curve") })
        {
            try { Read(invalid); }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { continue; }
            throw new InvalidDataException("无效曲线被接受。");
        }
    }
}
