using SoulLink.Models;
using SoulLink.Services;
using static SoulLink.Services.NaturalAutomationDraft;

int checks=0, failed=0;
bool draftOnly=args.Contains("--draft-only",StringComparer.Ordinal);
void Check(bool got,string name)
{
    ++checks;
    if (!got) { ++failed; Console.Error.WriteLine("FAIL " + name); }
}
var now=new DateTime(2026,12,9,6,0,0);
Target[] accounts=[new("a","A3","挂机三"),new("b","A4","Work and Game")];
IReadOnlyList<string> Groups(Target t) => t.Id=="a" ? ["日常","Daily for A3","Daily with spaces","111","循环测试一条路"] : ["日常","Daily with spaces"];
Plan? Parse(string prompt,string? selected="a",Target[]? choices=null)
{
    TryPlan(prompt,choices??accounts,selected,Groups,now,out var plan,out _);
    return plan;
}
var daily=Parse("每天 07:30、19:45 为 A3、A4 执行配置组“日常”");
Check(daily?.Times.SequenceEqual([new TimeOnly(7,30),new TimeOnly(19,45)])==true &&
      daily.Accounts.Select(a=>a.Id).SequenceEqual(["a","b"]) &&
      daily.Groups.SequenceEqual(["日常","日常"]), "Chinese multiple times and account targets");
Check(Parse("每天 ０７：３０ 启动 BGI")?.Times[0]==new TimeOnly(7,30),"full-width numeric time");
Check(Parse("每天 下午 7 点半 为 A3 启动 BetterGI")?.Times[0]==new TimeOnly(19,30),"clear Chinese meridiem");
Check(Parse("每天 上午 8 点 5 分 为 A3 启动 BetterGI")?.Times[0]==new TimeOnly(8,5),"clear Chinese hours and minutes");
Check(Parse("每天 6 点 启动 BetterGI")==null,"implicit morning/evening not guessed");
Check(Parse("每天 晚上 1 点 启动 BGI")==null,"conflicting evening context is not interpreted as 13:00");
Check(Parse("每天 中午 12 点 为 A3 启动 BGI")?.Times[0]==new TimeOnly(12,0),"explicit Chinese noon");
Check(Parse("每天 18 点为 A3 启动 BetterGI")?.Times[0]==new TimeOnly(18,0),"unambiguous 24h Chinese hour");
Check(Parse("每日 08:00 执行配置组「日常」")?.Accounts[0].User=="A3","current owner only when known");
Check(Parse("每天 10:50 给 A3 执行 BetterGI 配置组“日常”")?.Groups[0]=="日常","explicit BetterGI Chinese group wording");
Check(Parse("2026-12-10 08:05 为 当前账号 启动 BGI")?.Date==new DateOnly(2026,12,10),"local single date Chinese");
Check(Parse("2026-12-09 05:30 为 A3 启动 BGI")==null,"past time not silently registered");
Check(Parse("2026-02-30 09:00 为 A3 启动 BGI")==null,"invalid date");
Check(Parse("每周六 09:00 启动 BGI")==null,"unsupported repeat must not become daily");

var english=Parse("Every day at 7:30 AM and 7:45 PM for A3 and A4 run BetterGI group \"Daily with spaces\".");
Check(english?.Times.SequenceEqual([new TimeOnly(7,30),new TimeOnly(19,45)])==true &&
      english.Groups.SequenceEqual(["Daily with spaces","Daily with spaces"]),"English AM/PM and quoted group");
Check(Parse("Every day at 07:30 run BetterGI group \"Daily for A3\" for A3")?.Groups[0]=="Daily for A3",
    "for inside a quoted group stays in the name");
Check(Parse("Run BetterGI group \"daily with spaces\" for A4 every day at 19:00")?.Groups[0]=="Daily with spaces",
    "trailing schedule and exact canonical spelling");
Check(Parse("Daily at 19:00 for \"Work and Game\" start BGI")?.Accounts[0].User=="A4","quoted account nickname");
Check(Parse("Start BetterGI for A3 on 2026-12-10 at 8:05:19 PM")?.Times[0]==new TimeOnly(20,5,19),
    "action-first one-time English with seconds");
Check(Parse("On 2026-12-10 at 08:30 start BetterGI for the selected account")?.Accounts[0].Id=="a",
    "English date-first and selected account");
Check(Parse("Every day at 12 AM start BGI")?.Times[0]==TimeOnly.MinValue,"12 AM midnight");
Check(Parse("Every day at 12 PM start BGI")?.Times[0]==new TimeOnly(12,0),"12 PM noon");
Check(Parse("Every day at 7:30 start BGI")==null,"single digit unqualified time ambiguous");
Check(Parse("Every day at 07:66 start BGI")==null,"invalid minute");
Check(Parse("Every day at 13:00 PM start BGI")==null,"24h hour and PM conflict");
Check(Parse("Every day at 07:30 and 7:30 AM start BGI")==null,"no silent duplicate");
Check(Parse("Every day at 07:30 and 08:00 and 09:00 and 10:00 and 11:00 and 12:00 and 13:00 for A3 and A4 start BGI")==null,
    "cap size of preview and graph");

Check(Parse("Every day at 08:00 start BGI",null)==null,"no owner guess");
Check(Parse("每天 08:00 为 A 启动 BGI")==null,"no prefix account matching");
Check(Parse("每天 08:00 为 A3、错误账号 启动 BGI")==null,"no partial draft for invalid target");
Check(Parse("每天 08:00 为 A3、当前账号 启动 BGI")==null,"same target by two aliases not repeated");
Check(Parse("每天 08:00 为 A3、 启动 BGI")==null,"dangling separator rejected");
Check(Parse("每天 08:00 为 \"\" 启动 BGI")==null,"empty explicit target does not imply selected");
Check(Parse("Every day at 08:00 for A3 start BGI for A4")==null,"contradictory account position fails");
Check(Parse("每天 08:00 为 挂机三 启动 BGI","a",[accounts[0],new("c","A6","挂机三")])==null,
    "duplicate caption unresolved");
Check(Parse("每天 08:00 为 A3 启动 BGI","a",[accounts[0],new("c",@"LAB\A3","另一个三")])==null,
    "duplicate name after host binding cannot target a different session");
Check(Parse("每天 08:00 为 A3 启动 BGI","a",[accounts[0],new("a","A5","另一账号")])==null,
    "duplicate canonical id unresolved");
Check(Parse("每天 07:30 为 A3、A4 执行配置组“Daily for A3”")==null,"missing group on any target blocks whole plan");
Check(Parse("每天 07:30 为 A3 执行配置组“未知”")==null,"unbound group never fabricated");
Check(Parse("每天 07:30 为 A3 执行配置组“C:\\Scripts”")==null,"file path not a configuration group");
Check(Parse("每天 07:30 为 A3 执行配置组“--other”")==null,"flag-like text not a configuration group");

foreach (var request in new[]{
    "现在启动 BetterGI","Run BetterGI now","Every day at 07:30 run cmd.exe",
    "Every day at 07:30 start BGI /admin","每天 07:30 为 A3 启动 BetterGI 然后通知我",
    "每天 07:30 为 A3 执行配置组“日常”失败就发邮件","Every day at 07:30 run BGI then notify me",
    "If BetterGI fails send a screenshot","每天 07:30 为所有账号启动 BGI","每天 07:30 为 A3 关闭 BetterGI",
    new string('A',421),"Every day at 07:30 UTC start BetterGI",
    "每天 07:30 启动 BGI；然后注销用户","每天 07:30 为 A3 启动 BGI\n然后运行脚本"
}) Check(Parse(request)==null,$"unsupported: {request[..Math.Min(30,request.Length)]}");

TryPlan("每天 04:00 A → 05:00 B，A 完成后再执行 B",accounts,"a",Groups,now,out var serial,out var serialError);
Check(serial==null && serialError.Contains("preemption",StringComparison.Ordinal),
    "completion-gated serial timeline is not silently split into independent plans");
TryPlan("04:00 A → 05:00 B，B 到点可抢占还在跑的 A",accounts,"a",Groups,now,out var timeline,out var timelineError);
Check(timeline==null && timelineError.Contains("Multi-action",StringComparison.Ordinal),
    "visual timeline with independent time and preemption stays explicitly unsupported");
Check(Parse("Run BetterGI group \"Daily for A3\" for A3 every day at 19:00")!=null,
    "quoted group remains accepted after checking serial language");

const string separateBgi = "每天上午四点开始跑111，五点开始跑循环测试一条路";
var separate = Parse(separateBgi);
Check(separate?.BgiSlots?.SequenceEqual([new(new TimeOnly(4,0),"111",BgiKind.ScriptGroup),
        new(new TimeOnly(5,0),"循环测试一条路",BgiKind.ScriptGroup)]) == true &&
    separate.Preview.Contains("04:00:00 → 配置组「111」", StringComparison.Ordinal) &&
    separate.Preview.Contains("05:00:00 → 配置组「循环测试一条路」", StringComparison.Ordinal),
    "spoken daily pair previews exact time and group separately");
Check(Parse("每天下午四点跑111，五点跑循环测试一条路")?.Times.SequenceEqual([new TimeOnly(16,0),new TimeOnly(17,0)])==true,
    "following spoken hour inherits explicit afternoon");
Check(Parse(separateBgi, "b")==null && Parse("每天上午四点跑111，五点跑未知组")==null &&
    Parse("每天上午四点跑111，四点跑循环测试一条路")==null,
    "missing account groups and duplicate times reject the full plan");
Check(Parse("每天上午四点跑111，五点为 A4 跑日常")==null &&
    Parse("每天上午四点跑111，五点开始跑循环测试一条路，等前一个完成后再执行")==null,
    "conflicting account or completion dependency cannot be inferred away");
Check(separate != null && Parse("每天五点跑111，上午四点跑循环测试一条路") is { } exchanged &&
    !separate.SameAs(exchanged), "preview revalidation binds each name to its time");
if (separate != null)
{
    var flow = ToFlow(separate,now);
    Check(!flow.Enabled && flow.Nodes.Count==6 && flow.Edges.Count==4 && flow.EntryPoints.Count==2 &&
        !FlowValidator.ValidateStructure(flow).HasError && flow.EntryPoints.All(entry =>
        {
            var action = flow.FindNode(flow.Edges.Single(edge => edge.From==entry.Id).To);
            string expected = entry.Get("time")=="04:00:00" ? "111" : "循环测试一条路";
            return entry.Get("recurrence")=="daily" && entry.Get("catchUpHours")=="0" &&
                action?.Type==FlowNodeType.ActStartGroups && action.Get("groups")==expected && action.Get("user")=="A3";
        }), "draft has two independent disabled timed group branches");
    if (!draftOnly)
    {
        var submitted = new List<string>();
        Task Scan(DateTime clock) => PlcScanEngine.ScanAsync(flow,
            node => Task.FromResult(PlcSchedule.Sample(flow,node,clock)), node =>
            {
                submitted.Add(node.Get("groups"));
                return Task.FromResult(new FlowActionResult { Ok=true });
            }, manual:false, now:clock);
        var first = now.Date.AddDays(1).AddHours(4);
        var second = first.AddHours(1);
        await Scan(first);
        await Scan(second);
        Check(submitted.Count==0, "disabled two-group draft submits nothing at either time");
        flow.Enabled = true; // Test-only object with an in-memory action writer.
        await Scan(first);
        await Scan(first);
        Check(submitted.SequenceEqual(["111"]), "04:00 submits only the first group once");
        await Scan(second);
        await Scan(second);
        Check(submitted.SequenceEqual(["111","循环测试一条路"]), "05:00 submits only the second group once");
    }
}

if(daily!=null)
{
    var flow=ToFlow(daily,now);
    var cfg=new AppConfig();
    cfg.Accounts.AddRange(accounts.Select(t=>new Account{Id=t.Id, UserName=t.User}));
    Check(!flow.Enabled && flow.EngineVersion==2 && flow.AccountId=="a" && cfg.Automations.Count==0,
        "generated flow is an unsaved disabled object");
    Check(!FlowValidator.Validate(flow,cfg).HasError,"production validator accepts graph with bound fixture paths");
    Check(flow.Nodes.Count==12 && flow.Edges.Count==8 && flow.EntryPoints.Count==4 &&
          flow.Nodes.Where(a=>a.Kind==FlowNodeKind.Terminate).All(e=>e.DayBoundaryHour==0),"separate well-formed branches");
    Check(flow.Nodes.Where(e=>e.Kind==FlowNodeKind.Action).All(e=>e.Type==FlowNodeType.ActStartGroups &&
          e.Get("groups")=="日常" && e.Get("bgiQueueMode")=="Off" &&
          FlowActionBinding.ResolveTarget(e,flow.AccountId,cfg,out _)!=null),"existing action target resolver confirms targets");
    var paths=PlcLogic.ConnectedPaths(flow);
    Check(paths[flow.EntryPoints[0].Id].Count==3 && paths[flow.EntryPoints[1].Id]!=paths[flow.EntryPoints[0].Id],
        "each account/time branch has its own end latch");
    if(!draftOnly)
    {
        int actions=0;
        var fired=new List<string>();
        async Task Scan(DateTime t,bool manual=false) =>
            await PlcScanEngine.ScanAsync(flow,node=>Task.FromResult(PlcSchedule.Sample(flow,node,t)),node=>
            {
                ++actions; fired.Add(node.Get("user"));
                return Task.FromResult(new FlowActionResult { Ok=true });
            },manual:manual,now:t);
        var first=now.Date.AddHours(7).AddMinutes(30);
        await Scan(first);
        await Scan(first,manual:true);
        Check(actions==0,"new disabled draft cannot dispatch by schedule or default manual engine call");
        flow.Enabled=true; // Intentional simulation in a test-only object, no BGI execution.
        await Scan(first);
        await Scan(first);
        Check(actions==2 && fired.Order().SequenceEqual(["A3","A4"]),"only the first two branches run once in the fake output writer");
        await Scan(now.Date.AddHours(19).AddMinutes(45));
        Check(actions==4,"evening paths are independent of the morning end latches");
    }
}

// Everyday speech resolves exact existing BGI names from the selected account only.
var reads=new List<string>();
NaturalAutomationDraft.Catalog RealCatalog(Target t)
{
    reads.Add(t.Id);
    return t.Id=="a" ? new(["日常","Daily with spaces","Build 4点钟"], ["启动","收尾"])
        : new(["启动","日常"], []);
}
Plan? Natural(string prompt,string? selected="a",Func<Target,Catalog>? read=null, Target[]? people=null)
{
    TryPlan(prompt,people??accounts,selected,_=>throw new InvalidOperationException("must use existing shared snapshot"),
        now,out var p,out _,readCatalog:read??RealCatalog);
    return p;
}
string Clarify(string prompt,Func<Target,Catalog>? read=null)
{
    TryPlan(prompt,accounts,"a",Groups,now,out _,out var why,readCatalog:read??RealCatalog);
    return why;
}
var bare=Natural("4点钟启动bgi启动任务");
Check(bare is { BgiTask:BgiKind.OneDragon,AssumedLocalClock:true } && bare.Times.Single()==new TimeOnly(4,0) &&
    bare.Groups.Single()=="启动" && bare.Accounts.Single().Id=="a" && reads.SequenceEqual(["a"]) &&
    bare.Preview.Contains("04:00:00") && bare.Preview.Contains("下午"), "exact natural user phrase uses current catalog once and previews 04:00");
var group=Natural("4点钟启动bgi启动任务","b");
Check(group is { BgiTask:BgiKind.ScriptGroup } && group.Groups.Single()=="启动" && reads.SequenceEqual(["a","b"]),
    "same phrase uses the different typed binding of the newly selected account");
Check(Natural("4点5分6秒启动bgi启动任务")?.Times.Single()==new TimeOnly(4,5,6) &&
    Natural("04：05：06 启动bgi的启动任务")?.Times.Single()==new TimeOnly(4,5,6) &&
    Natural("０４：０５：０６ 运行一条龙启动")?.Times.Single()==new TimeOnly(4,5,6) &&
    Natural("04:05:06 启动BGI启动任务")?.Times.Single()==new TimeOnly(4,5,6),
    "Chinese units, full width digits/colons and ASCII preserve seconds");
Check(Parse("每天 18点05 启动 BGI")?.Times.Single()==new TimeOnly(18,5) &&
    Natural("下午4点6秒启动bgi启动任务")?.Times.Single()==new TimeOnly(16,0,6),
    "old minute shorthand and new explicit seconds-only do not consume each other's digits");
Check(Natural("下午四点五分六秒，帮我启动 BGI 的启动任务")?.Times.Single()==new TimeOnly(16,5,6) &&
    Natural("执行一条龙启动，凌晨四点钟")?.Times.Single()==new TimeOnly(4,0) &&
    Natural("请帮我把 BGI 一条龙启动跑起来，下午4点半")?.Times.Single()==new TimeOnly(16,30),
    "colloquial order, Chinese numerals, politeness and meridiem");
Check(Natural("Run BGI task Startup at 4:05:06 PM",read:_=>new([],["Startup"]))?.Times.Single()==new TimeOnly(16,5,6)
    && Natural("Launch BGI one-dragon Startup at 04:05:06",read:_=>new([],["Startup"]))?.BgiTask==BgiKind.OneDragon,
    "English clock before/after and explicit OneDragon");
Check(Natural("请为 A4 在上午7点5分6秒执行配置组日常")?.Accounts.Single().Id=="b" &&
    Natural("04:05:06 为 A4 执行配置组日常")?.Accounts.Single().Id=="b" &&
    Natural("Run BGI group Daily with spaces for A4 at 04:05:06",read:t=>t.Id=="b"?new(["Daily with spaces"],[]):new([],[]))?.Accounts.Single().Id=="b",
    "explicit accounts and old exact target rules are preserved");
Check(Natural("07:30 跑一下配置组日常")?.Groups.Single()=="日常" &&
    Natural("每天 07:30 为 A3 执行配置组日常")?.Groups.Single()=="日常" &&
    Natural("07:30 执行配置组“Build 4点钟”")?.Groups.Single()=="Build 4点钟",
    "no required quotation; a clock inside a quoted real name is not a second scheduling point");
Check(Natural("明天下午4点启动bgi启动任务")?.Date==new DateOnly(2026,12,10) &&
    Natural("今天凌晨4点启动bgi启动任务")==null,"relative day does not silently become daily or past");
var both=new Catalog(["启动"],["启动"]);
Check(Natural("04:05:06 启动bgi启动任务",read:_=>both)==null &&
    Clarify("04:05:06 启动bgi启动任务",_=>both).Contains("一条龙“启动”") &&
    Clarify("04:05:06 启动bgi启动任务",_=>both).Contains("配置组“启动”"),
    "same account cross-kind duplicates show both actual choices and block");
Check(Natural("04:05:06 启动bgi配置组启动",read:_=>both)?.BgiTask==BgiKind.ScriptGroup &&
    Natural("04:05:06 启动bgi一条龙启动",read:_=>both)?.BgiTask==BgiKind.OneDragon,
    "explicit type resolves cross-kind same name");
Check(Natural("凌晨4点启动bgi启动任务",read:_=>new(["启动","启动"],[]))==null &&
    Clarify("04:05:06 启动bgi不存在任务").Contains("一条龙「启动」") &&
    Natural("凌晨4点启动bgi启任务")==null && Natural("凌晨4点启动bgi启动任务",selected:null)==null,
    "same-kind duplicates and no-match give feedback, no fuzzy or arbitrary account fallback");
Check(Natural("凌晨4点启动bgi启动任务",read:_=>new([],["启动任务"]))==null &&
    Natural("凌晨4点启动bgi“启动任务”",read:_=>new([],["启动任务"]))?.Groups.Single()=="启动任务",
    "unquoted generic task suffix is interpreted grammatically; quote explicitly for literal suffix");
Check(bare!=null && !bare.SameAs(Natural("4点钟启动bgi启动任务","a",_=>new(["启动"],[]))!),
    "same canonical name changing kind invalidates the reviewed plan");
foreach(string unusable in new[] {"24:05:06 启动bgi启动任务","4点60分0秒启动bgi启动任务",
    "4点5分60秒启动bgi启动任务","下午 18:05:06 启动bgi启动任务","下午4:00 AM 启动bgi启动任务",
    "07:00 启动bgi启动任务然后短信通知","04:00 启动bgi 启动任务；05:00 跑另一任务","04:05:06 启动bgi --whatever",
    "04:05:06 启动bgi \\server\\tool","凌晨4点启动bgi启动任务给所有账号"})
    Check(Natural(unusable)==null,"invalid or unsupported natural request: "+unusable);

var withSeconds=Natural("04:05:06 启动bgi启动任务");
if (withSeconds!=null)
{
    var flow=ToFlow(withSeconds,now);
    var cfg=new AppConfig();
    cfg.Accounts.AddRange(accounts.Select(a=>new Account { Id=a.Id,UserName=a.User }));
    var output=flow.Nodes.Single(n=>n.Kind==FlowNodeKind.Action);
    var trigger=flow.EntryPoints.Single();
    var next=PlcSchedule.Next(flow,trigger,now)!.Value.At;
    Check(!flow.Enabled && cfg.Automations.Count==0 && output.Type==FlowNodeType.ActStartOneDragon &&
        output.Get("user")=="A3" && output.Get("name")=="启动" && output.Get("groups")=="" &&
        trigger.Get("time")=="04:05:06" && next.Second==6 && PlcSchedule.Validate(trigger)==null &&
        !FlowValidator.Validate(flow,cfg).HasError,
        "the exact real graph/validator/scheduler preserves seconds and typed binding; disabled unsaved");
    if(!draftOnly)
    {
        int writes=0;
        async Task Tick(DateTime at,DateTime? prior=null) =>
            await PlcScanEngine.ScanAsync(flow,n=>Task.FromResult(PlcSchedule.Sample(flow,n,at,prior)),n=>
            {
                if(n.Id==output.Id) ++writes;
                return Task.FromResult(new FlowActionResult { Ok=true });
            },now:at);
        await Tick(next,next.AddSeconds(-1));
        Check(writes==0,"preview cannot dispatch at its requested second");
        flow.Enabled=true; // only fake writer, not Windows/BGI.
        await Tick(next.AddSeconds(-1),next.AddSeconds(-2));
        Check(writes==0,"actual schedule does not round the requested second downward");
        await Tick(next.AddMilliseconds(250),next.AddMilliseconds(-750));
        await Tick(next.AddSeconds(1),next.AddMilliseconds(250));
        Check(writes==1,"actual tick crossing exact second dispatches once, not subsecond precision");
    }
}

var once=Parse("On 2026-12-10 at 08:30 start BetterGI for A4");
if(once!=null)
{
    var f=ToFlow(once,now);
    var tick=f.EntryPoints.Single();
    Check(tick.Get("recurrence")=="once" && tick.Get("startDate")=="2026-12-10" &&
          PlcSchedule.Validate(tick)==null && PlcSchedule.Next(f,tick,now)?.At==new DateTime(2026,12,10,8,30,0),
          "once uses actual calendar engine boundary");
    Check(PlcSchedule.Next(f,tick,new DateTime(2026,12,11))==null && !f.Enabled &&
          f.Nodes.Single(e=>e.Kind==FlowNodeKind.Action).Get("args")=="","single date does not become recurring; starts with no args");
}
// Explicit named shortcuts use the real selected-account binding and retain its current settings.
var shortcutsConfig = new AppConfig();
shortcutsConfig.Accounts.AddRange(accounts.Select(t=>new Account{Id=t.Id,UserName=t.User}));
var morning = new ActionItem { Id="morning-id", AccountId="a", Name="Morning", StopBgiFirst=false, StopWaitSeconds=0 };
var switchAction = new ActionItem { Id="switch-id", AccountId="a", Name="Switch; keep literal", StopBgiFirst=true, CloseGenshin=true, StopWaitSeconds=7 };
var otherAccount = new ActionItem { Id="other-id", AccountId="b", Name="Only in A4" };
var unsafeBatch = new ActionItem { Id="batch", AccountId="a", Name="Batch" };
unsafeBatch.Steps.Add(morning);
shortcutsConfig.Actions.AddRange([morning,switchAction,otherAccount,unsafeBatch]);
IReadOnlyList<Shortcut> Available(Target target) => FlowActionBinding.Choices(shortcutsConfig,shortcutsConfig.Accounts.Single(account=>account.Id==target.Id))
    .Select(action=>new Shortcut(action.Id,action.Name,action.StopBgiFirst,action.CloseGenshin,action.StopWaitSeconds)).ToArray();
const string PairZh="每天为 A3：０４：００ 执行快捷动作“Morning”；05:00 执行快捷动作“Switch; keep literal”";
const string PairEn="Every day for A3: 05:00 run action \"Switch; keep literal\"; 4:00 AM run shortcut action \"morning\".";
Plan? Slots(string prompt,string? owner="a",Func<Target,IReadOnlyList<Shortcut>>? resolve=null)
{
    TryPlan(prompt,accounts,owner,_=>throw new InvalidOperationException("shortcut form must not read BGI groups"),
        now,out var plan,out _,resolve??Available);
    return plan;
}
var pair = Slots(PairZh);
var equivalent = Slots(PairEn);
Check(pair?.Shortcuts?.Select(slot=>slot.Action.Id).SequenceEqual(["morning-id","switch-id"])==true &&
    equivalent!=null && pair.SameAs(equivalent), "Chinese/English explicit slots sort times, bind exact IDs and preserve quoted semicolon");
Check(ShortcutTarget(PairEn,accounts,"b")?.Id=="a" && ShortcutTarget("每天 04:00 启动 BGI",accounts,"a")==null,
    "preflight resolves only requested account; does not fetch actions for legacy form");
Check(Slots("每天：04:00 执行快捷动作“Morning”；05:00 执行快捷动作“Switch; keep literal”")?.Accounts.Single().Id=="a",
    "omitted target uses known selected account");
Check(Slots("每天：04:00 执行快捷动作“Morning”；05:00 执行快捷动作“Switch; keep literal”",null)==null,
    "cannot guess absent account");
Check(Slots("每天为 A3、A4：04:00 执行快捷动作“Morning”；05:00 执行快捷动作“Switch; keep literal”")==null,
    "a same-tree draft requires one explicit account");
Check(Slots("每天为 A3：04:00 执行快捷动作“Morning”；4:00 AM 执行快捷动作“Switch; keep literal”")==null,
    "duplicate same-time slot rejected");
Check(Slots("每天为 A3：04:00 执行快捷动作“Morning”；05:00 执行快捷动作“Only in A4”")==null &&
    Slots("每天为 A3：04:00 执行快捷动作“Morning”；05:00 执行快捷动作“Batch”")==null,
    "no cross-account fallback or batch in an individual slot");
Check(Slots("每天为 A3：04:00 执行快捷动作“Morning”；05:00 执行快捷动作“Missing”")==null &&
    Slots(PairEn+";")==null && Slots(PairZh+" 完成后再执行")==null &&
    Slots("每天为 A3：04:00 执行快捷动作“Morning”")==null, "no partial, inferred, serial or malformed drafts");
Check(Slots(PairZh,resolve:_=>[new("morning-id","Morning"),new("duplicate","Morning"),new("switch-id","Switch; keep literal")])==null,
    "ambiguous shortcut names rejected");
Check(Slots("每天为 A3："+string.Join("；",Enumerable.Range(0,13).Select(i=>$"{i:00}:00 执行快捷动作“Morning”")))==null,
    "slot count stays bounded");
var changed = Slots(PairZh,resolve:_=>[new("morning-id","Morning"),new("switch-id","Switch; keep literal",false,true,7)]);
Check(pair!=null && changed!=null && !pair.SameAs(changed),"preview revalidation catches changes to selected existing stop settings");
if(pair!=null && !draftOnly)
{
    var four=now.Date.AddDays(1).AddHours(4); var five=four.AddHours(1);
    foreach (string mode in new[] { "missed","accepted","pending","explicit-END" })
    {
        var flow=ToFlow(pair,now);
        var paths=PlcLogic.ConnectedPaths(flow);
        var outputs=flow.Nodes.Where(n=>n.Kind==FlowNodeKind.Action).ToDictionary(n=>n.Get("actionId"));
        Check(!flow.Enabled && shortcutsConfig.Automations.Count==0 && flow.EntryPoints.Count==1 && flow.Nodes.Count==5 && flow.Edges.Count==4 &&
            paths.Values.Distinct().Count()==1 && flow.Nodes.All(n=>n.Kind!=FlowNodeKind.Terminate),
            "one disabled unsaved parallel tree, no generated END or stop");
        Check(flow.Nodes.Where(n=>n.Type==FlowNodeType.TrigSchedule).All(n=>n.Logic==FlowLogicOp.AND &&
            flow.SourcesOf(n.Id).Single()==flow.EntryPoints[0].Id) &&
            outputs.Values.All(n=>!FlowGraphRules.CanReach(flow,n.Id,outputs.Values.Single(other=>other.Id!=n.Id).Id)), "no action is an upstream dependency of the other");
        Check(!FlowValidator.Validate(flow,shortcutsConfig).HasError &&
            ReferenceEquals(FlowActionBinding.Resolve(outputs[morning.Id],flow.AccountId,shortcutsConfig,out _,out _),morning) &&
            ReferenceEquals(FlowActionBinding.Resolve(outputs[switchAction.Id],flow.AccountId,shortcutsConfig,out _,out _),switchAction),
            "production validator and actual binding reference original shortcuts");
        var received=new List<string>();
        async Task<FlowRunner.RunResult> Tick(DateTime when,bool manual=false) =>
            await PlcScanEngine.ScanAsync(flow,n=>Task.FromResult(n.Type==FlowNodeType.TrigSchedule
                ? PlcSchedule.Sample(flow,n,when) : new PlcSignal(when.TimeOfDay>=TimeSpan.Parse(n.Get("from")) &&
                    when.TimeOfDay<=TimeSpan.Parse(n.Get("to")))),n=>{
                var binding=FlowActionBinding.Resolve(n,flow.AccountId,shortcutsConfig,out _,out _);
                received.Add(binding!.Id);
                return Task.FromResult(mode=="pending" && binding.Id==morning.Id
                    ? new FlowActionResult { OutcomeUnknown=true, Message="fake dispatch accepted, receipt unavailable" }
                    : new FlowActionResult { Ok=true, Message="fake launch returned; external task keeps running" });
            },manual:manual,now:when);
        await Tick(four); await Tick(four,manual:true);
        Check(received.Count==0,"disabled draft does not dispatch even on explicit manual flag");
        flow.Enabled=true; // Only this test object is enabled. No real action is invoked.
        string? separateDueId=null;
        string branchBDueId=flow.Nodes.Single(n=>n.Type==FlowNodeType.TrigSchedule && n.Get("time")=="05:00:00").Id;
        if(mode=="explicit-END")
        {
            var syntheticEnd=new FlowNode { Id="end", Type=FlowNodeType.ActEndFlow, Kind=FlowNodeKind.Terminate,DayBoundaryHour=4 };
            flow.Nodes.Add(syntheticEnd);
            FlowGraphRules.Connect(flow,outputs[morning.Id],syntheticEnd,"",out _);
            var isolated=ToFlow(pair,now);
            var otherClock=isolated.Nodes.Where(n=>n.Type==FlowNodeType.TrigSchedule && n.Get("time")=="05:00:00").Single();
            otherClock.Logic=FlowLogicOp.LD;
            separateDueId=otherClock.Id;
            var otherOut=isolated.Nodes.Single(n=>n.Get("actionId")==switchAction.Id);
            flow.Nodes.AddRange([otherClock,otherOut]);
            FlowGraphRules.Connect(flow,otherClock,otherOut,"",out _);
        }
        if(mode!="missed") await Tick(four);
        flow=System.Text.Json.JsonSerializer.Deserialize<AutomationFlow>(System.Text.Json.JsonSerializer.Serialize(flow))!;
        await Tick(five); await Tick(five); await Tick(five.AddSeconds(1));
        bool dueSlotCorrect=received.SequenceEqual(mode=="missed"?[switchAction.Id]:[morning.Id,switchAction.Id]) &&
            (mode!="explicit-END" ? flow.ScheduleLastTriggeredDay.ContainsKey(branchBDueId)
                : flow.EndLatchDays.Count==1 && !flow.ScheduleLastTriggeredDay.ContainsKey(branchBDueId)
                    && flow.ScheduleLastTriggeredDay.ContainsKey(separateDueId!));
        Check(dueSlotCorrect,$"real PLC due-slot, after reload and no replay: {mode}");
        if(mode=="pending")
            Check(flow.RunningActions.TryGetValue(outputs[morning.Id].Id,out var unresolved) && unresolved.IsUnconfirmed,
                "other due slot did not reset the earlier uncertain request");
        Check(switchAction.StopBgiFirst && switchAction.CloseGenshin && switchAction.StopWaitSeconds==7 && !morning.StopBgiFirst,
            "existing terminate/game/wait settings are unmodified");
    }
}

var manyNames=Enumerable.Range(0,4000).Select(i=>$"Group {i}").Append("启动").ToArray();
var big=new Catalog(manyNames,[]);
var small=new Catalog(["启动","日常"],[]);
void Measure(string label,Catalog set)
{
    const string command="下午4点5分6秒启动bgi配置组启动";
    const int repeats=400;
    for(int i=0;i<50;i++) _=Natural(command,read:_=>set);
    var watch=System.Diagnostics.Stopwatch.StartNew();
    for(int i=0;i<repeats;i++) _=Natural(command,read:_=>set);
    watch.Stop();
    Console.WriteLine($"Synthetic warm {label}: {watch.Elapsed.TotalMilliseconds/repeats*1000:F1} us/lookup (memory only)");
}
if (args.Contains("--bench",StringComparer.Ordinal)) { Measure("2 names",small); Measure("4001 names",big); }
string scope=draftOnly?"draft-only":"default";
Console.WriteLine($"Existing natural automation fixture ({scope}): {checks-failed}/{checks} passed, {failed} failed");
int priorChecks = checks, priorFailures = failed;
Catalog Farms(Target target) => target.User == "A3" ? new(["锄地"], []) : new([], ["锄地"]);
var early = Natural("每天凌晨四点帮A3跑锄地", read: Farms);
Check(early is { BgiTask: BgiKind.ScriptGroup } && early.Times.SequenceEqual([new TimeOnly(4,0)]) &&
    early.Accounts.Single().User == "A3" && early.Groups.Single() == "锄地", "compact daily spoken farming request resolves to A3's exact group");
Check(early != null && Natural("每天凌晨四点帮 A3 跑一趟锄地", read: Farms)?.SameAs(early) == true &&
    Natural("凌晨四点给 A3 运行锄地吧", read: Farms)?.SameAs(early) == true,
    "spoken variants produce the same verified daily plan");
Check(Natural("每天凌晨四点帮A4跑锄地", read: Farms)?.BgiTask == BgiKind.OneDragon,
    "the same name is resolved against the indicated account's own catalogue");
string taskChoices = Clarify("每天凌晨四点帮A3跑锄地", _ => new(["锄地"], ["锄地"]));
Check(taskChoices.Contains("配置组“锄地”") && taskChoices.Contains("一条龙“锄地”"),
    "task kind ambiguity lists the real choices and does not generate");
Target[] matchingCaptions = [new("1", "A3", "测试账号"), new("2", "A4", "测试账号")];
Check(!TryPlan("每天凌晨四点帮测试账号跑锄地", matchingCaptions, null, Groups, now, out _,
    out var accountChoices, readCatalog: Farms) && accountChoices.Contains("A3、A4"),
    "same account caption lists the actual matching users");
Check(Natural("每天凌晨四点帮A3跑锄底", read: Farms) == null &&
    Natural("每天凌晨四点帮A3跑锄地，忙就跳过，五点再试，跑完通知我，先别启用", read: Farms) == null &&
    Natural("每天凌晨四点帮A3跑锄地；跑完提醒我", read: Farms) == null,
    "unknown tasks and requests with unimplemented conditions never silently produce a partial plan");

const string clarifyPrompt="每天凌晨四点帮测试账号跑锄地";
Clarification? requested=null;
int directoryReads=0;
Catalog ReadAmbiguous(Target target)
{
    directoryReads++;
    return target.User=="A3" ? new(["锄地"],["锄地"]) : new([],["锄地"]);
}
Check(!TryPlan(clarifyPrompt, matchingCaptions, null, Groups, now, out _, out _,
    readCatalog:ReadAmbiguous, ask:value=>requested=value) &&
    requested?.Choices.Select(choice=>choice.Label).SequenceEqual(["A3","A4"]) == true && directoryReads==0,
    "unclear account asks only which configured account, before reading task directories");
var chosenAccount=requested!.Choices[0];
requested=null;
Check(!TryPlan(clarifyPrompt, matchingCaptions, null, Groups, now, out _, out _,
    readCatalog:ReadAmbiguous, answers:[chosenAccount], ask:value=>requested=value) &&
    requested?.Choices.Select(choice=>choice.Label).SequenceEqual(["配置组「锄地」","一条龙「锄地」"]) == true && directoryReads==1,
    "chosen account now asks only which exact known task kind");
var chosenTask=requested!.Choices[0];
Check(TryPlan(clarifyPrompt, matchingCaptions, null, Groups, now, out var clarified, out _,
    readCatalog:ReadAmbiguous, answers:[chosenAccount,chosenTask]) &&
    clarified?.Accounts.Single().User=="A3" && clarified.BgiTask==BgiKind.ScriptGroup &&
    clarified.Times.Single()==new TimeOnly(4,0) && !ToFlow(clarified,now).Enabled,
    "structured answers keep the original four o'clock prompt and open only a disabled draft");
var changedAccounts=matchingCaptions.Select(target=>target.Id==chosenAccount.Account!.Id
    ? target with { Caption="changed" } : target).ToArray();
Check(!TryPlan(clarifyPrompt, changedAccounts, null, Groups, now, out _, out _,
    readCatalog:ReadAmbiguous, answers:[chosenAccount,chosenTask]),
    "stale account answer is never silently retargeted to the remaining account");
Check(!TryPlan(clarifyPrompt, matchingCaptions, null, Groups, now, out _, out _,
    readCatalog:_=>new([],["锄地"]), answers:[chosenAccount,chosenTask]),
    "disappeared selected task kind does not fall through to the other kind");
const string change = "把五点改到五点半";
Check(ReviewTimeChange(change, null, now, out _, out _) == ParseDisposition.Rejected,
    "creation context rejects a time edit without an open draft");
var initial = Natural("每天 04:00、05:00 为 A3 执行配置组“锄地”", read: Farms)
    ?? throw new InvalidOperationException("Expected the existing multitime generation mode.");
var timeDraft = ToFlow(initial, now);
string[] nodeIds = timeDraft.Nodes.Select(node => node.Id).ToArray();
var clocks = timeDraft.Nodes.Where(node => node.Type == FlowNodeType.TrigSchedule).ToArray();
Check(ReviewTimeChange(change, timeDraft, now, out var edit, out _) == ParseDisposition.Parsed &&
    edit?.NodeId == clocks[1].Id && clocks[1].Get("time") == "05:00:00" && edit.After == "05:30:00",
    "preview identifies the original 05:00 trigger and leaves the draft untouched");
Check(edit != null && ApplyTimeChange(change, timeDraft, now, edit) &&
    clocks[0].Get("time") == "04:00:00" && clocks[1].Get("time") == "05:30:00" &&
    timeDraft.Nodes.Select(node => node.Id).SequenceEqual(nodeIds) && timeDraft.Edges.Count == 4 && !timeDraft.Enabled,
    "confirmation changes exactly the existing node in the disabled draft");
Check(edit != null && !ApplyTimeChange(change, timeDraft, now, edit) &&
    ReviewTimeChange("把五点半改到凌晨四点", timeDraft, now, out _, out _) == ParseDisposition.Rejected,
    "stale review and target-time collision cannot overwrite a node");
var eveningPlan = initial with { Times = [new TimeOnly(17,0)] };
var eveningDraft = ToFlow(eveningPlan, now);
Check(ReviewTimeChange(change, eveningDraft, now, out var evening, out _) == ParseDisposition.Parsed &&
    evening?.After == "17:30:00", "ambiguous target period inherits the unique matched evening source");
Check(ReviewTimeChange("Move 17:00 to 18:30", eveningDraft, now, out var englishEdit, out _) == ParseDisposition.Parsed &&
    englishEdit?.After == "18:30:00", "explicit English clock edit uses the existing node");
var ambiguousDraft = ToFlow(initial with { Times = [new TimeOnly(5,0),new TimeOnly(17,0)] }, now);
Check(ReviewTimeChange(change, ambiguousDraft, now, out _, out var timeChoices) == ParseDisposition.Rejected &&
    timeChoices.Contains("05:00:00") && timeChoices.Contains("17:00:00"),
    "ambiguous morning/evening sources list both nodes rather than guessing");
ambiguousDraft.Enabled = true;
Check(ReviewTimeChange("把 05:00 改到 06:00", ambiguousDraft, now, out _, out _) == ParseDisposition.Rejected,
    "an enabled flow is never eligible for draft time edits");
Console.WriteLine($"Spoken draft and time-edit fixture: {(checks-priorChecks)-(failed-priorFailures)}/{checks-priorChecks} checks passed");
int beforeBusy = checks, busyFailures = failed;
const string busyPrompt = "A3 每天四点跑锄地，忙着就跳过这次；五点再试";
Check(ParseBusySkip(busyPrompt, out var retryRequest, out _) == ParseDisposition.Parsed && retryRequest != null &&
    Natural(retryRequest.InitialPrompt, read: Farms)?.Groups.Single() == "锄地",
    "spoken busy-skip clauses preserve the existing account and named task lookup");
var firstAttempt = Natural("A3 每天四点跑锄地", read: Farms)!;
var retryReview = ReviewBusySkip(firstAttempt, retryRequest!, out _);
Check(retryReview?.RetryAt == new TimeOnly(5,0) && retryReview.Initial.Times.Single() == new TimeOnly(4,0) &&
    retryReview.Preview.Contains("独立检查") && retryReview.Preview.Contains("忙碌或未知则跳过") &&
    retryReview.Preview.Contains("不重复提交") && Natural(busyPrompt, read: Farms) == null,
    "separate scheduled checks, unavailable status and same-day submission fencing are reviewed without generating a runnable flow");
Check(ReviewBusySkip(firstAttempt, retryRequest! with { RetryAt = new TimeOnly(4,0) }, out _) == null,
    "a retry cannot duplicate today's first time");
const string negatedBusy = "A3 每天四点跑锄地，忙着就不要跳过这次；五点再试";
Check(ParseBusySkip(negatedBusy, out _, out _) == ParseDisposition.NoMatch && Natural(negatedBusy, read: Farms) == null &&
    ParseBusySkip(busyPrompt + "；跑完叫我一声", out _, out _) == ParseDisposition.NoMatch,
    "negation and added completion notifications do not silently become a partial retry arrangement");
Console.WriteLine($"Busy-skip pending review: {(checks-beforeBusy)-(failed-busyFailures)}/{checks-beforeBusy} checks passed");
return failed==0?0:1;
