using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Services;

public static class PlcScanCheck
{
    static int fails;
    static void Check(bool ok,string text){Console.WriteLine((ok?"ok   ":"FAIL ")+text);if(!ok)fails++;}
    static FlowNode C(string id,FlowNodeType type=FlowNodeType.CondTimeRange)=>new(){Id=id,Kind=FlowNodeKind.Condition,Type=type};
    static FlowNode A(string id,FlowNodeType type=FlowNodeType.ActRunAction)=>new(){Id=id,Kind=FlowNodeKind.Action,Type=type};
    static FlowNode End(string id="end")=>new(){Id=id,Kind=FlowNodeKind.Terminate,Type=FlowNodeType.ActEndFlow,DayBoundaryHour=4};
    static bool dailyDaily(AutomationFlow f,string expected)=>f.DailyLatchKey==expected;
    static void Link(AutomationFlow f,FlowNode a,FlowNode b)=>FlowGraphRules.Connect(f,a,b,"",out _);
    static AutomationFlow Graph(bool end=false)
    {
        var f=new AutomationFlow();var c=C("c");var a=A("a");f.Nodes.AddRange(new[]{c,a});Link(f,c,a);
        if(end){var e=End();f.Nodes.Add(e);Link(f,a,e);}f.EnsurePlcModel();return f;
    }
    static Task<FlowActionResult> Ok(FlowNode n)=>Task.FromResult(new FlowActionResult{Ok=true,Message="ok"});
    static Task<FlowRunner.RunResult> Scan(AutomationFlow f,Func<FlowNode,bool> read,Action<FlowNode>? write=null,DateTime? at=null,Func<FlowActionResult,Task>? checkpoint=null)
        =>PlcScanEngine.ScanAsync(f,n=>Task.FromResult<PlcSignal>(read(n)),n=>{write?.Invoke(n);return Ok(n);},now:at,checkpoint:checkpoint);

    private static async Task ManualDragonFailure()
    {
        var flow = new AutomationFlow();
        var manual = C("manual", FlowNodeType.TrigManual);
        var dragon = A("dragon", FlowNodeType.ActStartOneDragon);
        var gate = C("gate", FlowNodeType.CondBgiActive);
        var end = End();
        flow.Nodes.AddRange([manual, dragon, gate, end]);
        Link(flow, manual, dragon);
        Link(flow, dragon, gate);
        Link(flow, gate, end);
        int requests = 0;
        var now = DateTime.Now;
        Task<FlowRunner.RunResult> Click() => PlcScanEngine.ScanAsync(flow,
            n => Task.FromResult<PlcSignal>(n == manual),
            _ => Task.FromResult(++requests == 1
                ? new FlowActionResult { Message = "游戏窗口已最小化，一条龙未启动。" }
                : new FlowActionResult { Ok = true, Message = "已启动" }), manual: true, now: now);
        var failed = await Click();
        Check(!failed.Passed && failed.Message.Contains("最小化") && flow.LastRunOk == false &&
            flow.TodayCounts(now) == (0, 1) && !flow.RunningActions.ContainsKey(dragon.Id),
            "一条龙前置失败时不计成功，不锁存等待后续动作");
        var retry = await Click();
        Check(requests == 2 && retry.Passed && flow.TodayCounts(now) == (1, 1),
            "一条龙明确失败后可立即手动再运行");
        await Click();
        Check(requests == 2, "已确认启动且后续条件未满足时不重复投送");
    }

    private static async Task ManualLoginDelay(bool live)
    {
        var flow = new AutomationFlow();
        var start = C("start", FlowNodeType.TrigManual);
        var offline = C("offline", FlowNodeType.CondSessionState);
        var login = A("login", FlowNodeType.ActSessionLogin);
        var delay = A("wait", FlowNodeType.ActDelay);
        delay.Set("seconds", "30");
        var online = C("online", FlowNodeType.TrigSessionOnline);
        var dragon = A("dragon", FlowNodeType.ActStartOneDragon);
        flow.Nodes.AddRange([start, offline, login, delay, online, dragon]);
        for (int i = 1; i < flow.Nodes.Count; i++) Link(flow, flow.Nodes[i - 1], flow.Nodes[i]);
        var now = DateTime.Now;
        var elapsed = new System.Diagnostics.Stopwatch();
        int logins = 0, reads = 0, starts = 0;
        bool connected = false;
        bool Read(FlowNode node, bool manual)
        {
            if (node == start) return manual;
            if (node == offline) return logins == 0;
            if (node != online) throw new InvalidOperationException(node.Id);
            reads++;
            return connected;
        }
        Task<FlowRunner.RunResult> ScanAt(bool manual) => PlcScanEngine.ScanWithCausesAsync(flow,
            n => Task.FromResult<PlcSignal>(Read(n, manual)),
            (n, _) =>
            {
                if (n == login)
                {
                    logins++;
                    if (!live) now = now.AddSeconds(6);
                    elapsed.Restart();
                }
                if (n == dragon) starts++;
                return Ok(n);
            }, false, manual, now: live ? DateTime.Now : now, delayClock: () => live ? DateTime.Now : now);

        var first = await ScanAt(true);
        Check(first.Message.Contains("30 秒") && !first.Steps.Any(step => step.StartsWith(online.Title))
            && logins == 1 && reads == 0 && flow.RuntimeStates[online.Id].Deferred && flow.SatisfiedContacts.Contains(start.Id),
            "手动登录成功后开始等待，保留手动信号，未读取或报告下游会话状态");
        if (!live) Check(flow.DelayUntil[delay.Id] == now.AddSeconds(30), "登录耗时不抵扣等待时间");
        connected = true;
        if (live) await Task.Delay(29000);
        else now = now.AddSeconds(29);
        await ScanAt(false);
        await ScanAt(true);
        Check(logins == 1 && reads == 0 && starts == 0, "第 29 秒重扫和重复点击不重登、不提前判定");
        if (live) await Task.Delay(1100);
        else now = now.AddSeconds(1);
        connected = live;
        var due = await ScanAt(false);
        if (live) Console.WriteLine($"First downstream sample at {elapsed.Elapsed.TotalSeconds:F3}s");
        else
        {
            Check(reads == 1 && starts == 0 && !flow.RuntimeStates[online.Id].Deferred && flow.SatisfiedContacts.Contains(start.Id)
                && due.Steps.Any(step => step.Contains("等待条件满足")),
                "到期时尚未上线，仍保留本轮");
            connected = true;
            now = now.AddSeconds(2);
            await ScanAt(false);
        }
        await ScanAt(false);
        Check(starts == 1 && logins == 1 && flow.DelayUntil.Count == 0 && flow.SatisfiedContacts.Count == 0,
            "等待后按最新状态启动一次一条龙，本轮结束释放锁存");
    }

    private static async Task PathNotifications()
    {
        var at = new DateTime(2026, 11, 18, 12, 0, 0);
        var events = new List<(HashSet<string> Path, bool Failed)>();
        async Task Finished(HashSet<string> path, bool failed)
        {
            await Task.Yield();
            events.Add((path, failed));
        }
        Task<FlowRunner.RunResult> Run(AutomationFlow flow, int second, Func<FlowNode, bool> read,
            Func<FlowNode, Task<FlowActionResult>>? write = null) =>
            PlcScanEngine.ScanWithCausesAsync(flow, n => Task.FromResult<PlcSignal>(read(n)),
                (n, _) => write == null ? Ok(n) : write(n), false, now: at.AddSeconds(second), pathFinished: Finished);

        var flow = Graph();
        var start = C("start");
        var record = A("record");
        var delay = A("delay", FlowNodeType.ActDelay);
        delay.Set("seconds", "5");
        var finish = End();
        flow.Nodes.AddRange([start, record, delay, finish]);
        Link(flow, start, record); Link(flow, record, delay); Link(flow, delay, finish);
        await Run(flow, 0, n => n == start);
        await Run(flow, 1, _ => false);
        Check(events.Count == 0, "串联动作成功、等待挂起和空扫描均不通知收尾");
        await Run(flow, 2, n => n.Id == "c");
        Check(events.Count == 1 && !events[0].Failed && events[0].Path.SetEquals(["c", "a"]),
            "独立普通末端只通知自己的连通分支");
        await Run(flow, 5, _ => false);
        await Run(flow, 6, n => n == start);
        Check(events.Count == 2 && !events[1].Failed && events[1].Path.SetEquals(["start", "record", "delay", "end"]),
            "等待到期到达当天完成后通知一次，后续扫描不重复");

        events.Clear();
        var failure = Graph();
        var sibling = A("sibling");
        failure.Nodes.Add(sibling);
        Link(failure, failure.FindNode("c")!, sibling);
        await Run(failure, 0, _ => true, n => Task.FromResult(new FlowActionResult { Ok = n == sibling }));
        await Run(failure, 1, _ => false);
        Check(events.Count == 1 && events[0].Failed && events[0].Path.SetEquals(["c", "a", "sibling"]),
            "同一分支成功和失败并存只通知一次失败");

        events.Clear();
        foreach (bool daily in new[] { false, true })
        {
            var pending = Graph(daily);
            var unknown = A("unknown");
            pending.Nodes.Add(unknown);
            Link(pending, pending.FindNode("c")!, unknown);
            var result = await Run(pending, 0, _ => true, n => n == unknown
                ? Task.FromResult(new FlowActionResult { OutcomeUnknown = true }) : Ok(n));
            await Run(pending, 1, _ => true);
            Check(result.OutcomeUnknown && events.Count == 0, (daily ? "当天完成" : "普通末端") + "有待确认回执不通知收尾");
        }

        foreach (bool daily in new[] { false, true })
        {
            events.Clear();
            var reset = Graph();
            var wait = A("wait", FlowNodeType.ActDelay);
            reset.Nodes.Add(wait);
            Link(reset, reset.FindNode("a")!, wait);
            if (daily) { var end = End(); reset.Nodes.Add(end); Link(reset, wait, end); }
            await Run(reset, 0, _ => true);
            reset.RunResetRequested = true;
            bool notifiedBeforeRestart = false;
            await Run(reset, 1, _ => true, n => { notifiedBeforeRestart = events.Count == 1; return Ok(n); });
            Check(notifiedBeforeRestart && events.Count == 1 && !events[0].Failed && events[0].Path.SetEquals(reset.Nodes.Select(n => n.Id)),
                (daily ? "有 END" : "无 END") + "手动重置先通知旧轮结束，再执行新轮");
        }
    }

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--manual-delay-live"]) { await ManualLoginDelay(true); return fails; }
        await ManualLoginDelay(false);
        await ManualDragonFailure();
        await PathNotifications();
        var t=new DateTime(2026,11,18,4,0,0);
        // 无 END：循环执行——条件重新满足就再次执行，不设日界。
        int count=0;var f=Graph();
        await Scan(f,_=>true,_=>count++,t);Check(count==1&&!f.IsDailyComplete,"无 END 完成一轮不写日界锁存");
        await Scan(f,_=>false,_=>count++,t.AddSeconds(1));Check(count==1&&!f.RuntimeStates["c"].Value,"完成后实时灯继续反映当前条件");
        await Scan(f,_=>true,_=>count++,t.AddSeconds(2));Check(count==2,"无 END 条件重新满足可循环执行");
        Check(count==2,"无 END 循环执行（每轮完成都会重新获取条件）");

        var log=C("log",FlowNodeType.CondLogContains);var state=C("state");var timedOut=A("a");
        var timed=new AutomationFlow();timed.Nodes.AddRange(new[]{log,state,timedOut});Link(timed,log,state);Link(timed,state,timedOut);timed.EnsurePlcModel();int timedCount=0;
        Task<FlowRunner.RunResult> Timed(bool hit,bool ready,DateTime at)=>Scan(timed,n=>n.Id=="log"?hit:ready,_=>timedCount++,at);
        await Timed(true,false,t);Check(timedCount==0&&timed.SatisfiedContacts.Contains("log"),"瞬时 A 先满足并保留，等待状态 B");
        var timedResult=await Timed(false,true,t.AddHours(3));Check(timedCount==1&&!timed.RuntimeStates["log"].Value,"无超时；锁存触点熄灭，状态 B 仍可继续");Console.WriteLine("  detail: "+string.Join(" | ",timedResult.Steps));
        await Timed(false,false,t.AddHours(4));Check(timedCount==1,"无 END 断开后不重复执行");
        await Timed(true,true,t.AddHours(5));Check(timedCount==2,"无 END 可持续循环触发");

        var groupStatus = C("group", FlowNodeType.CondScriptGroupState);
        var timeGate = C("time");
        var groupAction = A("group-action");
        var groupFlow = new AutomationFlow { Nodes = [groupStatus, timeGate, groupAction] };
        Link(groupFlow, groupStatus, timeGate);
        Link(groupFlow, timeGate, groupAction);
        int groupActions = 0;
        Task ScanGroup(PlcSignal signal, bool timeReady, DateTime at) => PlcScanEngine.ScanAsync(groupFlow,
            n => Task.FromResult(n == groupStatus ? signal : new PlcSignal(timeReady)),
            n => { groupActions++; return Ok(n); }, now: at);
        await ScanGroup(new PlcSignal(true) { ObservedGroupState = "Finished" }, false, t);
        await ScanGroup(new PlcSignal(false) { ObservedGroupState = "Running" }, true, t.AddSeconds(1));
        Check(groupActions == 0 && groupFlow.RuntimeStates["group"].ObservedGroupState == "Running",
            "配置组重跑后，旧完成不为时段分支导通");
        groupStatus.Negated = true;
        groupStatus.Set("latch", "true");
        groupFlow.SatisfiedContacts.Add(groupStatus.Id);
        await ScanGroup(new PlcSignal(false, false), true, t.AddSeconds(2));
        Check(groupActions == 0 && !groupFlow.RuntimeStates["group"].Available,
            "配置组数据不可用时，取反和已有锁存都不导通");

        var process=C("process",FlowNodeType.CondProcessExists);process.Set("expect","存在");var missingAction=A("a");var waitAppear=new AutomationFlow();waitAppear.Nodes.AddRange(new[]{process,missingAction});Link(waitAppear,process,missingAction);waitAppear.EnsurePlcModel();int appeared=0;
        await Scan(waitAppear,_=>false,_=>appeared++,t);await Scan(waitAppear,_=>false,_=>appeared++,t.AddMinutes(10));await Scan(waitAppear,_=>true,_=>appeared++,t.AddMinutes(11));
        Check(appeared==1,"进程不存在时等待出现，方向正确");
        var waitGone=Graph();waitGone.FindNode("c")!.Type=FlowNodeType.CondProcessExists;waitGone.FindNode("c")!.Set("expect","不存在");int gone=0;
        await Scan(waitGone,_=>false,_=>gone++,t);await Scan(waitGone,_=>true,_=>gone++,t.AddMinutes(20));Check(gone==1,"进程存在时等待消失，方向正确");

        // A second leaf outside the BGI branch must not consume the receipt.
        var receiptFan = new AutomationFlow();
        var timeTrigger = C("time", FlowNodeType.TrigSchedule);
        var dispatch = A("dispatch");
        var tool = A("tool");
        var confirmed = C("confirmed", FlowNodeType.CondBgiTaskCompleted);
        confirmed.Set("task", dispatch.Id);
        confirmed.BranchMode = FlowBranchMode.Choice;
        var routeA = C("routeA");
        var routeB = C("routeB");
        var collectA = A("collectA");
        var collectB = A("collectB");
        var independentTrigger = C("independentTrigger");
        var independent = A("independent");
        receiptFan.Nodes.AddRange(new[] {timeTrigger,dispatch,tool,confirmed,routeA,routeB,collectA,collectB,independentTrigger,independent});
        Link(receiptFan,timeTrigger,dispatch); Link(receiptFan,timeTrigger,tool); Link(receiptFan,dispatch,confirmed);
        Link(receiptFan,confirmed,routeA); Link(receiptFan,confirmed,routeB);
        Link(receiptFan,routeA,collectA); Link(receiptFan,routeB,collectB); Link(receiptFan,independentTrigger,independent);
        receiptFan.EnsurePlcModel();
        var calls = new List<string>();
        Task<FlowActionResult> Dispatch(FlowNode node)
        {
            calls.Add(node.Id);
            return Task.FromResult(new FlowActionResult { Ok=true, BgiRun=node == dispatch ?
                new FlowBgiRunReceipt("game","group",false,123,t.ToUniversalTime(),t.Date,0,"id","hash") : null });
        }
        await PlcScanEngine.ScanAsync(receiptFan,n=>Task.FromResult<PlcSignal>(n == timeTrigger || n == independentTrigger),Dispatch,now:t);
        Check(receiptFan.RunCount==1 && receiptFan.SatisfiedContacts.Contains("time") && receiptFan.ActionResults["dispatch"].BgiRun?.Pid==123 &&
            !receiptFan.ActionResults.ContainsKey("independent"),"并行脚本不清空任务回执，独立流程可先完成");
        receiptFan = JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(receiptFan))!;
        await Scan(receiptFan,_=>false,n=>calls.Add(n.Id),t.AddSeconds(1));
        Check(calls.Count==3 && receiptFan.ActionResults["dispatch"].BgiRun?.Pid==123, "重启后等待本次任务，不重发脚本或配置组");
        await Scan(receiptFan,n=>n.Id is "confirmed" or "routeA",n=>calls.Add(n.Id),t.AddHours(2));
        await Scan(receiptFan,_=>false,n=>calls.Add(n.Id),t.AddHours(2).AddSeconds(1));
        Check(calls.Count==4 && calls.Last()=="collectA" && receiptFan.RunCount==2 && receiptFan.ActionResults.Count==0,
            "完成后只执行命中的收尾分支并释放本轮");

        var parallel=new AutomationFlow();var pc=C("c",FlowNodeType.TrigLogMatch);var d1=A("delay1",FlowNodeType.ActDelay);d1.Set("seconds","0");var d2=A("delay2",FlowNodeType.ActDelay);d2.Set("seconds","10");var left=A("left");var right=A("right");var pe=End();parallel.Nodes.AddRange(new[]{pc,d1,d2,left,right,pe});Link(parallel,pc,d1);Link(parallel,pc,d2);Link(parallel,d1,left);Link(parallel,d2,right);Link(parallel,left,pe);Link(parallel,right,pe);parallel.EnsurePlcModel();var ran=new HashSet<string>();
        await Scan(parallel,_=>true,n=>ran.Add(n.Id),t);Check(ran.SetEquals(new[]{"left"})&&!parallel.RunComplete,"并行第一条完成后不提前收尾或写 END");
        ran.Clear();var copy=JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(parallel))!;
        await Scan(copy,_=>false,n=>ran.Add(n.Id),t.AddSeconds(5));Check(ran.Count==0&&!copy.RunComplete,"重启保留并行选择，不重复成功动作或跳过等待");
        await Scan(copy,_=>false,n=>ran.Add(n.Id),t.AddSeconds(10));Check(ran.SetEquals(new[]{"right"})&&copy.RunComplete&&copy.DailyLatchKey=="2026-11-18","全部并行动作完成后才 END");

        var select=new AutomationFlow();var sc=C("c");sc.BranchMode=FlowBranchMode.Choice;var yes=C("yes");yes.Logic=FlowLogicOp.AND;var no=C("no");no.Logic=FlowLogicOp.AND;no.Negated=true;var sa=A("a");var sb=A("b");select.Nodes.AddRange(new[]{sc,yes,no,sa,sb});Link(select,sc,yes);Link(select,sc,no);Link(select,yes,sa);Link(select,no,sb);select.EnsurePlcModel();var selectedRan=new List<string>();
        var selectResult=await Scan(select,_=>true,n=>selectedRan.Add(n.Id),t);Check(selectedRan.SequenceEqual(new[]{"a"})&&!select.IsDailyComplete,"选择分支只执行满足的一路");Console.WriteLine("  select: "+string.Join("/",selectedRan)+" latch="+select.IsDailyComplete+" | "+string.Join(" | ",selectResult.Steps));

        var branchFlow = new AutomationFlow();
        var branchRoot = C("root");
        branchRoot.BranchMode = FlowBranchMode.Choice;
        branchFlow.Nodes.Add(branchRoot);
        var branchEnd = End();
        branchFlow.Nodes.Add(branchEnd);
        for (int i = 0; i < 4; i++)
        {
            var condition = C("route" + i);
            var executor = A("out" + i);
            branchFlow.Nodes.AddRange(new[] { condition, executor });
            Link(branchFlow, branchRoot, condition);
            Link(branchFlow, condition, executor);
            if (i == 3) Link(branchFlow, executor, branchEnd);
        }
        var branchRuns = new List<string>();
        async Task RunBranch(int index, int seconds) =>
            await Scan(branchFlow, n => n.Id == "root" || n.Id == "route" + index,
                n => branchRuns.Add(n.Id), t.AddSeconds(seconds));
        await RunBranch(2, 0);
        await RunBranch(0, 1);
        Check(branchRuns.SequenceEqual(new[] { "out2", "out0" }) && branchFlow.DailyLatchKey.Length == 0
            && branchFlow.SatisfiedContacts.Count == 0, "四条支路中，走任意普通结尾都清锁存并可再次触发");
        await RunBranch(3, 2);
        await RunBranch(1, 3);
        Check(branchRuns.SequenceEqual(new[] { "out2", "out0", "out3" }) && PlcLogic.IsDailyComplete(branchFlow, t),
            "只有实际走到 END 的支路才锁住当天");

        var serial = new AutomationFlow();
        var serialRoot = C("root");
        var one = A("one");
        var wait = A("wait", FlowNodeType.ActDelay);
        wait.Set("seconds", "5");
        var later = C("ready");
        var three = A("three");
        var four = A("four");
        var otherRoot = C("other");
        var other = A("otherOut");
        serial.Nodes.AddRange(new[] { serialRoot, one, wait, later, three, four, otherRoot, other });
        Link(serial, serialRoot, one);
        Link(serial, one, wait);
        Link(serial, wait, later);
        Link(serial, later, three);
        Link(serial, three, four);
        Link(serial, otherRoot, other);
        var serialRuns = new List<string>();
        await Scan(serial, n => n.Id == "root", n => serialRuns.Add(n.Id), t);
        await Scan(serial, n => n.Id == "other", n => serialRuns.Add(n.Id), t.AddSeconds(5));
        Check(serialRuns.SequenceEqual(new[] { "one", "otherOut" }) && serial.SatisfiedContacts.SetEquals(new[] { "root" }),
            "独立执行器收尾不会清除串联流程的锁存");
        await Scan(serial, n => n.Id == "ready", n => serialRuns.Add(n.Id), t.AddSeconds(10));
        await Scan(serial, _ => false, n => serialRuns.Add(n.Id), t.AddSeconds(11));
        Check(serialRuns.SequenceEqual(new[] { "one", "otherOut", "three", "four" }) && serial.SatisfiedContacts.Count == 0,
            "四个串联执行器走到最后一个才清锁存，已完成执行器各执行一次");

        var fan = new AutomationFlow();
        var fanRoot = C("root");
        var instantExecutor = A("instant");
        var laterExecutor = A("wait", FlowNodeType.ActDelay);
        laterExecutor.Set("seconds", "30");
        fan.Nodes.AddRange(new[] { fanRoot, instantExecutor, laterExecutor });
        Link(fan, fanRoot, instantExecutor);
        Link(fan, fanRoot, laterExecutor);
        await Scan(fan, _ => true, null, t);
        Check(fan.RunCount == 1 && fan.SatisfiedContacts.Count == 0 && fan.DelayUntil.Count == 0,
            "多路均无 END 时，任一结尾完成便结束本轮");

        var canvas = new AutomationFlow();
        var scheduleA = C("A");
        var immediate = A("immediate");
        var endA = End("endA");
        endA.DayBoundaryHour = 0;
        var scheduleB = C("B");
        var waitB = A("waitB", FlowNodeType.ActDelay);
        waitB.Set("seconds", "5");
        var afterWait = A("afterWait");
        var endB = End("endB");
        var scheduleC = C("C");
        var repeat = A("repeat");
        canvas.Nodes.AddRange(new[] { scheduleA, immediate, endA, scheduleB, waitB, afterWait, endB, scheduleC, repeat });
        Link(canvas, scheduleA, immediate); Link(canvas, immediate, endA);
        Link(canvas, scheduleB, waitB); Link(canvas, waitB, afterWait); Link(canvas, afterWait, endB);
        Link(canvas, scheduleC, repeat);
        var canvasRuns = new List<string>();
        var night = new DateTime(2026, 11, 18, 23, 59, 45);
        await Scan(canvas, _ => true, n => canvasRuns.Add(n.Id), night);
        Check(PlcLogic.IsEndComplete(canvas, endA, night) && canvas.DelayUntil.ContainsKey(waitB.Id)
            && !PlcLogic.IsDailyComplete(canvas, night), "第一个 END 只锁自己的流程，其他流程的等待继续");
        canvas = JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(canvas))!;
        await Scan(canvas, n => n.Id != "B", n => canvasRuns.Add(n.Id), night.AddSeconds(5));
        await Scan(canvas, _ => true, n => canvasRuns.Add(n.Id), night.AddSeconds(6));
        Check(canvasRuns.Count(id => id == "immediate") == 1 && canvasRuns.Count(id => id == "afterWait") == 1
            && canvasRuns.Count(id => id == "repeat") == 3 && canvas.EndLatchDays.Count == 2,
            "两个独立 END 分别持久化，无 END 流程当天继续循环");
        await Scan(canvas, _ => true, n => canvasRuns.Add(n.Id), night.AddSeconds(15));
        Check(canvasRuns.Count(id => id == "immediate") == 2 && canvasRuns.Count(id => id == "afterWait") == 1
            && canvasRuns.Count(id => id == "repeat") == 4, "午夜日界只重新开放自己的流程，04:00 流程仍保持暂停");

        // 有 END：日界来自 END 节点（00:00 / 04:00），到日界自动重置并重新开始。
        var daily=Graph(true);daily.EndNode!.DayBoundaryHour=4;int dailyCount=0;
        await Scan(daily,_=>true,_=>dailyCount++,new DateTime(2026,11,18,3,59,59));
        Check(dailyDaily(daily,"2026-11-17"),"04:00 前写入前一业务日，END 记录今日已执行");
        await Scan(daily,_=>true,_=>dailyCount++,new DateTime(2026,11,18,3,59,59).AddSeconds(1));Check(dailyCount==2,"到 END 日界自动重置并重新执行");
        await Scan(daily,_=>true,_=>dailyCount++,new DateTime(2026,11,18,12,0,0));Check(dailyCount==2,"END 同一日内不再扫描");
        daily.RunResetRequested=true;
        await Scan(daily,_=>true,_=>dailyCount++,new DateTime(2026,11,18,12,1,0));Check(dailyCount==3,"手动清除今日标记后可当天重跑");

        // 双向开关：先设为今日不运行，再恢复今日运行。
        daily.ToggleTodayRequested=false;
        await Scan(daily,_=>true,_=>dailyCount++,new DateTime(2026,11,18,12,2,0));
        Check(dailyCount==3&&PlcLogic.IsDailyComplete(daily,t.AddHours(8)),"可手动设为今日不运行，且不再执行");
        await Scan(daily,_=>true,_=>dailyCount++,new DateTime(2026,11,18,12,3,0));Check(dailyCount==3,"设为今日不运行后持续不再扫描");
        daily.ToggleTodayRequested=true;
        var restored=await Scan(daily,_=>true,_=>dailyCount++,new DateTime(2026,11,18,12,4,0));
        Console.WriteLine("  restore: count="+dailyCount+" latch='"+daily.DailyLatchKey+"' complete="+daily.IsDailyComplete+" msg="+restored.Message+" | "+string.Join(" | ",restored.Steps));
        Check(dailyCount==4&&!daily.IsDailyComplete,"可手动恢复今日运行并立即执行");
        await Scan(daily,_=>true,_=>dailyCount++,new DateTime(2026,11,18,12,5,0));
        Check(dailyCount==5,"恢复后可持续运行直到再次到达 END");

        var fail=Graph(true);int attempts=0;
        async Task<FlowRunner.RunResult> Fail(bool value,bool ok,DateTime at)=>await PlcScanEngine.ScanAsync(fail,_=>Task.FromResult<PlcSignal>(value),_=>{attempts++;return Task.FromResult(new FlowActionResult{Ok=ok,Message="result"});},now:at);
        await Fail(true,false,t);await Fail(true,false,t.AddSeconds(1));Check(attempts==1&&!fail.RunComplete,"失败不盲重试且不提前 END");
        await Fail(false,true,t.AddSeconds(2));await Fail(true,true,t.AddSeconds(3));Check(attempts==2&&fail.RunComplete,"失败输入断开后允许重试");

        var unknown=Graph();unknown.FindNode("c")!.Negated=true;int unknownOuts=0;
        await PlcScanEngine.ScanAsync(unknown,_=>Task.FromResult(new PlcSignal(false,false)),n=>{unknownOuts++;return Ok(n);},now:t);Check(unknownOuts==0&&!unknown.RuntimeStates["c"].Available,"未知输入不能因 NOT 导通");

        var directEnd=new AutomationFlow();var dc=C("c");var de=End();directEnd.Nodes.AddRange(new[]{dc,de});Link(directEnd,dc,de);directEnd.EnsurePlcModel();
        await Scan(directEnd,_=>true,null,t);Check(PlcLogic.IsDailyComplete(directEnd,t),"条件直达 END 无普通动作也完成并锁存");
        var isoA=Graph();var isoB=Graph();int isoCount=0;
        await PlcScanEngine.ScanAsync(isoA,_=>Task.FromResult<PlcSignal>(false),n=>{isoCount++;return Ok(n);},now:t);
        await PlcScanEngine.ScanAsync(isoB,_=>Task.FromResult<PlcSignal>(true),n=>{isoCount++;return Ok(n);},now:t);
        Check(isoA.SatisfiedContacts.Count==0&&!isoB.IsDailyComplete&&isoCount==1,"流程 A 等待不阻塞 B，无 END 循环状态互不污染");
        var interrupted=Graph();int interruptCount=0;
        try{await PlcScanEngine.ScanAsync(interrupted,_=>Task.FromResult<PlcSignal>(true),n=>{interruptCount++;throw new InvalidOperationException("进程在副作用后退出");},now:t);}catch(InvalidOperationException){}
        var interruptedCopy=JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(interrupted))!;
        await PlcScanEngine.ScanAsync(interruptedCopy,_=>Task.FromResult<PlcSignal>(true),n=>{interruptCount++;return Ok(n);},now:t.AddSeconds(1));
        Check(interruptCount==1&&interruptedCopy.RunningActions["a"].Message=="结果待确认","外部结果未知时重启不自动重放动作");
        await PlcScanEngine.ScanAsync(interruptedCopy,_=>Task.FromResult<PlcSignal>(true),n=>{interruptCount++;return Ok(n);},manual:true,now:t.AddSeconds(2));
        var pendingAttempt = interruptedCopy.RunningActions["a"];
        Check(interruptCount==1 && pendingAttempt.IsUnconfirmed && !interruptedCopy.IsDailyComplete,
            "普通手动运行不重放未知回执");
        Check(FlowRunLifecycle.ResolvePendingAction(interruptedCopy, "a", pendingAttempt, executed:false)
            && !FlowRunLifecycle.ResolvePendingAction(interruptedCopy, "a", pendingAttempt, executed:false),
            "人工确认未执行后移除原标记，旧确认不能重复应用");
        await PlcScanEngine.ScanAsync(interruptedCopy,_=>Task.FromResult<PlcSignal>(true),n=>{interruptCount++;return Ok(n);},manual:true,now:t.AddSeconds(3));
        Check(interruptCount==2 && !interruptedCopy.RunningActions.ContainsKey("a"), "显式确认未执行后可手动重新运行");
        var legacyPending = Graph();
        legacyPending.RunningActions["a"] = JsonSerializer.Deserialize<FlowActionResult>(
            "{\"Ok\":false,\"Message\":\"\\u7ed3\\u679c\\u5f85\\u786e\\u8ba4\"}")!;
        var legacyAttempt = legacyPending.RunningActions["a"];
        legacyPending.RunResetRequested = true;
        int legacyDispatches = 0;
        var retained = await PlcScanEngine.ScanAsync(legacyPending, _ => Task.FromResult<PlcSignal>(true),
            n => { legacyDispatches++; return Ok(n); }, manual:true, now:t);
        Check(retained.OutcomeUnknown && legacyDispatches==0 && !legacyAttempt.OutcomeUnknown && legacyAttempt.IsUnconfirmed,
            "旧版字符串标记跨重置阻止原动作重新发送");
        Check(FlowRunLifecycle.ResolvePendingAction(legacyPending, "a", legacyAttempt, executed:true),
            "人工可以显式确认设备端已执行");
        var verifiedReplay = JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(legacyPending))!;
        await PlcScanEngine.ScanAsync(verifiedReplay, _ => Task.FromResult<PlcSignal>(true),
            n => { legacyDispatches++; return Ok(n); }, manual:true, now:t.AddSeconds(1));
        Check(legacyDispatches==0 && verifiedReplay.RunningActions.Count==0 && verifiedReplay.RunCount==1
            && verifiedReplay.TodayCounts(t) == (0, 0), "已核对执行可推进原流程，不重放动作也不伪造已收回执计数");
        var checkpointFail=Graph(true);int durableAttempts=0;int saveCalls=0;bool faultThrown=false;
        try
        {
            await PlcScanEngine.ScanAsync(checkpointFail,_=>Task.FromResult<PlcSignal>(true),n=>{durableAttempts++;return Ok(n);},now:t,
                checkpoint:r=>++saveCalls==3?Task.FromException(new IOException("disk full")):Task.CompletedTask);
        }
        catch(IOException){faultThrown=true;}
        Check(faultThrown&&durableAttempts==1&&saveCalls==3&&!checkpointFail.IsDailyComplete&&checkpointFail.DailyLatchKey.Length==0,"结果检查点失败立即中止，不声明 END 完成");
        var prepareFailure = Graph();
        var ranAfterPrepare = 0;
        try
        {
            await Scan(prepareFailure, _ => true, _ => ranAfterPrepare++, t, result =>
                result.Message.StartsWith("准备执行", StringComparison.Ordinal)
                    ? Task.FromException(new IOException("fixture checkpoint unavailable")) : Task.CompletedTask);
        }
        catch (IOException) { }
        Check(ranAfterPrepare == 0 && !prepareFailure.RunningActions.ContainsKey("a"), "动作前检查点失败不产生外部副作用");
        await Scan(prepareFailure, _ => true, _ => ranAfterPrepare++, t.AddSeconds(1), _ => Task.CompletedTask);
        Check(ranAfterPrepare == 1, "持久化恢复后合法触发只执行一次");
        int checkpoints=0;var persisted=Graph(true);
        await Scan(persisted,_=>true,null,t,_=>{checkpoints++;return Task.CompletedTask;});Check(checkpoints>=3,"运行准备、动作结果、完整收尾均持久化");
        Console.WriteLine(fails==0?"ALL PASSED":"FAILURES="+fails);return fails;
    }
}
