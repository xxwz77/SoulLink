namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyBgiActions()
    {
        string script = "芭芭拉 attack(0.5),charge(0.5),keypress(VK_MBUTTON),keydown(VK_LBUTTON),wait(0.1),keyup(VK_LBUTTON),keypress(VK_ESCAPE),walk(d,0.5),scroll(-2),dash(0.2),jump";
        SeatCommand[] expected = [new("bgi-attack", A: 500), new("bgi-charge", "left", 500), new("click", "middle"),
            new("mousedown", "left"), new("wait", A: 100), new("mouseup", "left"), new("keypress", "ESCAPE"),
            new("hold", "D", 500), new("wheel", A: -240), new("mousehold", "right", 200), new("keypress", "SPACE")];
        if (!SeatRoute.Compile(script, "芭芭拉", file: true).SequenceEqual(expected))
            throw new InvalidDataException("原版 BGI 宏按键、连续普通攻击或重击时长不一致。");
        var team = new HashSet<string>(StringComparer.Ordinal) { "迪希雅", "万叶", "恰斯卡", "罗莎莉亚" };
        var named = SeatRoute.ReadFileRoute("""
            {"info":{},"positions":[{"id":1,"type":"teleport","move_mode":"walk","x":10,"y":5},
              {"id":2,"type":"target","move_mode":"walk","x":13,"y":5,"action":"combat_script",
               "action_params":"万叶 e;通用 wait(0.1);琴 e;迪希雅 e;枫原万叶 e;万叶 wait(0.2)"}]}
            """u8.ToArray(), "", out bool namedParty);
        if (!namedParty || named[1].Strategy is not string raw ||
            SeatRoute.Compile(raw, "迪希雅", file: true, team: team) is not [
                { Name: "strategy-avatar", Key: "万叶" }, { Key: "E" }, { Name: "wait", A: 100 },
                { Name: "strategy-avatar", Key: "迪希雅" }, { Key: "E" },
                { Name: "strategy-avatar", Key: "万叶" }, { Key: "E" }, { Name: "wait", A: 200 }] ||
            SeatRoute.Compile(script, "万叶", file: true, team: team).Length != 0)
            throw new InvalidDataException("队伍筛选改变了文件的顺序、重复角色或通用动作。");
        Reject(() => SeatRoute.Compile("万叶 keydown(W);迪希雅 e", "万叶", file: true, team: team));
        var east = SeatRoute.Read(PotRoutes.Resolve(Path.Combine(AppContext.BaseDirectory, "Assets", "routes"), "08"), "迪希雅");
        var actions = SeatRoute.Compile(east[2].Strategy!, "迪希雅", team: team);
        if (!actions.Where(c => c.Name == "strategy-avatar").Select(c => c.Key).SequenceEqual(["万叶", "迪希雅"]) ||
            actions[^1] is not { Name: "wait", A: 500 } ||
            SeatRoute.Compile(east[5].Strategy!, "万叶", team: team).Length != 0)
            throw new InvalidDataException("08 线队内角色顺序或缺席跳过错误。");
        Console.WriteLine("Team scripts: file order, missing actors, repeated actors, aliases and shared commands passed.");
        Reject(() => SeatRoute.Compile("那维莱特 charge(0.5)", "那维莱特", file: true));
        Reject(() => SeatRoute.Compile("keydown(VK_ESCAPE)", "", file: true));
        Reject(() => SeatRoute.Compile("keypress(F12)", "", file: true));
        Reject(() => SeatRoute.Compile("script(arbitrary)", "", file: true));
        if (SeatRoute.Compile("芭芭拉 charge(0.5);通用 keypress(F)", "琴", file: true) is not [{ Name: "keypress", Key: "F" }] ||
            SeatRoute.Compile("芭芭拉 charge(0.5);万叶 e", "琴", file: true).Length != 0)
            throw new InvalidDataException("未保留原版路线的角色备选分支和通用动作。");
        if (SeatRoute.Compile("枫原万叶 e(wait,hold)", "万叶", file: true) is not [{ Name: "bgi-skill-wait", A: 1000 }] ||
            SeatRoute.Compile("芙宁娜 e(wait)", "芙宁娜", file: true) is not [{ Name: "bgi-skill-wait", A: 0 }] ||
            BgiSkillReadyAt(12000, 10000, 9000, 0) != 19250 ||
            BgiSkillReadyAt(12000, 10000, 9000, 450) != 12700)
            throw new InvalidDataException("等待战技应使用实测冷却或可核对的保守上限，再选择点按或长按。");
        Reject(() => SeatRoute.Compile("纳西妲 e(wait,hold)", "纳西妲", file: true));
        Reject(() => SeatRoute.Compile("万叶 keydown(W),e(wait,hold)", "万叶", file: true));

        var route = SeatRoute.ReadFileRoute("""
            {"info":{},"positions":[
              {"id":1,"type":"teleport","move_mode":"walk","x":10,"y":5},
              {"id":2,"type":"path","move_mode":"walk","x":13,"y":5,"action":"log_output","action_params":"到这个点\n继续"},
              {"id":3,"type":"target","move_mode":"walk","x":16,"y":5,"action":"pick_around","action_params":"2"},
              {"id":4,"type":"target","move_mode":"walk","x":19,"y":5,"action":"use_gadget","action_params":"not_wait"},
              {"id":5,"type":"path","move_mode":"fly","x":22,"y":7,"action":"stop_flying","action_params":"0"}]}
            """u8.ToArray(), "", out bool needsAvatar);
        if (needsAvatar || route[1].RouteLog != "到这个点 继续" || route[1].Commands.Count != 0 ||
            route[2].Commands is not [{ Name: "bgi-pick-around", A: 2 }] ||
            route[3].Commands is not [{ Name: "keypress", Key: "Z" }, { Name: "keypress", Key: "Z" }, { Name: "wait", A: 300 }] ||
            !route[4].LandingDelaySpecified || route[4].LandingDelay != 0 ||
            BgiPickupArcs(2) is not [{ Back: 200, Edge: 545 }, { Edge: 909 }])
            throw new InvalidDataException("原版节点日志、绕圈次数、小道具或零毫秒收翼参数失真。");

        static void Reject(Action run)
        {
            try { run(); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException("未支持或可能发错对象的 BGI 动作被接受。");
        }
    }
}
