using System.Numerics;
using Triangle = SoulLink.CoopSeat.NavSurface.Triangle;

namespace SoulLink.CoopSeat;

internal static class NavScriptTests
{
    internal static void Run()
    {
        const string actor = "";
        static Triangle[] Floor(float a, float b, float z) => [
            new(new(a, -3, z), new(b, -3, z), new(b, 3, z)),
            new(new(a, -3, z), new(b, 3, z), new(a, 3, z))];
        Triangle[] floor = Floor(-2, 20, 0);
        var map = new NavSurface(floor);
        var wall = new NavSurface([.. floor, new(new(2, -1, 0), new(2, 1, 0), new(2, 0, 3))]);
        var file = """
            {"info":{},"positions":[
              {"id":1,"type":"teleport","move_mode":"walk","x":0,"y":0},
              {"id":2,"type":"orientation","move_mode":"dash","x":40,"y":0,"action":"combat_script",
                "action_params":"keydown(w),wait(0.3),dash,keyup(w),wait(1.5)"},
              {"id":3,"type":"target","move_mode":"walk","x":0,"y":0,"action":"combat_script",
                "action_params":"万叶 jump;迪希雅 attack(0.05),keypress(E),wait(0.1),keypress(E);wait(0.5)"},
              {"id":4,"type":"orientation","move_mode":"walk","x":40,"y":0,"action":"combat_script",
                "action_params":"wait(0.2)"},
              {"id":5,"type":"path","move_mode":"fly","x":40,"y":0,"action":"stop_flying"},
              {"id":6,"type":"target","move_mode":"walk","x":6,"y":0},
              {"id":7,"type":"target","move_mode":"walk","x":4,"y":0,"action":"combat_script",
                "action_params":"琴 jump"},
              {"id":8,"type":"target","move_mode":"walk","x":4,"y":0,"action":"combat_script",
                "action_params":"attack(0.05),keypress(E),wait(0.1),keypress(E);wait(0.5)"},
              {"id":9,"type":"orientation","move_mode":"walk","x":40,"y":0,"action":"combat_script",
                "action_params":"琴 jump;通用角色 keydown(w);wait(0.3);迪希雅 e;当前角色 dash;通用 keyup(w),wait(1.5)"}
            ]}
            """u8.ToArray();
        var nodes = SeatRoute.ParseFile(file, actor, out _, null);

        static void Reject(Action test)
        {
            try { test(); }
            catch (Exception e) when (e is InvalidDataException or NavCollisionException or NotSupportedException) { return; }
            throw new InvalidDataException("脚本复验未拒绝未建模动作或篡改。");
        }
        NavLeg[] RoundTrip(int i)
        {
            var next = nodes.ElementAtOrDefault(i + 1);
            var legs = NavScript.Build(map, nodes[i], next, default);
            NavScript.Check(map, nodes[i], next, default, legs);
            return legs.ToArray();
        }

        var run = RoundTrip(1);
        if (run[0] is not { Motion: NavMotion.Face, DurationMs: 500 } ||
            run[0].Points[^1] != Vector3.Zero ||
            run.Where(l => l.ActionIndex == 1).Sum(l => l.DurationMs) != 300 ||
            run.Where(l => l.ActionIndex == 2).Sum(l => l.DurationMs) != 200 ||
            run[^1] is not { ActionIndex: 4, Motion: NavMotion.Wait, DurationMs: 1500 } ||
            MathF.Abs(run[^1].Points[^1].X - 3.346f) > .001f ||
            run.Where(l => l.Motion == NavMotion.Ground).Any(l => l.Uncertainty == null))
            throw new InvalidDataException("朝向、持续前进、冲刺或松开等待的时序错误。");
        Reject(() => NavScript.Build(wall, nodes[1], nodes[2], default));
        Reject(() => NavScript.Check(wall, nodes[1], nodes[2], default, run));
        Reject(() => NavScript.Check(map, nodes[1], nodes[2], default, run[..^1]));
        var moved = run[2];
        var tampered = run.ToArray();
        tampered[2] = moved with { Points = [moved.Points[0], new(.8f, .2f, 0), moved.Points[^1]] };
        Reject(() => NavScript.Check(map, nodes[1], nodes[2], default, tampered));

        // One 300 ms wait under W crosses a riser. The three sub-legs must
        // share that interval and preserve its single source command.
        var stair = new NavSurface([.. Floor(-2, .9f, 0), .. Floor(.9f, 20, .15f)]);
        var steps = NavScript.Build(stair, nodes[1], nodes[2], default).ToArray();
        NavScript.Check(stair, nodes[1], nodes[2], default, steps);
        int step = Array.FindIndex(steps, l => l.Motion == NavMotion.Step);
        if (step < 0 || steps[step].ActionIndex != 1 ||
            steps.Where(l => l.ActionIndex == 1).Sum(l => l.DurationMs) != 300)
            throw new InvalidDataException("跨踏面改变了前进输入时长。");
        steps[step] = steps[step] with { DurationMs = 300 };
        Reject(() => NavScript.Check(stair, nodes[1], nodes[2], default, steps));

        var pulses = nodes[1] with { Commands = SeatRoute.Compile(
            "keydown(w),wait(0.3),dash,wait(0.4),dash,wait(1),dash,keyup(w),wait(0.7)", actor, file: true) };
        var pulsesSaved = NavScript.Build(map, pulses, null, default);
        NavScript.Check(map, pulses, null, default, pulsesSaved);
        if (pulsesSaved.Sum(l => l.DurationMs) != 3500 ||
            pulsesSaved.Count(l => l.Command is { Name: "mousehold", Key: "right" }) != 3 ||
            MathF.Abs(pulsesSaved[^1].Points[^1].X - 14.614f) > .001f)
            throw new InvalidDataException("多次冲刺的前进时序错误。");

        var common = RoundTrip(2);
        var named = RoundTrip(6);
        var mixedRun = RoundTrip(8);
        if (common is not [{ Motion: NavMotion.Wait, DurationMs: 500, AvatarBranchOnly: false, Uncertainty: null }] ||
            named is not [{ ActionIndex: 0, Command: null, AvatarBranchOnly: true, DurationMs: 0, Uncertainty: null }] ||
            !mixedRun.Select(l => (l.Command, l.DurationMs)).SequenceEqual(run.Select(l => (l.Command, l.DurationMs))) ||
            !mixedRun.SelectMany(l => l.Points).SequenceEqual(run.SelectMany(l => l.Points)))
            throw new InvalidDataException("具名策略混入通用动作、丢失命令或缺少纯具名标记。");
        Reject(() => NavScript.Check(map, nodes[6], nodes[7], default, []));
        Reject(() => NavScript.Check(map, nodes[6], nodes[7], default,
            [named[0] with { AvatarBranchOnly = false }]));
        Reject(() => NavScript.Check(map, nodes[2], nodes[3], default,
            [common[0] with { AvatarBranchOnly = true }]));
        foreach (var name in new[] { "迪希雅", "琴", "万叶", "其他角色" })
        {
            // Even a caller holding executor-specific nodes cannot add the
            // selected skill or consume a named jump to open a passage.
            var selected = SeatRoute.ParseFile(file, name, out _, null);
            NavScript.Check(map, selected[2], selected[3], default, common);
            NavScript.Check(map, selected[6], selected[7], default, named);
            NavScript.Check(map, selected[8], null, default, mixedRun);
            var chosen = NavScript.Build(map, selected[2], selected[3], default);
            NavScript.Check(map, nodes[2], nodes[3], default, chosen);
            if (name == "琴" && selected[6].Commands is not [{ Key: "SPACE" }])
                throw new InvalidDataException("三维解析改变了原执行器的角色动作。");
        }
        var skill = RoundTrip(7);
        if (!skill.Select(l => l.Command).SequenceEqual(nodes[7].Commands.Select(c => (SeatCommand?)c)) ||
            !skill.Select(l => l.DurationMs).SequenceEqual(new int?[] { 200, 32, 100, 32, 500 }) ||
            skill.Any(l => l.Uncertainty == null || l.Points[^1] != Vector3.Zero))
            throw new InvalidDataException("战斗输入、角色分支或局部位移不确定性丢失。");
        var first = skill[0];
        foreach (var bad in new[] { first with { DurationMs = 50 }, first with { Command = null },
            first with { ActionIndex = 1 }, first with { Uncertainty = null }, first with { Motion = NavMotion.Glide } })
        {
            skill[0] = bad;
            Reject(() => NavScript.Check(map, nodes[7], nodes[8], default, skill));
        }
        if (RoundTrip(3) is not [{ Motion: NavMotion.Wait, DurationMs: 200 }, { Motion: NavMotion.Face }])
            throw new InvalidDataException("直飞前朝向顺序错误。");
        Reject(() => NavScript.Build(map, nodes[4], null, default));
        Reject(() => NavScript.Build(map, nodes[6], null, new(0, 0, 3)));
        foreach (var c in new SeatCommand[] { new("keypress", "SPACE"), new("hold", "E", 1000),
            new("keydown", "W"), new("click", "right"), new("unknown") })
            Reject(() => NavScript.Build(map, nodes[1] with { Commands = [c] }, null, default));
    }
}
