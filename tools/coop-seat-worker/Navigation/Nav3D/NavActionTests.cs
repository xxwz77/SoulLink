namespace SoulLink.CoopSeat;

internal static class NavActionTests
{
    internal static void Run()
    {
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidDataException($"三维动作解释错误 · {reason}");
        }

        // Exercise the original parser including aliases, role filtering and
        // the direct-glide pattern. Do not synthesize a flight from its mode.
        var nodes = SeatRoute.ParseFile("""
            {"info":{},"positions":[
              {"id":1,"type":"teleport","move_mode":"walk","x":10,"y":5},
              {"id":2,"type":"orientation","move_mode":"walk","x":30,"y":5,
                "action":"combat_script","action_params":"wait(0.3)"},
              {"id":3,"type":"path","move_mode":"fly","x":30,"y":5,"action":"stop_flying"},
              {"id":4,"type":"target","move_mode":"dash","x":32,"y":5},
              {"id":5,"type":"target","move_mode":"dash","x":32,"y":5,"sync_point_id":"fight_1",
                "action":"combat_script","action_params":"wait(0.5)"},
              {"id":6,"type":"path","move_mode":"fly","x":36,"y":5,"action":"stop_flying","action_params":"0"},
              {"id":7,"type":"path","move_mode":"walk","x":37,"y":5,
                "action":"combat_script","action_params":"琴 jump"},
              {"id":8,"type":"path","move_mode":"jump","x":40,"y":5},
              {"id":9,"type":"orientation","move_mode":"walk","x":42,"y":5,
                "action":"combat_script","action_params":"万叶 e;通用角色 keydown(SPACE),wait(0.12);当前角色 keyup(SPACE);通用 跳跃"}
            ]}
            """u8.ToArray(), "", out bool needsAvatar, null);
        var plans = nodes.Select((n, i) => NavActions.Read(n, nodes.ElementAtOrDefault(i + 1))).ToArray();
        Check(!plans[0].Moves && !plans[1].Moves && plans[1].After.IsEmpty &&
            plans[1].BeforeFacing is [{ Kind: NavActionKind.Wait, DurationMs: 300 }], "直飞前先等待再朝向");
        Check(NavActions.Read(nodes[1], nodes[2] with { DirectGlide = false }) is
            { WaitBeforeFacing: false, After: [{ Kind: NavActionKind.Wait, DurationMs: 300 }] }, "普通朝向后等待");
        Check(plans[4] is { NodeId: 5, SyncPoint: "fight_1", Mode: "dash",
            After: [{ Kind: NavActionKind.Wait, DurationMs: 500 }] }, "同点等待丢失同步或时长");
        Check(needsAvatar && plans[6].SkippedAvatarBranch && plans[6].After.IsEmpty &&
            !plans[8].SkippedAvatarBranch, "具名分支筛选");
        Check(plans[7] is { Mode: "jump", Moves: true, After.IsEmpty: true } &&
            NavActions.Read(nodes[7] with { Mode = "fly" }).After.IsEmpty, "不得从移动模式伪造按键");

        Check(plans[2].After is [{ Kind: NavActionKind.StopFlying }] &&
            plans[2].Landing is { DelayMs: null } missing &&
            missing.InitialInputs(SeatMotion.Flying, true) is [{ Name: "mousehold", Key: "left", A: 65 }] &&
            missing.InitialInputs(SeatMotion.Normal, true).IsEmpty, "直飞默认落地");
        Check(plans[5].Landing is { DelayMs: 0 } zero &&
            zero.InitialInputs(SeatMotion.Climbing, true).IsEmpty &&
            zero.InitialInputs(SeatMotion.Normal, false).IsEmpty &&
            zero.InitialInputs(SeatMotion.Normal, true) is [
                { Name: "keypress", Key: "SPACE" }, { Name: "wait", A: 0 },
                { Name: "keypress", Key: "SPACE" }, { Name: "wait", A: 300 }, { Name: "mousehold", A: 65 }],
            "显式零延时和落地条件");

        var script = plans[8].After;
        Check(!plans[8].Moves && script is [
            { Kind: NavActionKind.KeyDown }, { Kind: NavActionKind.Wait, DurationMs: 120 },
            { Kind: NavActionKind.KeyUp }, { Kind: NavActionKind.KeyPress }], "朝向点动作顺序");
        var down = script[0].Command;
        var tap = script[3].Command;
        var state = NavActions.Space(down, false, NavContact.Ground, false);
        Check(state is { Held: true, Effect: NavSpaceEffect.Jump }, "接地起跳");
        foreach (var command in new[] { script[1].Command, down, tap })
        {
            state = NavActions.Space(command, state.Held, NavContact.Air, true);
            Check(state is { Held: true, Effect: NavSpaceEffect.None }, "等待、长按和重复输入不能开翼");
        }
        state = NavActions.Space(script[2].Command, state.Held, NavContact.Air, true);
        Check(state is { Held: false, Effect: NavSpaceEffect.None }, "松开不产生新动作");
        Check(NavActions.Space(tap, state.Held, NavContact.Air, true) is
            { Held: false, Effect: NavSpaceEffect.OpenWings }, "离地后再次按下开翼");
        Check(NavActions.Space(tap, false, NavContact.Glide, false).Effect == NavSpaceEffect.CloseWings &&
            NavActions.Space(tap, false, NavContact.Climb, false).Effect == NavSpaceEffect.ClimbJump &&
            NavActions.Space(tap, false, NavContact.Unknown, true).Effect == NavSpaceEffect.Unverified &&
            NavActions.Space(tap, false, NavContact.Air, false).Effect == NavSpaceEffect.Unverified,
            "收翼、跳攀和无法确认的空中动作");
        NavScriptTests.Run();
    }
}
