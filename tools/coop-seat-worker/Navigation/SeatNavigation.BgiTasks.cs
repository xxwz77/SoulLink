using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private FightScripts? fightSettings;
    private string? fightScript;
    private string[]? fightMembers;
    private bool battleFinished;

    internal static (int End, int Detect) FightDelays(FightScripts settings, string avatar)
    {
        static int Milliseconds(string value)
        {
            if (!double.TryParse(value.Trim(),System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,out var seconds) || !double.IsFinite(seconds) ||
                seconds is <0 or >10) throw new InvalidDataException("战斗检查时长无效。");
            return (int)(seconds*1000);
        }
        int delay=1500;
        int? special=null;
        if (settings.EndDelay is not {Length: <=1024} || settings.DetectDelay is not {Length: <=32})
            throw new InvalidDataException("战斗检查参数过长。");
        foreach (var field in settings.EndDelay.Split(';',StringSplitOptions.RemoveEmptyEntries))
        {
            var pair=field.Split(',',StringSplitOptions.TrimEntries);
            int time=Milliseconds(pair[^1]);
            if (pair.Length==1) delay=time;
            else if (pair.Length!=2 || pair[0].Length==0) throw new InvalidDataException("战斗检查角色参数无效。");
            else if (PotRoutes.AvatarKey(pair[0])==PotRoutes.AvatarKey(avatar)) special=time;
        }
        return (special ?? delay,Milliseconds(settings.DetectDelay));
    }

    internal static string ChooseFight(FightScripts settings, string active, string[] members)
    {
        if (settings is not { Scripts.Length: >0 and <=256, TimeoutSeconds: >=1 and <=1800 } ||
            !settings.Auto && settings.Scripts.Length!=1 ||
            settings.Scripts.Any(s => s is not {Length: >0 and <=65536}) ||
            settings.Scripts.Sum(s=>s.Length)>524288)
            throw new InvalidDataException("战斗配置无效。");
        var team = members.Select(PotRoutes.AvatarKey).ToHashSet(StringComparer.Ordinal);
        if (!team.Contains(PotRoutes.AvatarKey(active))) throw new NavigationFailure("无法核实战斗队伍。");
        var best = settings.Scripts.Select(text =>
        {
            var roles = text.Split([';','\n','\r'],StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(s=>!s.StartsWith('#') && !s.StartsWith("//",StringComparison.Ordinal))
                .Select(s=>s.Split([' ','\t'],2)).Where(s=>s.Length==2)
                .Select(s=>PotRoutes.AvatarKey(s[0])).Where(s=>s is not ("通用" or "通用角色" or "当前角色"))
                .ToHashSet(StringComparer.Ordinal);
            return (text, matches:roles.Count(team.Contains), count:roles.Count);
        }).Where(s=>s.matches>0 || !settings.Auto && s.count==0)
          .OrderByDescending(s=>s.matches).ThenBy(s=>s.count).FirstOrDefault();
        if (best.text==null) throw new NavigationFailure("战斗策略没有匹配当前队伍，未开始路线。");
        // Resolve and check every possible starting character before moving.
        foreach (var start in team)
        {
            _ = FightDelays(settings,start);
            _ = CompileFight(best.text,start,team);
        }
        return best.text;
    }

    private static SeatCommand[] CompileFight(string script, string active, IReadOnlySet<string> team)
    {
        var steps=SeatRoute.Compile(script,active,file:true,team:team,fight:true);
        if (!steps.Any(c=>c.Name is "bgi-attack" or "bgi-charge" || (c.Name is "bgi-fast" or "bgi-skill-wait" or "keypress" or "hold" or "click" or "mousedown" or "keydown" && c.Key is "E" or "Q" or "left")))
            throw new NavigationFailure("没有适用于当前队伍的战斗指令。");
        if (steps.Any(c=>c.Key is "ESCAPE" or "1" or "2" or "3" or "4"))
            throw new NotSupportedException("战斗中不能直接切换队伍编号或打开退出菜单。");
        return steps;
    }

    internal void PrepareFight(FightScripts settings,string active,string[] members)
    {
        fightScript=ChooseFight(settings,active,members);
        fightSettings=settings;
        fightMembers=members.Select(PotRoutes.AvatarKey).ToArray();
    }

    private async Task WaitBgiReadyAsync()
    {
        using var localParty = StrategyParty == null ? new PotParty(_game) : null;
        var party = StrategyParty ?? localParty!;
        for (int sample=0;sample<20;sample++)
        {
            await Task.Delay(sample==0 ? 10 : 150,_ct);
            using var frame=GameVision.CaptureIfAvailable(_game,fresh:true);
            if (frame!=null && _vision.IsMain(frame) && party.TravelSlot(frame)>0) return;
        }
        throw new NavigationFailure("未确认角色编号恢复。");
    }

    internal static bool PartyOpening(Mat frame)
    {
        if (frame.Width!=1920 || frame.Height!=1080 || frame.Type()!=MatType.CV_8UC3) return false;
        var white=frame.At<Vec3b>(50,768);
        var yellow=frame.At<Vec3b>(50,790);
        return white.Item0>=240 && white.Item1>=240 && white.Item2>=240 &&
            yellow.Item0<=100 && yellow.Item1>=200 && yellow.Item2>=200;
    }

    private async Task<bool> FightEndedAsync()
    {
        var timing=FightDelays(fightSettings ?? throw new NavigationFailure("战斗配置缺失。"),Avatar);
        await Task.Delay(timing.End,_ct);
        using (var frame=GameVision.CaptureIfAvailable(_game,fresh:true))
            if (frame==null || !_vision.IsMain(frame) || _vision.Motion(frame)!=SeatMotion.Normal)
                throw new NavigationFailure("战斗结束检查前未确认地面主界面。");
        _ct.ThrowIfCancellationRequested();
        _game.Press("L");
        await Task.Delay(timing.Detect,_ct);
        bool opening;
        using (var frame=GameVision.CaptureIfAvailable(_game,fresh:true))
        {
            if (frame==null) throw new NavigationFailure("战斗状态画面不可用。");
            opening=PartyOpening(frame) && !_vision.IsMain(frame);
            if (!opening && !_vision.IsMain(frame)) throw new NavigationFailure("战斗结束界面无法确认。");
        }
        _ct.ThrowIfCancellationRequested();
        _game.Press("X");
        if (opening) _game.Press("L");
        await WaitBgiReadyAsync();
        return opening;
    }

    private async Task FightAsync()
    {
        if (fightScript==null || fightSettings==null || fightMembers==null || StrategyParty==null)
            throw new NavigationFailure("尚未核验会话战斗策略。");
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(_ct);
        limit.CancelAfter(TimeSpan.FromSeconds(fightSettings.TimeoutSeconds));
        using var battle=new SeatNavigation(_bgiRoot,_game,limit.Token) {
            StrategyParty=StrategyParty, Diagnostic=Diagnostic, SoloProgress=SoloProgress,
            _bgiRouteStarted=_bgiRouteStarted, fightSettings=fightSettings
        };
        foreach (var (actor,at) in _bgiLastSkillInput) battle._bgiLastSkillInput[actor]=at;
        try
        {
            // Check after each round and at explicit script checkpoints.
            var team=fightMembers.ToHashSet(StringComparer.Ordinal);
            while (true)
            {
                limit.Token.ThrowIfCancellationRequested();
                var lineup=await StrategyParty.StrategyPartyAsync(limit.Token);
                if (!lineup.Members.Select(PotRoutes.AvatarKey).SequenceEqual(fightMembers))
                    throw new NavigationFailure("战斗队伍变化，停止当前策略。");
                battle.Avatar=lineup.Active;
                var actions=CompileFight(fightScript,lineup.Active,team);
                Diagnostic?.Invoke("bgi-fight-round");
                await battle.ExecuteAsync(actions,null);
                if (battle.battleFinished ||
                    actions[^1].Name!="bgi-check" && await battle.FightEndedAsync()) break;
            }
            Avatar=battle.Avatar;
            foreach (var (actor,at) in battle._bgiLastSkillInput) _bgiLastSkillInput[actor]=at;
            Diagnostic?.Invoke("bgi-fight-finished");
        }
        catch (OperationCanceledException) when (!_ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw new NavigationFailure("战斗超时，未确认战斗结束，停止路线。");
        }
        finally { _game.ReleaseAll(); _bearing.Reset(); }
    }

    internal static bool LeafPrompt(Mat frame)
    {
        if (frame.Width!=1920 || frame.Height!=1080 || frame.Type()!=MatType.CV_8UC3) return false;
        bool White(int x,int y)
        {
            var pixel=frame.At<Vec3b>(y,x);
            return pixel.Item0>=245 && pixel.Item1>=245 && pixel.Item2>=245;
        }
        foreach (int x in new[]{1500,1620,1396})
            if (White(x,1000) && White(x+8,1041) && White(x,987) && White(x,1010)) return true;
        return false;
    }

    private async Task GrabLeafAsync(SeatWaypoint node)
    {
        await HoldMouseAsync("middle",ScriptClickMs);
        await Task.Delay(300,_ct);
        await FaceAsync(node.Point,scripted:true);
        int consecutive=0;
        for (int step=0;step<40;step++)
        {
            _ct.ThrowIfCancellationRequested();
            using var frame=GameVision.CaptureIfAvailable(_game,fresh:true);
            if (frame==null || !_vision.IsMain(frame)) throw new NavigationFailure("四叶印搜索时画面不可用。");
            if (LeafPrompt(frame))
            {
                if (++consecutive>=2) break;
                await Task.Delay(150,_ct);
                continue;
            }
            consecutive=0;
            _game.Move(0,node.Commands[0].A*(step/10%2==0 ? 1000 : -1000));
            await Task.Delay(100,_ct);
        }
        if (consecutive<2) throw new NavigationFailure("未连续识别到四叶印，未发送交互。");
        _ct.ThrowIfCancellationRequested();
        _game.Press("T");
        await Task.Delay(200,_ct);
        await HoldMouseAsync("middle",ScriptClickMs);
        _bearing.Reset();
        for (int i=0;i<20;i++)
        {
            _ct.ThrowIfCancellationRequested();
            using var frame=GameVision.CaptureIfAvailable(_game,fresh:true);
            if (frame==null || !_vision.IsMain(frame)) throw new NavigationFailure("四叶印交互后画面不可用。");
            if (_vision.Motion(frame)==SeatMotion.Flying)
            {
                await Task.Delay(200,_ct);
                _lastPosition=null;
                _lastMapFix=0;
                _weatherMap?.Interrupt();
                for (int sample=0;sample<12;sample++)
                {
                    await Task.Delay(80,_ct);
                    using var fresh=GameVision.CaptureIfAvailable(_game,fresh:true);
                    if (fresh!=null && _vision.IsMain(fresh) && Locate(fresh,node.Point) is { } fix &&
                        fix.Point.DistanceTo(node.Point)<=12)
                    {
                        _lastPosition=fix.Point;
                        return;
                    }
                }
                throw new NavigationFailure("四叶印后未能重新定位到目标附近。");
            }
            _game.Press("SPACE");
            await Task.Delay(500,_ct);
        }
        throw new NavigationFailure("四叶印交互后未确认飞行状态。");
    }
}
