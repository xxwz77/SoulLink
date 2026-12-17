using System.Globalization;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal static partial class SeatRoute
{
    // BGI combat_avatar.json, b18fca33. Normal attacks take precedence.
    // For a skill, reserve the longer cooldown if the last hold is unknown.
    private static class ElementRoster
    {
        internal static readonly IReadOnlyDictionary<string,(string Action, int Cooldown)> Gatherers =
            new Dictionary<string,(string,int)>(StringComparer.Ordinal)
        {
            ["琴"] = ("anemo_collect", 6000),
            ["丽莎"] = ("electro_collect", 0),
            ["芭芭拉"] = ("hydro_collect", 0),
            ["迪卢克"] = ("pyro_collect", 10000),
            ["雷泽"] = ("electro_collect", 10000),
            ["温迪"] = ("anemo_collect", 15000),
            ["香菱"] = ("pyro_collect", 12000),
            ["北斗"] = ("electro_collect", 7500),
            ["行秋"] = ("hydro_collect", 21000),
            ["可莉"] = ("pyro_collect", 0),
            ["菲谢尔"] = ("electro_collect", 25000),
            ["班尼特"] = ("pyro_collect", 5000),
            ["莫娜"] = ("hydro_collect", 0),
            ["砂糖"] = ("anemo_collect", 0),
            ["辛焱"] = ("pyro_collect", 18000),
            ["胡桃"] = ("pyro_collect", 16000),
            ["万叶"] = ("anemo_collect", 9000),
            ["烟绯"] = ("pyro_collect", 0),
            ["宵宫"] = ("pyro_collect", 18000),
            ["托马"] = ("pyro_collect", 15000),
            ["雷电将军"] = ("electro_collect", 10000),
            ["早柚"] = ("anemo_collect", 6000),
            ["珊瑚宫心海"] = ("hydro_collect", 0),
            ["八重神子"] = ("electro_collect", 0),
            ["鹿野院平藏"] = ("anemo_collect", 0),
            ["久岐忍"] = ("electro_collect", 15000),
            ["神里绫人"] = ("hydro_collect", 12000),
            ["妮露"] = ("hydro_collect", 18000),
            ["坎蒂丝"] = ("hydro_collect", 9000),
            ["流浪者"] = ("anemo_collect", 0),
            ["珐露珊"] = ("anemo_collect", 6000),
            ["迪希雅"] = ("pyro_collect", 20000),
            ["琳妮特"] = ("anemo_collect", 12000),
            ["林尼"] = ("pyro_collect", 15000),
            ["那维莱特"] = ("hydro_collect", 0),
            ["芙宁娜"] = ("hydro_collect", 0),
            ["夏沃蕾"] = ("pyro_collect", 15000),
            ["闲云"] = ("anemo_collect", 0),
            ["玛拉妮"] = ("hydro_collect", 0),
            ["蓝砚"] = ("anemo_collect", 0),
            ["梦见月瑞希"] = ("anemo_collect", 0),
            ["瓦雷莎"] = ("electro_collect", 0),
            ["伊法"] = ("anemo_collect", 0),
            ["伊涅芙"] = ("electro_collect", 16000),
            ["爱诺"] = ("hydro_collect", 10000),
            ["少女"] = ("hydro_collect", 0),
            ["尼可"] = ("pyro_collect", 0),
            ["布伦妮"] = ("anemo_collect", 0),
            ["沃雅妮莎"] = ("hydro_collect", 0),
            ["米提亚"] = ("electro_collect", 0),
        };
    }

    internal static bool ElementAction(string action) =>
        action is "hydro_collect" or "electro_collect" or "anemo_collect" or "pyro_collect";

    internal static (string Avatar,int Cooldown) ElementActor(string action, IEnumerable<string> members)
    {
        foreach (var name in members.Select(PotRoutes.AvatarKey))
            if (ElementRoster.Gatherers.TryGetValue(name, out var match) && match.Action == action)
                return (name,match.Cooldown);
        throw new NavigationFailure($"当前队伍没有匹配 {action} 的采集角色。");
    }

    internal static SeatCommand[] GatherCommands(string action, string parameters, string type)
    {
        if (type is not ("path" or "target" or "orientation"))
            throw new NotSupportedException("采集动作需要移动点、目标点或方位点。");
        if (action == "pick_up_collect")
        {
            if (parameters.Length == 0) return [new("bgi-gather", "auto")];
            var choices = parameters.Split(',', StringSplitOptions.TrimEntries);
            if (choices.Length > 20) throw new InvalidDataException("聚集动作过多。");
            return choices.Select(name => name switch
            {
                "枫原万叶" or "万叶" or "万叶-长E" or "枫原万叶-长E" => new SeatCommand("bgi-gather","万叶",800),
                "万叶-短E" or "枫原万叶-短E" => new SeatCommand("bgi-gather","万叶",470),
                "琴" or "琴-短E" => new SeatCommand("bgi-gather","琴",1000),
                _ => throw new NotSupportedException("聚集材料暂支持万叶长短 E 和琴短 E。")
            }).ToArray();
        }
        if (parameters.Length > 0) throw new NotSupportedException($"无法解释 {action} 的附加参数。");
        if (ElementAction(action) || action == "nahida_collect") return [new("bgi-gather",action)];
        throw new NotSupportedException("未知采集动作。");
    }
}

internal sealed partial class SeatNavigation
{
    private async Task SelectGathererAsync(string name)
    {
        if (PotRoutes.AvatarKey(Avatar) == name) return;
        await StrategyParty!.SelectActiveAvatarAsync(name, code => Diagnostic?.Invoke(code), _ct, retryBlocked:true);
        Avatar = name;
        _bearing.Reset();
    }

    private async Task GatherAsync(IReadOnlyList<SeatCommand> actions)
    {
        var lineup = await (StrategyParty ?? throw new NavigationFailure("采集前无法核实队伍。")).StrategyPartyAsync(_ct);
        Avatar = lineup.Active;
        string[] members = lineup.Members.Select(PotRoutes.AvatarKey).ToArray();
        bool executed = false;
        try
        {
            foreach (var command in actions)
            {
                _ct.ThrowIfCancellationRequested();
                if (SeatRoute.ElementAction(command.Key))
                {
                    var (actor, cd) = SeatRoute.ElementActor(command.Key, members);
                    await SelectGathererAsync(actor);
                    if (cd == 0) await ExecuteAsync([new SeatCommand("bgi-attack",A:100)],null);
                    else await WaitAndUseBgiSkillAsync(0,cd);
                    executed = true;
                    continue;
                }
                string name = command.Key switch
                {
                    "nahida_collect" => "纳西妲",
                    "auto" => members.Contains("万叶") ? "万叶" : "琴",
                    _ => command.Key
                };
                if (!members.Contains(name)) continue;
                await SelectGathererAsync(name);
                await WaitBgiSkillReadyAsync(name switch { "万叶" => 9000, "琴" or "纳西妲" => 6000,
                    _ => throw new NavigationFailure("未识别聚集角色。") });
                if (name == "纳西妲") await NahidaSweepAsync();
                else if (name == "万叶")
                    await ExecuteAsync([new("bgi-attack",A:80), new("hold","E",command.A==0 ? 800 : command.A),
                        new("bgi-attack",A:500)],null);
                else
                    await ExecuteAsync([new("wait",A:100), new("keydown","E"), new("wait",A:400),
                        new("moveby",A:1000), new("wait",A:200), new("moveby",A:1000), new("wait",A:200),
                        new("moveby",A:1000), new("wait",A:200), new("moveby",A:1000,B:-3500), new("wait",A:1800),
                        new("keyup","E"), new("wait",A:300), new("click","middle")],null);
                executed = true;
            }
            if (!executed) throw new NavigationFailure("队伍缺少指定采集角色，未执行采集。");
        }
        finally { _game.ReleaseAll(); _bearing.Reset(); }
    }

    private async Task NahidaSweepAsync()
    {
        _ct.ThrowIfCancellationRequested();
        _game.Move(0,10000);
        await Task.Delay(200,_ct);
        _game.KeyDown("E");
        try
        {
            await Task.Delay(200,_ct);
            for (int i=0; i<75; i++)
            {
                _ct.ThrowIfCancellationRequested();
                _game.Move(400,i<15 ? 500 : i<34 ? -30 : -50);
                await Task.Delay(30,_ct);
            }
        }
        finally { _game.KeyUp("E"); BgiSkillInput(); }
        await Task.Delay(1000,_ct);
        await HoldMouseAsync("middle",ScriptClickMs);
        await Task.Delay(1000,_ct);
    }

    internal static int GadgetDelay(string value, int cap)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        if (!double.TryParse(value.Trim(), NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out double cd)
            || !double.IsFinite(cd) || cd<0 || cd>100) throw new NavigationFailure("无法核实小道具冷却。");
        return cd==0 ? 0 : cd*1000>cap ? cap : (int)(cd*1000)+100;
    }

    private async Task WaitGadgetAsync(int cap)
    {
        using var frame = GameVision.CaptureIfAvailable(_game, fresh:true);
        if (frame==null || !_vision.IsMain(frame)) throw new NavigationFailure("未确认小道具界面。");
        var digits = _game.ReadText(frame,new Rect(1790,814,60,24)).OrderBy(w=>w.X).Select(w=>w.Text);
        int wait = GadgetDelay(string.Concat(digits),cap);
        if (wait>0) await Task.Delay(wait,_ct);
        _ct.ThrowIfCancellationRequested();
        using var check = GameVision.CaptureIfAvailable(_game, fresh:true);
        if (check==null || !_vision.IsMain(check)) throw new NavigationFailure("小道具等待期间界面发生变化。");
        _game.Press("Z");
    }
}
