namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyOptionalCorridors()
    {
        // Import the same authored route with and without a single constrained
        // middle leg. Exercise the coordinator/worker JSON boundary as well.
        const string source = """
            {"info":{"map_name":"Teyvat"},"positions":[
              {"id":1,"x":0,"y":0,"type":"teleport","move_mode":"walk"},
              {"id":2,"x":10,"y":0,"type":"path","move_mode":"run"},
              {"id":3,"x":30,"y":0,"type":"path","move_mode":"run",
               "soullink_curve":[{"x":6,"y":4},{"x":-6,"y":4}]},
              {"id":4,"x":70,"y":0,"type":"path","move_mode":"run"},
              {"id":5,"x":90,"y":0,"type":"target","move_mode":"run",
               "action":"log_output","action_params":"end"}]}
            """;
        const string constrained = """
            "x":70,"soullink_corridor":{"left":1,"right":1,
              "widths":[{"t":0.35,"left":4},{"t":0.65,"left":4}],
              "holes":[[{"x":47,"y":-2},{"x":53,"y":-2},{"x":53,"y":2},{"x":47,"y":2}]],
              "rules":[{"side":"left","margin":0.35,"pace":"walk"}]}
            """;
        foreach (bool mixed in new[] {false,true})
        {
            var text = mixed ? source.Replace("\"x\":70", constrained) : source;
            var route = SeatRoute.ReadFileRoute(System.Text.Encoding.UTF8.GetBytes(text), "万叶", out _);
            var payload = System.Text.Json.JsonSerializer.Serialize(route);
            var nodes = System.Text.Json.JsonSerializer.Deserialize<SeatWaypoint[]>(payload)!;
            if (nodes.Length != 5 || nodes.Count(n => n.Corridor != null) != (mixed ? 1 : 0) ||
                !mixed && payload.Contains("\"Corridor\"") ||
                nodes[1].GroundPath(nodes[0].Point, out var first) != null || first != null ||
                nodes[2].GroundPath(nodes[1].Point, out var second) is not { } curve || second != null ||
                Math.Abs(curve.At(curve.Length/2).Y-3) > .01 ||
                nodes[4].GroundPath(nodes[3].Point, out var last) != null || last != null ||
                nodes[4].Point != new WorldPoint(90,0) || nodes[4].RouteLog != "end")
                throw new InvalidDataException("未设置走廊的直线、曲线或目标发生变化。");
            var anchors = new Dictionary<int, SeatTeleportPoint> { [1] = new("", "", default, default) };
            var map = new NavigationMap(nodes, anchors);
            if (map.WithLanding(0, new(0,1)) != map)
                throw new InvalidDataException("未启用走廊的传送首段不应重算。");
            var path = nodes[3].GroundPath(nodes[2].Point, out var plan);
            if (mixed ? plan?.Detoured != true || path == null || path.Samples.Max(p=>p.Y) < 2.35 ||
                        path.Samples[^1] != nodes[3].Point || plan.PaceAt(new(50,3)) != "walk"
                      : plan != null || path != null)
                throw new InvalidDataException("未按路段启用局部走廊，或更改了绕行终点。");
        }
        var start = new SeatWaypoint(1, default, "teleport", "walk", "", "", 0, []);
        var end = new SeatWaypoint(2, new(30,0), "target", "run", "", "", 0, [])
        {
            Corridor = new(5,5,[[new(4,-1),new(6,-1),new(6,1),new(4,1)]])
        };
        var initial = new NavigationMap([start,end],
            new Dictionary<int, SeatTeleportPoint> { [1] = new("", "", default, default) });
        var shifted = initial.WithLanding(0,new(0,2));
        if (shifted.Arrival(0) != new WorldPoint(0,2) || shifted.Segment(1)?.Start != shifted.Arrival(0) ||
            shifted.Segment(1)?.End != end.Point || initial.Arrival(0) != default)
            throw new InvalidDataException("传送实测落点未同步到走廊或改变了原目标。");
        foreach (var unsafeLanding in new WorldPoint[] {new(5,0),new(30.01,0)})
        {
            try
            {
                initial.WithLanding(0,unsafeLanding);
                throw new InvalidOperationException("实测落入禁行区或越过目标后仍能继续移动。");
            }
            catch (InvalidDataException) { }
        }
        Console.WriteLine("Optional corridors: legacy straight, authored curve, mixed detour and target round-trip passed.");
    }

    private static void VerifyForwardControl()
    {
        VerifyOptionalCorridors();
        var anchors = new Dictionary<int, SeatTeleportPoint>();
        SeatWaypoint At(int id, double x) => new(id, new(x,0), "path", "run", "", "", 0, []);
        var route = new[] { At(1,20), At(2,10), At(3,8), At(4,6), At(5,4), At(6,-10) with { Type="target" } };
        int checkedSteps = 0;
        foreach (bool curved in new[] {false,true})
        foreach (double side in new[] {-.6,0,.6})
        {
            var nodes = route.ToArray();
            if (curved)
            {
                nodes[1] = nodes[1] with { Curve = new(new(-3,1),new(3,0),[]) };
                nodes[3] = nodes[3] with { Curve = new(new(-.7,.1),new(.7,.1),[]) };
            }
            var course = new NavigationMap(nodes,anchors).Controller(1)!;
            WorldPoint before = new(12,side), beyond = new(1,side);
            if (!course.AdvanceMeasured(before, beyond, 0) || course.AdditionalPassed != 3 ||
                course.Crossed(before, beyond, 180) != 0 || course.Crossed(before, new(-25,0), 0) != 0 ||
                course.UpcomingTarget(1) is not (>= 21 and < 22) || !course.PastUnconfirmed(beyond))
                throw new InvalidDataException("未逐段确认加速位移或错误接受了异常位移。");

            foreach (var barrier in new[] { nodes[3] with { Type="target" }, nodes[3] with { SyncPoint="hold" },
                nodes[3] with { Action="combat_script" }, nodes[3] with { Commands=[new("wait")] },
                nodes[3] with { Mode="walk" }, nodes[3] with { Mode="dash" }, nodes[3] with { EditorLayer="below" }, nodes[3] with { Mode="jump", Curve=null } })
            {
                var list = nodes.ToArray();
                list[3] = barrier;
                if (new NavigationMap(list,anchors).Controller(1)!.Crossed(before,beyond,0) >= 3)
                    throw new InvalidDataException("跨点越过了动作、地图层或目标边界。");
            }

            foreach (double speed in new double[] {0,4,16,60})
            for (int camera = -180; camera < 180; camera += 5)
            {
                double desired = course.Bearing(beyond,speed);
                var (chord,trim) = RouteCourse.Select(desired,camera,9,null,false);
                if (!course.SafeChord(beyond,camera,desired,2,ref chord,ref trim) ||
                    ProjectMotion(beyond,camera+chord+trim,1).X >= beyond.X)
                    throw new InvalidDataException("已过段尾后给出了反向移动指令。");
                checkedSteps++;
            }
        }

        var straight = new RouteCorridor(4,4,[[new(7,-1),new(9,-1),new(9,1),new(7,1)]]);
        var detour = new NavigationMap([At(1,16), At(2,0) with { Corridor=straight }],anchors).Controller(1)!;
        var plan = detour.Segment.Corridor!;
        double key=0,trimAngle=0;
        if (detour.Segment.Length <= 16 || plan.Allows(new(10,0),new(6,0)) ||
            detour.SafeChord(new(10,0),0,0,3,ref key,ref trimAngle) &&
                !plan.AllowsForward(new(10,0), ProjectMotion(new(10,0),key+trimAngle,3)))
            throw new InvalidDataException("按键离散化后穿过禁行区。");
        Console.WriteLine($"Forward guidance: {checkedSteps} heading checks, multi-point transitions, barriers and corridor keys passed.");
    }
}
