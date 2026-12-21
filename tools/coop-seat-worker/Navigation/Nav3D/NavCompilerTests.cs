using System.Numerics;
using System.Text.Json;
using Triangle = SoulLink.CoopSeat.NavSurface.Triangle;

namespace SoulLink.CoopSeat;

internal static class NavCompilerTests
{
    internal static void Run()
    {
        var catalog = new NavAnchorCatalog("""
            {"data":[{"mapName":"Teyvat","points":[
              {"type":"TeleportWaypoint","country":"A","position":[1,77,1],"tranPosition":[0,0,0]},
              {"type":"TeleportWaypoint","country":"A","position":[1,43,30],"tranPosition":[0,5,0]}]}]}
            """u8.ToArray());
        var nodes = SeatRoute.ReadFileRoute("""
            {"info":{},"positions":[
              {"id":1,"type":"teleport","move_mode":"walk","x":1,"y":1},
              {"id":3,"type":"path","move_mode":"run","x":4,"y":0},
              {"id":6,"type":"orientation","move_mode":"walk","x":100,"y":40,
               "action":"combat_script","action_params":"wait(0.4)"},
              {"id":7,"type":"target","move_mode":"walk","x":4,"y":0},
              {"id":11,"type":"teleport","move_mode":"walk","x":30,"y":1},
              {"id":14,"type":"target","move_mode":"dash","x":4,"y":0}]}
            """u8.ToArray(), "", out _);
        static Triangle[] Ramp(float a, float b, float z, float end)
        {
            Vector3 p = new(a, -2, z), q = new(b, -2, end), r = new(b, 2, end), s = new(a, 2, z);
            return [new(p, q, r), new(p, r, s)];
        }
        Triangle[] faces = [.. Ramp(-1, 1, 0, 0), .. Ramp(1, 3, 0, 1), .. Ramp(3, 5, 1, 1),
                            .. Ramp(-1, 5, 5, 5)];
        var map = new NavSurface(faces);
        var compiler = new NavCompiler(catalog, map, .05f);
        var route = compiler.Compile(nodes);
        if (!route.GroundGeometryComplete) throw new InvalidDataException($"合成地面不连续 {route.FirstBreak}");
        var saved = JsonSerializer.Deserialize<NavRoute>(
            JsonSerializer.SerializeToUtf8Bytes(route, NavOffline.Json), NavOffline.Json)!;
        NavVerifier.CheckComplete(saved, nodes, catalog, map, .05f);
        var first = saved.Sections[0].Geometry!;
        var second = saved.Sections[1].Geometry!;
        if (first.Anchor != Vector3.Zero || first.Legs.Length != 4 ||
            first.Legs[0].Points[^1] != new Vector3(4, 0, 1) ||
            first.Legs[1].Motion != NavMotion.Face ||
            first.Legs[2] is not { Motion: NavMotion.Wait, DurationMs: 400 } ||
            second.Anchor != new Vector3(0, 0, 5) || second.Legs[0].Points[^1].Z != 5)
            throw new InvalidDataException("朝向、等待或再次传送的高度不正确。");

        var tracker = new NavMatcher(first, 9, .04f);
        tracker.Observe(1, Vector2.Zero, 0);
        if (tracker.Observe(3, new(2, 0), 400).Position != new Vector3(2, 0, .5f))
            throw new InvalidDataException("读回的路线无法独立匹配。");
        NavRoute Replace(int index, NavLeg leg)
        {
            var altered = first with { Legs = first.Legs.SetItem(index, leg) };
            return saved with { Sections = saved.Sections.SetItem(0, saved.Sections[0] with { Geometry = altered }) };
        }
        void Reject(NavRoute altered, NavSurface? changed = null)
        {
            try { NavVerifier.CheckComplete(altered, nodes, catalog, changed ?? map, .05f); }
            catch (Exception e) when (e is NavCollisionException or InvalidDataException or NotSupportedException) { return; }
            throw new InvalidDataException("三维复验放过了篡改或断裂的路线。");
        }
        var ground = first.Legs[0];
        Reject(Replace(0, ground with { Points = [first.Anchor, ground.Points[^1]] }));
        Reject(Replace(0, ground with { Points = ground.Points.SetItem(1, new(1, 0, .7f)) }));
        Reject(Replace(0, ground with { Points = ground.Points.SetItem(1, new(1, .1f, 0)) }));
        Reject(Replace(0, ground with { Motion = NavMotion.Glide }));
        Reject(Replace(2, first.Legs[2] with { DurationMs = 0 }));
        Reject(saved with { Sections = [saved.Sections[0]] });
        var wall = new NavSurface([.. faces, new(new(2, -1, 0), new(2, 1, 0), new(2, 0, 3))]);
        Reject(saved, wall);
        var broken = new NavCompiler(catalog, wall, .05f).Compile(nodes);
        NavVerifier.CheckPrefixes(broken, nodes, catalog, wall, .05f);
        Reject(broken, wall);
        if (broken.GroundGeometryComplete || broken.FirstBreak is not { NodeId: 3, Collision.FootAtContact.X: < 2 } ||
            broken.Sections[0].Geometry?.Legs.Length != 0 || broken.Sections[1].Failure != null)
            throw new InvalidDataException("碰撞后错误补线或丢失后续独立传送区段。");
        foreach (string mode in new[] { "unknown", "jump", "fly" })
        {
            var input = nodes.ToArray();
            input[3] = input[3] with { Mode = mode };
            var partial = compiler.Compile(input);
            NavVerifier.CheckPrefixes(partial, input, catalog, map, .05f);
            if (partial.GroundGeometryComplete || partial.FirstBreak?.NodeId != 7 ||
                partial.Sections[0].Geometry?.Legs.Length != 3)
                throw new InvalidDataException("未建模动作被接成了地面或丢失了有效前缀。");
        }
        var script = nodes.ToArray();
        script[2] = script[2] with { Commands = [new("keypress", "SPACE")] };
        if (compiler.Compile(script).FirstBreak?.NodeId != 6)
            throw new InvalidDataException("原始脚本中的跳跃被静默忽略。");
        CheckArrivalGates(catalog, nodes);
        CheckDiagnosticIsolation(catalog, nodes);
    }

    private static void CheckArrivalGates(NavAnchorCatalog catalog, SeatWaypoint[] input)
    {
        var goal = input[1] with { Type = "target" };
        var wait = input[3] with { Commands = [new("wait", A: 750)], Action = "combat_script" };
        SeatWaypoint[] nodes = [input[0], goal, wait];
        var map = new NavSurface([
            new(new(-1, -3, 0), new(6, -3, 0), new(6, 3, 0)),
            new(new(-1, -3, 0), new(6, 3, 0), new(-1, 3, 0)),
            new(new(4, -3, 0), new(4, 3, 0), new(4, 0, 4))]);
        var original = new NavCompiler(catalog, map, .05f).Compile(nodes);
        var probe = NavApproach.Inspect(nodes, original, map).Single();
        if (original.GroundGeometryComplete || original.Sections[0].Geometry!.Legs.Length != 0 ||
            probe.BlockedAt != null || probe.Chain.Length != 2 ||
            probe.Chain[0].Contact is not { } p || p.X >= 4 || probe.Chain[1].Contact != p ||
            probe.Chain[1].Legs[^1] is not { Motion: NavMotion.Wait, DurationMs: 750 })
            throw new InvalidDataException("原到达区间、同点等待或诊断状态错误。");
        void Reject(NavApproach.Segment[] path)
        {
            try { NavApproach.Check(path, nodes, 0, nodes.Length, nodes.Length, default, map); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("候选路径绕过了原节点或来向约束。");
        }
        var a = probe.Chain[0];
        var b = probe.Chain[1];
        Reject([a with { Contact = new(3, 0) }, b]);
        Reject([a with { Contact = new(4.1f, 0) }, b]);
        Reject([a, b with { Contact = new(3.5f, 0) }]);
        Reject([b]);
        var move = input[1] with { Type = "path", Id = 481 };
        var unfinished = NavApproach.BeforeContact(map, move, default, out var hit);
        if (unfinished.Length == 0 || hit == null || unfinished[^1].Points[^1].X >= hit.Hit.FootAtContact.X ||
            unfinished.Any(l => l.NodeId != move.Id || l.Command != null))
            throw new InvalidDataException("未完成移动必须止于碰撞前。");
        if (NavApproach.BeforeContact(map, goal, default, out _).Length != 0)
            throw new InvalidDataException("精确停步不应由截断目的地复验。");
        var renamed = nodes.Select(n => n with { Id = n.Id + 1000 }).ToArray();
        var copy = NavApproach.Inspect(renamed, new NavCompiler(catalog,map,.05f).Compile(renamed), map).Single();
        if (!copy.Chain.SelectMany(s => s.Legs).SelectMany(l => l.Points)
                .SequenceEqual(probe.Chain.SelectMany(s => s.Legs).SelectMany(l => l.Points)))
            throw new InvalidDataException("原节点重新编号改变了几何。");
    }

    private static void CheckDiagnosticIsolation(NavAnchorCatalog catalog, SeatWaypoint[] input)
    {
        var map = new NavSurface([
            new(new(-1, -2, 0), new(2, -2, 0), new(2, 2, 0)),
            new(new(-1, -2, 0), new(2, 2, 0), new(-1, 2, 0)),
            new(new(2, -2, .16f), new(6, -2, .16f), new(6, 2, .16f)),
            new(new(2, -2, .16f), new(6, 2, .16f), new(2, 2, .16f))]);
        var nodes = input[..2];
        var compiled = new NavCompiler(catalog, map, .05f).Compile(nodes);
        var route = JsonSerializer.Deserialize<NavRoute>(
            JsonSerializer.SerializeToUtf8Bytes(compiled, NavOffline.Json), NavOffline.Json)!;
        NavVerifier.CheckPrefixes(route, nodes, catalog, map, .05f);
        var section = route.Sections.Single();
        if (route.GroundGeometryComplete || section.Geometry!.Legs.Length != 0 ||
            section.DiagnosticBreak != null || section.Diagnostic is not { } tentative ||
            !tentative.Legs.Any(l => l.Motion == NavMotion.Step))
            throw new InvalidDataException("未标定跨步混入已核实前缀或未保存诊断轨迹。");
        var forged = tentative with { Legs = [.. tentative.Legs.Select(l => l with { Uncertainty = null })] };
        var promotion = new NavRoute([section with { Geometry = forged, Failure = null, Diagnostic = null }]);
        try { NavVerifier.CheckComplete(promotion, nodes, catalog, map, .05f); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("删除未标定说明即可伪造通过。");
    }
}
