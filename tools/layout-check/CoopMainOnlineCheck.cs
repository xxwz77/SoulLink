using System.Text.Json;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;
using SoulLink.Views;

var selection = new CoopSelection(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), LocalRole.Main,
    false, "Test main seat", LobbyRoomCategory.Main, Guid.NewGuid());
Require(CoopMainOnlineKey.TryFrom(selection, out var key), "main seat is eligible");
Require(!CoopMainOnlineKey.TryFrom(selection with { Role = LocalRole.Alternate }, out _), "alternate excluded from main plan");
Require(CoopMainOnlineSettings.Default is { Enabled: false, StepSeconds: 0, ResetDays: 0 }, "disabled zero-delay default");
DateTime day = new(2026, 12, 1);
var settings = new CoopMainOnlineSettings(true, new TimeOnly(4, 0), 60, 3)
{
    SoloGroup = "单人批发",
    BeforeJoin = new(CoopMainOnlineActionKind.OneDragon, "上线前跑"),
    OnRouteB = new(CoopMainOnlineActionKind.Group, "B 线动作"),
    WhileWaiting = new(CoopMainOnlineActionKind.Group, "候车动作"),
};

foreach (var when in Enum.GetValues<CoopMainOnlineJoinWhen>())
{
    var original = CoopMainOnlinePlan.Create(key, "local", settings with
    {
        SoloDragon = "启动", JoinWhen = when, JoinLogPattern = "开始",
        AfterHostedRide = new(CoopMainOnlineActionKind.OneDragon, "额外狗粮"),
        OnHostedRideFailure = new(CoopMainOnlineActionKind.Group, "炸车后续")
    }, day);
    var merged = FlowEdits.DraftOf(original);
    merged.Id = Guid.NewGuid().ToString("N");
    var ids = merged.Nodes.ToDictionary(n => n.Id, _ => Guid.NewGuid().ToString("N"));
    foreach (var n in merged.Nodes)
    {
        n.Id = ids[n.Id];
        if (when == CoopMainOnlineJoinWhen.AfterTask && ids.TryGetValue(n.Get("task"), out var reference)) n.Set("task", reference);
    }
    foreach (var e in merged.Edges) { e.From = ids[e.From]; e.To = ids[e.To]; }
    merged.Nodes.Add(new() { Id = "other", Kind = FlowNodeKind.Condition, Type = FlowNodeType.TrigSchedule });
    merged.Nodes.Add(new() { Id = "end", Kind = FlowNodeKind.Terminate, Type = FlowNodeType.ActEndFlow });
    merged.Edges.Add(new() { From = "other", To = "end" });
    merged.ScheduleLastTriggeredDay[ids[CoopMainOnlinePlan.Schedule]] = day;
    merged.ScheduleLastTriggeredDay["other"] = day;
    var split = CoopPlanRecovery.Split(merged, key, "local", day.AddHours(6));
    Require(split != null && split.Plan.Id == key.FlowId && split.Remainder?.Nodes.Count == 2 &&
        split.Remainder.ScheduleLastTriggeredDay["other"] == day && split.Plan.ScheduleLastTriggeredDay["coop-schedule"] == day &&
        CoopMainOnlinePlan.ReadSettings(split.Plan) == CoopMainOnlinePlan.ReadSettings(original),
        "recover merged plan and retain both schedules " + when);
    Require(CoopPlanRecovery.Split(merged, key, "wrong", day) == null &&
        CoopPlanRecovery.Split(merged, key with { Seat = Guid.NewGuid() }, "local", day) == null, "reject changed owner or seat");
    merged.Edges.Add(new() { From = "other", To = ids[CoopMainOnlinePlan.Join] });
    Require(CoopPlanRecovery.Split(merged, key, "local", day) == null, "reject cross-linked trees");
}

var applying = new List<(long Time, string Source, string Text)>
{
    (1001, "test", "配置组 \"入场\" 加载完成，共1个脚本，开始执行"),
    (1002, "test", "→ 开始执行JS脚本: \"AAA狗粮联机团购\""),
    (1003, "test", "将要进入序号1，uid为123456789的世界"),
    (1004, "test", "不处于多人世界，开始尝试加入")
};
BgiCoopSeatEvidence ReadGuest(string uid) => BgiLogParser.ReadNativeCoopSeat(applying, 1000, "入场", uid);
Require(ReadGuest("123456789").GuestApplying && !ReadGuest("123456780").GuestApplying,
    "guest applying belongs to the exact host");
applying.Add((1005, "test", "加入成功，队伍编号 2"));
Require(ReadGuest("123456789") is { GuestPosition: 2, GuestApplying: false }, "joined guest is no longer applying");
var strict = applying.Take(2).ToList();
strict.Add((1003, "test", "是1p，检测当前总人数"));
strict.Add((1004, "test", "当前联机世界玩家总数（含自己）：4"));
strict.Add((1005, "test", "强迫症模式启用中，队友不齐或未及时到位，跳过所有路线直接踢人"));
strict.Add((1006, "test", "识别结果为0P"));
Require(!BgiLogParser.ReadNativeCoopSeat(strict, 1000, "入场", "123456789").RosterCanceled, "wait for script end");
strict.Add((1007, "test", "→ 脚本执行结束: \"AAA狗粮联机团购\", 耗时：1秒"));
Require(BgiLogParser.ReadNativeCoopSeat(strict, 1000, "入场", "123456789") is
    { RosterCanceled: true, HostReturned: false, GroupEnded: true }, "strict cancellation after full roster");
strict.RemoveAt(4);
Require(BgiLogParser.ReadNativeCoopSeat(strict, 1000, "入场", "123456789") is
    { RosterCanceled: false, HostReturned: true }, "normal host return");
var scriptFailure = strict.Take(4).ToList();
scriptFailure.Add((1006, "test", "执行脚本时发生异常：脚本失败"));
Require(BgiLogParser.ReadNativeCoopSeat(scriptFailure, 1000, "入场", "123456789") is
    { HostFailure: BgiCoopHostFailure.Script, GroupEnded: true, HostReturned: false }, "explicit host error becomes structured failure evidence");
scriptFailure.Insert(4, (1005, "test", "强迫症模式已触发，直接执行踢出所有人操作"));
Require(BgiLogParser.ReadNativeCoopSeat(scriptFailure, 1000, "入场", "123456789").HostFailure == BgiCoopHostFailure.None,
    "a script error following roster cancellation does not become a confirmed host failure");
scriptFailure[4] = (1005, "test", "程序版本 1.0");
Require(BgiLogParser.ReadNativeCoopSeat(scriptFailure, 1000, "入场", "123456789").HostFailure == BgiCoopHostFailure.None,
    "a previous instance cannot borrow errors from a restarted BetterGI process");
var groupFailure = strict.Take(4).ToList();
groupFailure.Add((1005, "test", "配置组 \"入场\" 未成功完成，结果: Failed"));
Require(BgiLogParser.ReadNativeCoopSeat(groupFailure, 1000, "入场", "123456789").HostFailure == BgiCoopHostFailure.Group,
    "the current host group may fail without an explicit script error");
groupFailure[4] = (1005, "test", "配置组 \"入场\" 未成功完成，结果: Cancelled");
Require(BgiLogParser.ReadNativeCoopSeat(groupFailure, 1000, "入场", "123456789").HostFailure == BgiCoopHostFailure.None,
    "a cancelled group is not a host failure");
var hostStop = strict.Take(4).ToList();
hostStop.Add((1005, "test", "已停止运行。"));
Require(BgiLogParser.IsNativeCoopEvent(hostStop[^1].Text) &&
    BgiLogParser.ReadNativeCoopSeat(hostStop, 1000, "入场", "123456789") is
        { GroupEnded: true, HostReturned: false, HostFailure: BgiCoopHostFailure.None },
    "explicit host stop releases the ride without recording a script failure");
Require(!BgiLogParser.ReadNativeCoopSeat(hostStop, 1000, "其他组", "123456789").GroupEnded,
    "a stop from a different group is ignored");
hostStop[^1] = (1005, "test", "执行脚本时发生异常：Error: The operation was canceled.");
Require(BgiLogParser.ReadNativeCoopSeat(hostStop, 1000, "入场", "123456789") is
    { GroupEnded: true, HostReturned: false, HostFailure: BgiCoopHostFailure.None },
    "cancellation error does not count as a script failure");
var idleClock = new GuestClock(DateTimeOffset.UtcNow);
var idle = new CoopHostIdleWindow();
for (int seconds = 0; seconds <= 300; seconds += 15)
{
    idleClock.Timestamp = seconds * TimeSpan.TicksPerSecond;
    Require(idle.Observe(idleClock, true) == (seconds == 300), "continuous idle expires after exactly five minutes");
}
Require(!idle.Observe(idleClock, false) && !idle.Observe(idleClock, true), "activity or missing status clears idle");
idleClock.Timestamp += TimeSpan.FromMinutes(5).Ticks;
Require(!idle.Observe(idleClock, true), "a gap in observations cannot count toward idle");
var immediate = Make(CoopMainOnlineJoinWhen.Immediate);
await immediate.Scan(day.AddHours(4).AddSeconds(-1));
Require(immediate.Writes.Count == 0, "no execution before daily time");
await immediate.Scan(day.AddHours(4));
Require(immediate.Writes.SequenceEqual([CoopMainOnlinePlan.Solo]), "first action is only solo BGI task");
immediate.Route = "A";
await immediate.Scan(day.AddHours(4).AddSeconds(1));
Require(immediate.Writes.Count == 1, "A cannot join before verified solo completion");
immediate.SoloDone = true;
immediate.UnconfirmedJoin = true;
await immediate.Scan(day.AddHours(4).AddSeconds(2));
Require(immediate.Writes.SequenceEqual([CoopMainOnlinePlan.Solo, CoopMainOnlinePlan.Join]), "waiting action cannot run without confirmed join receipt");
immediate.Restart();
await immediate.Scan(day.AddHours(4).AddSeconds(3));
Require(immediate.Writes.Count == 2, "unconfirmed room join survives restart without a second write");
var pending = immediate.Flow.RunningActions[CoopMainOnlinePlan.Join];
Require(!CoopMainOnlinePlan.PrepareRound(immediate.Flow, day.AddDays(1).AddHours(5), null) &&
    ReferenceEquals(immediate.Flow.RunningActions[CoopMainOnlinePlan.Join], pending), "next day preserves unconfirmed join");
bool updateRejected = false;
try { CoopMainOnlinePlan.Update(CoopMainOnlinePlan.Create(key, "local", settings, day), immediate.Flow); }
catch (InvalidOperationException) { updateRejected = true; }
Require(updateRejected, "regenerating cannot erase an unconfirmed join");
Require(FlowRunLifecycle.ResolvePendingAction(immediate.Flow, CoopMainOnlinePlan.Join, pending, true), "accept the matched room receipt");
await immediate.Scan(day.AddHours(4).AddSeconds(4));
Require(immediate.Writes.SequenceEqual([CoopMainOnlinePlan.Solo, CoopMainOnlinePlan.Join, CoopMainOnlinePlan.Waiting]),
    "after the matched room receipt only waiting action runs");

var delayed = new Fixture(CoopMainOnlinePlan.Create(key, "local", settings with { SoloDragon = "日常" }, day));
await delayed.Scan(day.AddHours(4));
delayed.Restart();
delayed.SoloDone = true;
delayed.Route = "A";
await delayed.Scan(day.AddHours(13));
Require(delayed.Writes.Count(n => n == CoopMainOnlinePlan.Solo) == 1 &&
    delayed.Writes.Contains(CoopMainOnlinePlan.Join), "daily trigger stays latched across hours and restart");
Require(CoopMainOnlinePlan.ReadSettings(delayed.Flow).SoloDragon == "日常" &&
    delayed.Flow.Edges.Any(e => e.From == "coop-wait-parent" && e.To == CoopMainOnlinePlan.Waiting),
    "nested solo group does not let a waiting task preempt the remaining dragon tasks");

var options = new[] { CoopMainOnlineAction.None, new CoopMainOnlineAction(CoopMainOnlineActionKind.Group, "配置组"),
    new CoopMainOnlineAction(CoopMainOnlineActionKind.OneDragon, "一条龙") };
int cases = 0;
foreach (var when in Enum.GetValues<CoopMainOnlineJoinWhen>())
foreach (var before in when == CoopMainOnlineJoinWhen.AfterTask ? options : [CoopMainOnlineAction.None])
foreach (var dragon in new[] { "", "包含单机组的一条龙" })
foreach (var waiting in options)
foreach (var after in options)
foreach (var routeB in options)
foreach (string route in new[] { "A", "B" })
{
    var chosen = settings with
    {
        Time = new(4, 35, 27), SoloDragon = dragon, JoinWhen = when, BeforeJoin = before,
        JoinLogPattern = when == CoopMainOnlineJoinWhen.AfterLog ? "可以上线" : "",
        WhileWaiting = waiting, AfterHostedRide = after, OnRouteB = routeB,
    };
    var run = new Fixture(CoopMainOnlinePlan.Create(key, "local", chosen, day));
    run.Restart();
    Require(CoopMainOnlinePlan.ReadSettings(run.Flow) == chosen, "all selected actions and timings survive a restart");
    Require(CoopMainOnlinePlan.IsStandaloneSupported(run.Flow), "standalone accepts a saved daily plan with supported options");
    var due = day.Add(chosen.Time.ToTimeSpan());
    await run.Scan(due.AddMilliseconds(-1));
    Require(run.Writes.Count == 0, "no early daily launch");
    await run.Scan(due.AddMilliseconds(80));
    Require(run.Writes.SequenceEqual([CoopMainOnlinePlan.Solo]), "first scan after due runs the solo task once");
    run.SoloDone = true;
    run.Route = route;
    await run.Scan(due.AddSeconds(1));
    List<string> expected = [CoopMainOnlinePlan.Solo];
    if (route == "B") expected.Add(CoopMainOnlinePlan.RunB);
    else
    {
        if (before != CoopMainOnlineAction.None) expected.Add(CoopMainOnlinePlan.BeforeJoin);
        if (before != CoopMainOnlineAction.None || when == CoopMainOnlineJoinWhen.AfterLog)
        {
            Require(run.Writes.SequenceEqual(expected), "joining requires the selected pre-task or matching log");
            run.TaskDone = run.LogMatched = true;
            await run.Scan(due.AddSeconds(2));
        }
        expected.Add(CoopMainOnlinePlan.Join);
        if (waiting != CoopMainOnlineAction.None)
        {
            if (dragon != "" && before == CoopMainOnlineAction.None)
            {
                Require(run.Writes.SequenceEqual(expected), "waiting cannot interrupt the remaining solo dragon");
                run.WholeDragonDone = true;
                await run.Scan(due.AddSeconds(3));
            }
            expected.Add(CoopMainOnlinePlan.Waiting);
        }
        Require(run.Writes.SequenceEqual(expected), "A joins and waits without starting the after-ride task early");
        if (after != CoopMainOnlineAction.None) expected.Add(CoopMainOnlinePlan.RunAfterHostedRide);
    }
    run.Restart();
    run.HostedRideDone = true;
    await run.Scan(due.AddSeconds(4));
    await run.Scan(due.AddSeconds(5));
    Require(run.Writes.SequenceEqual(expected), "only the configured route runs, with no duplicate join or post-task");
    cases++;
}
Console.WriteLine($"PASS {cases} daily plan combinations, trigger boundaries and restart");

var failureSettings = settings with
{
    BeforeJoin = CoopMainOnlineAction.None,
    OnHostedRideFailure = new(CoopMainOnlineActionKind.OneDragon, "炸车后的任务"),
};
var standaloneDraft = CoopMainOnlinePlan.Create(key, "local", failureSettings, day);
standaloneDraft.FindNode(CoopMainOnlinePlan.Schedule)!.Set("time", "5:30");
var standaloneFailure = standaloneDraft.FindNode(CoopMainOnlinePlan.RunAfterHostedRideFailure)!;
standaloneFailure.Type = FlowNodeType.ActStartGroups;
standaloneFailure.Params.Remove("name");
standaloneFailure.Set("groups", "当前会话的配置组");
Require(CoopMainOnlinePlan.IsStandaloneSupported(standaloneDraft), "standalone plan accepts timing and configured failure task changes");
standaloneFailure.Set("user", "other-account");
Require(!CoopMainOnlinePlan.IsStandaloneSupported(standaloneDraft), "standalone plan cannot target another Windows account");
standaloneFailure.Set("user", "");
standaloneDraft.Edges.Single(edge => edge.To == standaloneFailure.Id).From = CoopMainOnlinePlan.Join;
Require(!CoopMainOnlinePlan.IsStandaloneSupported(standaloneDraft), "standalone failure action cannot bypass the result condition");
standaloneDraft.Edges.Single(edge => edge.To == standaloneFailure.Id).From = CoopMainOnlinePlan.HostedRideFailed;
standaloneFailure.Type = FlowNodeType.ActLaunchProcess;
Require(!CoopMainOnlinePlan.IsStandaloneSupported(standaloneDraft), "standalone plan cannot substitute an unrelated process action");
Console.WriteLine("PASS standalone plan editing accepts only the generated graph and native account-scoped tasks");
foreach (string? outcome in new string?[] { null, "unknown", "succeeded", "failed" })
{
    var run = new Fixture(CoopMainOnlinePlan.Create(key, "local", failureSettings, day));
    var unrelated = new FlowNode { Id = "other-manual", Type = FlowNodeType.TrigManual, Kind = FlowNodeKind.Condition };
    run.Flow.Nodes.Add(unrelated);
    run.Flow.Nodes.Add(new() { Id = "other-action", Type = FlowNodeType.ActEndFlow, Kind = FlowNodeKind.Terminate });
    run.Flow.Edges.Add(new() { From = "other-manual", To = "other-action" });
    var due = day.Add(failureSettings.Time.ToTimeSpan());
    run.OtherReady = true;
    await run.Scan(due);
    run.SoloDone = true;
    run.Route = "A";
    await run.Scan(due.AddSeconds(1));
    Require(run.Writes.SequenceEqual([CoopMainOnlinePlan.Solo, CoopMainOnlinePlan.Join, CoopMainOnlinePlan.Waiting]),
        "the waiting action completes without clearing the monitored ride or running a follow-up");
    Require(PlcLogic.IsEndComplete(run.Flow, run.Flow.FindNode("other-action")!, due), "another tree can complete independently");
    run.Restart();
    Require(CoopMainOnlinePlan.ReadSettings(run.Flow) == failureSettings, "failure picker round-trips without altering the success picker");
    run.HostedRideDone = outcome == "succeeded";
    run.HostedRideFailed = CoopMainOnlinePlan.HostedRideFailedOutcome(outcome, "placeholder-timeout") == true;
    await run.Scan(due.AddSeconds(2));
    run.Restart();
    await run.Scan(due.AddSeconds(3));
    string[] expected = outcome switch
    {
        "failed" => [CoopMainOnlinePlan.RunAfterHostedRideFailure],
        "succeeded" => [CoopMainOnlinePlan.RunAfterHostedRide],
        _ => [],
    };
    Require(run.Writes.Skip(3).SequenceEqual(expected), "each signed outcome can dispatch only its corresponding task once");
}
Require(CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "host-offline") == false &&
    CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "readiness-timeout") == false &&
    CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "unrecognized") == null, "cancellation and unknown reasons never trigger failure action");
var uncertainFallback = new Fixture(CoopMainOnlinePlan.Create(key, "local", failureSettings, day));
await uncertainFallback.Scan(day.AddHours(4));
uncertainFallback.SoloDone = true;
uncertainFallback.Route = "A";
await uncertainFallback.Scan(day.AddHours(4).AddSeconds(1));
uncertainFallback.HostedRideFailed = true;
uncertainFallback.UnconfirmedFailureLaunch = true;
await uncertainFallback.Scan(day.AddHours(4).AddSeconds(2));
uncertainFallback.Restart();
await uncertainFallback.Scan(day.AddHours(4).AddSeconds(3));
Require(uncertainFallback.Flow.RunningActions[CoopMainOnlinePlan.RunAfterHostedRideFailure].IsUnconfirmed &&
    uncertainFallback.Writes.Count(id => id == CoopMainOnlinePlan.RunAfterHostedRideFailure) == 1,
    "an unconfirmed launch of the fallback is retained after restart and never reissued");
Console.WriteLine("PASS confirmed hosted failure, cancellation, normal completion, pending result, independent tree and restart");

foreach (int assignmentCheck in new[] { 0, 1, 2, 3 })
{
    int checks = 0, waitStarts = 0;
    var race = new Fixture(CoopMainOnlinePlan.Create(key, "local", settings with
    {
        AfterHostedRide = new(CoopMainOnlineActionKind.OneDragon, "发车结束后"),
    }, day))
    {
        WaitingAttempt = () =>
        {
            var dispatch = new CoopTaskDispatch(() => checks++ == assignmentCheck
                ? CoopTaskPermission.RideTakesPriority : CoopTaskPermission.Allowed);
            if (!dispatch.MayLaunch()) return dispatch.Refused("preflight");
            if (!dispatch.MayLaunch()) return dispatch.Refused("cleanup");
            if (!dispatch.MayLaunch())
            {
                Require(!dispatch.MayLaunch(), "an already superseded request cannot become authorized again");
                return dispatch.Refused("agent denied before send", viaAgent: true);
            }
            waitStarts++;
            return new() { Ok = true };
        }
    };
    await race.Scan(day.AddHours(4));
    race.SoloDone = true;
    race.Route = "A";
    await race.Scan(day.AddHours(4).AddSeconds(1));
    Require(race.Flow.ActionResults[CoopMainOnlinePlan.Waiting].Ok && waitStarts == (assignmentCheck == 3 ? 1 : 0),
        "an assigned ride wins at preflight, cleanup and the last agent check");
    race.Restart();
    race.HostedRideDone = true;
    await race.Scan(day.AddHours(5));
    await race.Scan(day.AddHours(5).AddSeconds(1));
    Require(race.Writes.SequenceEqual([CoopMainOnlinePlan.Solo, CoopMainOnlinePlan.Join,
        CoopMainOnlinePlan.Waiting, CoopMainOnlinePlan.RunAfterHostedRide]), "yielding preserves the post-ride task without a second join");
}
var missingReply = new CoopTaskDispatch(() => CoopTaskPermission.Allowed);
var revoked = new CoopTaskDispatch(() => CoopTaskPermission.Denied);
var superseded = new CoopTaskDispatch(() => CoopTaskPermission.RideTakesPriority);
Require(missingReply.MayLaunch() && missingReply.Refused("lost reply", viaAgent: true).IsUnconfirmed &&
    !revoked.MayLaunch() && !revoked.Refused("invalid account").Ok &&
    !superseded.MayLaunch() && superseded.Refused("started", pid: 1).IsUnconfirmed &&
    !superseded.Refused("binding changed", stillCurrent: false).Ok, "do not hide genuine failures or uncertain launches");
Console.WriteLine("PASS ride preemption before waiting dispatch, retained unknown receipts and post-ride task");

var b = Make(CoopMainOnlineJoinWhen.AfterTask);
await b.Scan(day.AddHours(4));
b.SoloDone = true;
await b.Scan(day.AddHours(4).AddSeconds(1));
Require(b.Writes.Count == 1, "unknown route does not run either branch");
b.Route = "B";
await b.Scan(day.AddHours(4).AddSeconds(2));
Require(b.Writes.SequenceEqual([CoopMainOnlinePlan.Solo, CoopMainOnlinePlan.RunB]), "B takes only the configured B action");
b.Route = "A";
await b.Scan(day.AddHours(4).AddSeconds(3));
Require(b.Writes.Count == 2, "B's completed round cannot join later on the same date");
b.SoloDone = false;
await b.Scan(day.AddDays(1).AddHours(4).AddSeconds(59));
Require(b.Writes.Count == 2, "second date waits for extra minute");
await b.Scan(day.AddDays(1).AddHours(4).AddMinutes(1));
Require(b.Writes.Last() == CoopMainOnlinePlan.Solo, "second date starts one batch at delayed time");
b.Route = "B";
b.SoloDone = true;
await b.Scan(day.AddDays(1).AddHours(4).AddMinutes(2));
b.SoloDone = false;
await b.Scan(day.AddDays(2).AddHours(4).AddMinutes(2));
Require(b.Flow.ScheduleFireCount[CoopMainOnlinePlan.Schedule] == 3, "third daily execution persists delay counter");
var afterReset = day.AddDays(3).AddHours(4);
Require(PlcSchedule.Next(b.Flow, b.Flow.FindNode(CoopMainOnlinePlan.Schedule)!, afterReset)!.Value.At
    == afterReset, "three-run reset restores base clock");
b.Flow.ScheduleFireCount.Remove(CoopMainOnlinePlan.Schedule);
await b.Scan(day.AddDays(2).AddHours(6));
Require(b.Writes.Count(task => task == CoopMainOnlinePlan.Solo) == 3, "manual delay clear does not start another batch today");

var task = Make(CoopMainOnlineJoinWhen.AfterTask);
await task.Scan(day.AddHours(4));
task.SoloDone = true;
task.Route = "A";
await task.Scan(day.AddHours(4).AddSeconds(1));
Require(task.Writes.SequenceEqual([CoopMainOnlinePlan.Solo, CoopMainOnlinePlan.BeforeJoin]), "A dispatches the named task before joining");
await task.Scan(day.AddHours(4).AddSeconds(2));
Require(task.Writes.Count == 2, "task dispatch receipt is insufficient to join");
task.TaskDone = true;
await task.Scan(day.AddHours(4).AddSeconds(3));
Require(task.Writes.Skip(2).SequenceEqual([CoopMainOnlinePlan.Join, CoopMainOnlinePlan.Waiting]), "join follows verified completion");

var log = Make(CoopMainOnlineJoinWhen.AfterLog);
await log.Scan(day.AddHours(4));
log.SoloDone = true;
log.Route = "A";
await log.Scan(day.AddHours(4).AddSeconds(1));
Require(log.Writes.Count == 1, "after-log waits for a matching event");
log.LogMatched = true;
await log.Scan(day.AddHours(4).AddSeconds(2));
Require(log.Writes.Skip(1).SequenceEqual([CoopMainOnlinePlan.Join, CoopMainOnlinePlan.Waiting]), "matching log releases only the A branch");

var noAction = new Fixture(CoopMainOnlinePlan.Create(key, "local", settings with
{
    JoinWhen = CoopMainOnlineJoinWhen.AfterTask, BeforeJoin = CoopMainOnlineAction.None,
    WhileWaiting = CoopMainOnlineAction.None, OnRouteB = CoopMainOnlineAction.None,
}, day));
await noAction.Scan(day.AddHours(4));
noAction.SoloDone = true;
noAction.Route = "B";
await noAction.Scan(day.AddHours(4).AddSeconds(1));
Require(noAction.Flow.FindNode(CoopMainOnlinePlan.Waiting) == null && noAction.Flow.FindNode(CoopMainOnlinePlan.BeforeJoin) == null &&
    noAction.Flow.FindNode(CoopMainOnlinePlan.RunB)!.Type == FlowNodeType.ActCoopFinish, "all optional actions can be omitted");
Require(noAction.Writes.SequenceEqual([CoopMainOnlinePlan.Solo, CoopMainOnlinePlan.RunB]), "B without task completes without joining");
Require(CoopMainOnlinePlan.ReadSettings(noAction.Flow).JoinWhen == CoopMainOnlineJoinWhen.AfterTask, "preserve after-task setting with no task");

Require(CoopMainOnlinePlan.ReadSettings(immediate.Flow).SoloGroup == settings.SoloGroup,
    "an existing flow reads the solo group it previously saved");
const string selectedSoloGroup = "该会话的自选单机组";
var regenerated = CoopMainOnlinePlan.Update(CoopMainOnlinePlan.Create(key, "local",
    settings with { StepSeconds = 90, SoloGroup = selectedSoloGroup }, day.AddHours(5)),
    immediate.Flow);
Require(regenerated.Id == immediate.Flow.Id && regenerated.ContactPulseAt[CoopMainOnlinePlan.Schedule].Date == day,
    "regeneration retains identity and today's dispatch fence");
var roundTripped = JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(regenerated))!;
Require(CoopMainOnlinePlan.ReadSettings(roundTripped).SoloGroup == selectedSoloGroup &&
    roundTripped.FindNode(CoopMainOnlinePlan.Solo)?.Get("groups") == selectedSoloGroup,
    "the selected solo group is saved on the action and reloaded after restart");
Require(PlcSchedule.Next(regenerated, regenerated.FindNode(CoopMainOnlinePlan.Schedule)!, day.AddHours(8))!.Value.At == day.AddDays(1).AddHours(4),
    "regeneration does not resubmit the current day");
Require(FlowNodeCatalog.Get(FlowNodeType.ActCoopWaitRoomJoin)!.Params.Any(parameter => parameter.Key == "role") &&
    (int)FlowNodeType.ActJoinRoom == 34, "reusable executor has a role picker and preserves the older room action enum");
var midnight = new Fixture(CoopMainOnlinePlan.Create(key, "local", settings with
{
    Time = new TimeOnly(23, 59, 30), ResetDays = 0, WhileWaiting = CoopMainOnlineAction.None,
}, day));
await midnight.Scan(day.AddHours(23).AddMinutes(59).AddSeconds(30));
midnight.SoloDone = true;
midnight.Route = "B";
await midnight.Scan(day.AddHours(23).AddMinutes(59).AddSeconds(31));
midnight.SoloDone = false;
await midnight.Scan(day.AddDays(2).AddSeconds(30));
midnight.Flow.ScheduleFireCount.Remove(CoopMainOnlinePlan.Schedule);
midnight.SoloDone = true;
await midnight.Scan(day.AddDays(2).AddSeconds(31));
await midnight.Scan(day.AddDays(2).AddHours(23).AddMinutes(59).AddSeconds(30));
Require(midnight.Writes.Count(task => task == CoopMainOnlinePlan.Solo) == 2 &&
    midnight.Flow.ContactPulseAt[CoopMainOnlinePlan.Schedule].Date == day.AddDays(2),
    "cross-midnight delay and manual clear cannot start a second scheduled batch on the same local date");

var data = Directory.CreateTempSubdirectory("SoulLink-coop-main-fixture-");
try
{
    const string script = "BetterGenshinImpact.Service.ScriptService";
    const int pid = 4200;
    string exe = Path.Combine(data.FullName, "BetterGI.exe");
    var now = DateTime.Now.AddSeconds(-10);
    string file = BgiDailyLogProbe.ExpectedPath(exe, now.Date);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.WriteAllText(file, Log(-1, "配置组 \"采集\" 执行结束"));
    var baseline = BgiDataCenter.ReadTaskLogBaseline(exe, now);
    var evidence = new FlowBgiRunReceipt(exe, "采集", false, pid, now.ToUniversalTime(), baseline.Day,
        baseline.Offset, baseline.Identity, baseline.Fingerprint);
    Require(BgiDataCenter.ReadDispatchedTaskCompletion(evidence) == null, "no completion before this dispatch begins");
    File.AppendAllText(file, Log(1, "配置组 \"采集\" 加载完成，共1个脚本，开始执行") +
        Log(2, "→ 开始执行JS脚本: \"批发\""));
    Require(BgiDataCenter.ReadDispatchedTaskCompletion(evidence) == null, "wait while the dispatched task is active");
    var resumed = JsonSerializer.Deserialize<FlowBgiRunReceipt>(JsonSerializer.Serialize(evidence))!;
    File.AppendAllText(file, Log(3, "配置组 \"采集\" 执行结束"));
    Require(BgiDataCenter.ReadDispatchedTaskCompletion(evidence) != null &&
        BgiDataCenter.ReadDispatchedTaskCompletion(resumed) != null, "completion is available before and after restoring the dispatch baseline");

    const string dragonLogger = "BetterGenshinImpact.GameTask.OneDragon.OneDragonTask";
    var childBaseline = BgiDataCenter.ReadTaskLogBaseline(exe, now);
    var child = new FlowBgiRunReceipt(exe, "日常", true, pid, now.ToUniversalTime(), childBaseline.Day,
        childBaseline.Offset, childBaseline.Identity, childBaseline.Fingerprint) { CompletionGroup = "采集" };
    var whole = child with { CompletionGroup = null };
    var missing = child with { CompletionGroup = "其他组" };
    File.AppendAllText(file, Log(4, "启用一条龙配置：日常", dragonLogger) +
        Log(5, "配置组任务执行：1/2", dragonLogger) + Log(6, "配置组 \"采集\" 加载完成，共1个脚本，开始执行") +
        Log(7, "→ 开始执行JS脚本: \"批发\"") + Log(8, "配置组 \"采集\" 执行结束"));
    Require(BgiDataCenter.ReadDispatchedTaskCompletion(child) != null &&
        BgiDataCenter.ReadDispatchedTaskCompletion(whole) == null, "target child finished before parent");
    File.AppendAllText(file, Log(9, "一条龙和配置组任务结束", dragonLogger));
    Require(BgiDataCenter.ReadDispatchedTaskCompletion(missing) == null &&
        BgiDataCenter.ReadDispatchedTaskCompletion(whole) != null, "parent completion cannot satisfy a missing child");

    var presence = new TestPresence(selection);
    var host = new NativeCoopHost(SqliteCoopJournal.CreateNew(Path.Combine(data.FullName, "journal.sqlite"), Guid.NewGuid()),
        presence, presence, TimeProvider.System);
    var idleCommand = Guid.NewGuid();
    Require(await host.SetOnlineAsync(selection, idleCommand, () => true) == CoopWriteOutcome.Confirmed &&
        !host.CancelIdleOnline(selection, Guid.NewGuid()) && host.CancelIdleOnline(selection, idleCommand),
        "only the exact automation-owned idle lease can be canceled");
    var assignedProfile = selection with { Account = Guid.NewGuid(), BindingGeneration = Guid.NewGuid(), Seat = Guid.NewGuid() };
    var assignedPorts = new TestPresence(assignedProfile);
    var assignedHost = new NativeCoopHost(SqliteCoopJournal.CreateNew(Path.Combine(data.FullName, "assigned.sqlite"), Guid.NewGuid()),
        assignedPorts, assignedPorts, TimeProvider.System);
    var activeCommand = Guid.NewGuid();
    Require(await assignedHost.SetOnlineAsync(assignedProfile, activeCommand, () => true) == CoopWriteOutcome.Confirmed,
        "seed confirmed lease for assigned role");
    var lease = assignedHost.ReadVerifiedOnline(assignedProfile, activeCommand)!;
    var reservedRide = assignedHost.GameSeats.ReservePresenceRide(assignedProfile, Guid.NewGuid(), lease.LeaseId, "local", "联机", () => true);
    Require(reservedRide?.OnlineCommand == activeCommand && !assignedHost.CancelIdleOnline(assignedProfile, activeCommand) &&
        assignedHost.ReadVerifiedOnline(assignedProfile, activeCommand) != null &&
        assignedHost.GameSeats.ReadSettledHostedRide(assignedProfile, activeCommand) == null, "a live ride lease remains associated with only its own command");
    assignedPorts.ExpiredLease = lease.LeaseId;
    Require(await assignedHost.ReconcileOnlineAsync(assignedProfile, activeCommand, () => true) == CoopWriteOutcome.Rejected &&
        assignedHost.GameSeats.ReadSettledHostedRide(assignedProfile, activeCommand)?.Ride == reservedRide!.Ride &&
        assignedHost.GameSeats.ReadSettledHostedRide(assignedProfile, idleCommand) == null &&
        assignedHost.GameSeats.ReadSettledHostedRide(assignedProfile with { BindingGeneration = Guid.NewGuid() }, activeCommand) == null,
        "only the settled ride belonging to the exact binding and command can be checked for failure");
    Require(assignedHost.CancelRoom(assignedProfile) && assignedHost.GameSeats.ReadSettledHostedRide(assignedProfile, activeCommand) == null,
        "local cancellation prevents fallback even with a past settled ride");

    var guestProfile = assignedProfile with { Role = LocalRole.Alternate, AlternateEnabled = true, RoomCategory = LobbyRoomCategory.Alternate };
    var guestPorts = new TestPresence(guestProfile);
    var guestJournal = SqliteCoopJournal.CreateNew(Path.Combine(data.FullName, "released-guest.sqlite"), Guid.NewGuid());
    var guestClock = new GuestClock(DateTimeOffset.UtcNow);
    var guestHost = new NativeCoopHost(guestJournal, guestPorts, guestPorts, guestClock);
    var guestCommand = Guid.NewGuid();
    Require(await guestHost.SetOnlineAsync(guestProfile, guestCommand, () => true) == CoopWriteOutcome.Confirmed,
        "seed an actual alternate lease");
    var guestLease = guestHost.ReadVerifiedOnline(guestProfile, guestCommand)!;
    var guestRide = guestHost.GameSeats.ReservePresenceRide(guestProfile, Guid.NewGuid(), guestLease.LeaseId,
        "local", "占位", () => true, "123456789")!;
    var guestRelease = new CoopGameRelease(guestRide.Ride, Guid.NewGuid(), guestProfile.Seat,
        "123456780", 2, 1) { Forced = true, HostInterrupted = true };
    var requeueAt = guestClock.UtcNow.AddSeconds(25);
    Require(guestHost.GameSeats.ReceiveGuestRelease(guestProfile, guestRide.Ride, guestRelease.GuestUid, guestRelease,
        () => true, requeueAt) && guestHost.GameSeats.ReadDueGuestRelease(guestProfile, guestRide.Ride) == null,
        "a signed future requeue time delays release");
    guestPorts.ExpiredLease = guestLease.LeaseId;
    Require(await guestHost.ReconcileOnlineAsync(guestProfile, guestCommand, () => true) == CoopWriteOutcome.Rejected,
        "signed readback clears the original alternate lease");
    guestHost = new(guestJournal, guestPorts, guestPorts, guestClock);
    var waitingRelease = guestJournal.Read(guestProfile.Account).Rooms[guestProfile.Room];
    Require(waitingRelease.Online?.Lease == Guid.Empty && waitingRelease.HasPendingPresenceGuestRelease &&
        CoopGameSeatLedger.OwnsReleasedPresenceRide(waitingRelease, guestRide) &&
        !CoopGameSeatLedger.OwnsReleasedPresenceRide(waitingRelease, guestRide with { Execution = Guid.NewGuid() }) &&
        !CoopGameSeatLedger.OwnsReleasedPresenceRide(waitingRelease with
        {
            Online = waitingRelease.Online! with { CommandId = Guid.NewGuid() }
        }, guestRide), "settled lease can still authorize cleanup of only its exact persisted application");
    guestClock.UtcNow = requeueAt;
    Require(guestHost.GameSeats.ReadDueGuestRelease(guestProfile, guestRide.Ride) is { HostInterrupted: true } due &&
        due.EventId == guestRelease.EventId,
        "the same forced release becomes due after restart");
    Require(guestHost.CancelRoom(guestProfile) &&
        guestJournal.Read(guestProfile.Account).Rooms[guestProfile.Room] is
            { HasPendingPresenceGuestRelease: false, GuestRelease.Closed: true } &&
        guestHost.GameSeats.ReadDueGuestRelease(guestProfile, guestRide.Ride) == null,
        "explicit cancellation closes a pending guest release without repeating it");

    var nextGuestCommand = Guid.NewGuid();
    Require(await guestHost.SetOnlineAsync(guestProfile, nextGuestCommand, () => true) == CoopWriteOutcome.Confirmed,
        "manual join acquires a fresh lease");
    var nextGuestLease = guestHost.ReadVerifiedOnline(guestProfile, nextGuestCommand)!;
    var nextGuestRide = guestHost.GameSeats.ReservePresenceRide(guestProfile, Guid.NewGuid(), nextGuestLease.LeaseId,
        "local", "占位", () => true, "123456789")!;
    var pendingRelease = guestRelease with { AttemptId = nextGuestRide.Ride, EventId = Guid.NewGuid() };
    Require(guestHost.GameSeats.ReceiveGuestRelease(guestProfile, nextGuestRide.Ride, pendingRelease.GuestUid, pendingRelease,
        () => true, guestClock.UtcNow), "seed requeue waiting to run");
    guestPorts.TerminalReason = "admin-offline";
    Require(await guestHost.ReconcileOnlineAsync(guestProfile, guestCommand, () => true) == CoopWriteOutcome.Unknown &&
        guestHost.ReadVerifiedOnline(guestProfile, nextGuestCommand) != null, "delayed old-lease moderation cannot affect a fresh lease");
    guestPorts.ExpiredLease = nextGuestLease.LeaseId;
    Require(await guestHost.ReconcileOnlineAsync(guestProfile, nextGuestCommand, () => true) == CoopWriteOutcome.Rejected &&
        guestJournal.Read(guestProfile.Account).Rooms[guestProfile.Room] is
            { Canceled: true, GuestRelease.Closed: true, Online.TerminalReason: "admin-offline", Online.TerminalAt: not null },
        "exact administrator terminal receipt closes a pending requeue and remembers the stop");

    string manualSettingsPath = Path.Combine(data.FullName, "coop-wait-room", "manual-host-tasks.json");
    Directory.CreateDirectory(Path.GetDirectoryName(manualSettingsPath)!);
    File.WriteAllText(exe, "fixture");
    BgiPathResolver.Executable = exe;
    var manualPorts = new TestPresence(selection);
    var manualHost = new NativeCoopHost(SqliteCoopJournal.CreateNew(Path.Combine(data.FullName, "manual.sqlite"), Guid.NewGuid()),
        manualPorts, manualPorts, TimeProvider.System);
    var access = new CoopPresenceAccess(manualHost, selection);
    var successAction = new CoopMainOnlineAction(CoopMainOnlineActionKind.Group, "正常后续");
    var failureAction = new CoopMainOnlineAction(CoopMainOnlineActionKind.OneDragon, "本车失败");
    File.WriteAllText(manualSettingsPath, JsonSerializer.Serialize(new Dictionary<string, object>
    {
        [key.FlowId + "/local"] = new { Action = successAction, Ride = Guid.Empty, Claimed = false },
    }));
    var manualTasks = new CoopManualHostTasks(data.FullName);
    Require(manualTasks.Override(key, "local") == successAction && manualTasks.FailureAction(key, "local") == CoopMainOnlineAction.None,
        "legacy manual settings keep successful completion and leave failure dispatch off");
    manualTasks.Save(key, "local", successAction, failureAction);
    manualTasks = new(data.FullName);
    Require(manualTasks.Override(key, "local") == successAction && manualTasks.FailureAction(key, "local") == failureAction,
        "both manual follow-up choices reload independently");

    var failureRide = await ReserveManualRideAsync();
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(failureRide);
    Require(manualTasks.HoldRoleWindowAfterRide(access, selection, failureRide), "a finished lease awaits its signed result before automatic login");
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 0, "no launch while the signed result is unknown");
    access.VerifiedFailure = false;
    Require(!manualTasks.HoldRoleWindowAfterRide(access, selection, failureRide), "a nonfailure receipt does not hold the host phase");
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 0, "a canceled or otherwise settled nonfailure ride never starts either task");
    access.VerifiedFailure = true;
    CoopMainOnlineRuntime.Flow = CoopMainOnlinePlan.Create(key, "local", settings, day);
    CoopMainOnlineRuntime.Flow.CoopOwnedOnlineCommand = failureRide.OnlineCommand;
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 0 && !manualTasks.HoldRoleWindowAfterRide(access, selection, failureRide),
        "manual follow-up cannot claim a ride owned by daily automation");
    CoopMainOnlineRuntime.Flow = null;
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 1 && SystemLauncher.Launches[0].StartsWith("--startOneDragon", StringComparison.Ordinal) &&
        SystemLauncher.Launches[0].Contains(failureAction.Name, StringComparison.Ordinal), "confirmed failure starts the configured task once");
    manualTasks = new(data.FullName);
    await manualTasks.CheckAsync(access, default);
    access.VerifiedFailure = false; // The refreshed result window can expire after the durable dispatch claim.
    Require(SystemLauncher.Launches.Count == 1 && manualTasks.HoldRoleWindowAfterRide(access, selection, failureRide),
        "restarting retains the exact failure claim even after the outcome stops being available");

    var successRide = await ReserveManualRideAsync();
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(successRide, completed: true);
    access.VerifiedFailure = true;
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 2 && SystemLauncher.Launches[1].StartsWith("--startGroups", StringComparison.Ordinal) &&
        SystemLauncher.Launches[1].Contains(successAction.Name, StringComparison.Ordinal), "normal signed completion still runs the original task");

    manualTasks.Save(key, "local", successAction, CoopMainOnlineAction.None);
    var oldRide = await ReserveManualRideAsync();
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(oldRide);
    manualTasks.Save(key, "local", successAction, failureAction);
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 2 && !manualTasks.HoldRoleWindowAfterRide(access, selection, oldRide),
        "enabling failure follow-up after a ride has settled does not run that earlier ride's task");
    Console.WriteLine("PASS manual host follow-ups, default-off compatibility, signed failure, automation ownership and durable role-window hold");

    async Task<CoopPresenceRide> ReserveManualRideAsync()
    {
        var command = Guid.NewGuid();
        Require(await manualHost.SetOnlineAsync(selection, command, () => true) == CoopWriteOutcome.Confirmed, "manual host has a verified lease");
        var verified = manualHost.ReadVerifiedOnline(selection, command)!;
        var ride = manualHost.GameSeats.ReservePresenceRide(selection, Guid.NewGuid(), verified.LeaseId, "local", "联机", () => true)!;
        Require(manualHost.GameSeats.MarkPresenceDispatch(selection, ride, () => true), "record exact host dispatch in the local journal");
        return manualHost.GameSeats.ReadPresenceRide(selection)!;
    }

    async Task SettleManualRideAsync(CoopPresenceRide ride, bool completed = false)
    {
        manualPorts.ExpiredLease = ride.Lease;
        manualPorts.CompletedHostRide = completed ? ride.Ride : null;
        Require(await manualHost.ReconcileOnlineAsync(selection, ride.OnlineCommand, () => true) == CoopWriteOutcome.Rejected,
            "signed status settles only the manual host's current lease");
        access.RideIsCurrent = false;
    }

    string Log(int seconds, string body, string logger = script)
        => $"[{now.AddSeconds(seconds):yyyy-MM-dd HH:mm:ss.fff}] [INF] [Primary:S4:P{pid}:T1] {logger}\r\n{body}\r\n\r\n";
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    data.Delete(recursive: true);
}
Console.WriteLine("PASS co-op main flow: daily calendar, A/B, verified completion and join gates, generated state, optional actions");

Fixture Make(CoopMainOnlineJoinWhen when) => new(CoopMainOnlinePlan.Create(key, "local",
    settings with { JoinWhen = when, JoinLogPattern = "可上线" }, day));

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

file sealed class Fixture(AutomationFlow flow)
{
    internal AutomationFlow Flow = flow;
    internal readonly List<string> Writes = [];
    internal string Route = "";
    internal bool SoloDone, TaskDone, LogMatched, UnconfirmedJoin, WholeDragonDone, HostedRideDone, HostedRideFailed, OtherReady;
    internal bool UnconfirmedFailureLaunch;
    internal Func<FlowActionResult>? WaitingAttempt;

    internal async Task Scan(DateTime now)
    {
        await PlcScanEngine.ScanAsync(Flow, node => Task.FromResult(Read(node, now)), node =>
        {
            Writes.Add(node.Id);
            if (node.Id == CoopMainOnlinePlan.Waiting && WaitingAttempt != null) return Task.FromResult(WaitingAttempt());
            bool unconfirmed = node.Id == CoopMainOnlinePlan.Join && UnconfirmedJoin ||
                node.Id == CoopMainOnlinePlan.RunAfterHostedRideFailure && UnconfirmedFailureLaunch;
            return Task.FromResult(new FlowActionResult
            {
                Ok = !unconfirmed,
                OutcomeUnknown = unconfirmed,
            });
        }, now: now);
    }

    private PlcSignal Read(FlowNode node, DateTime now) => node.Id switch
    {
        CoopMainOnlinePlan.Schedule => PlcSchedule.Sample(Flow, node, now),
        CoopMainOnlinePlan.SoloDone => SoloDone,
        CoopMainOnlinePlan.RouteA => Route == "A",
        CoopMainOnlinePlan.RouteB => Route == "B",
        CoopMainOnlinePlan.BeforeJoinDone => TaskDone,
        CoopMainOnlinePlan.JoinLog => LogMatched,
        "coop-wait-parent" => WholeDragonDone,
        CoopMainOnlinePlan.HostedRideDone => HostedRideDone,
        CoopMainOnlinePlan.HostedRideFailed => HostedRideFailed,
        "other-manual" => OtherReady,
        _ => false,
    };

    internal void Restart() => Flow = JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(Flow))!;
}

file sealed class TestPresence(CoopSelection role) : INativeCoopPorts, IModuleEntitlementSource
{
    internal Guid ExpiredLease;
    internal Guid? CompletedHostRide;
    internal string? TerminalReason;
    public ModuleEntitlement Read(Guid account) => account == role.Account
        ? new(EntitlementStatus.Granted, role.EntitlementGeneration, DateTimeOffset.UtcNow.AddMinutes(1)) : default;

    public Task<OnlineReceipt?> SetOnlineAsync(CoopSelection target, OnlineCommand command, Func<bool> authorize, CancellationToken ct) =>
        Task.FromResult<OnlineReceipt?>(authorize() ? new(target.Room, target.Seat, command.CommandId,
            OnlineVerdict.LeaseConfirmed, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(20), 1, target.RoomCategory) : null);

    public Task<OnlineReceipt?> ReadOnlineAsync(CoopSelection target, OnlineCommand command, Func<bool> authorize, CancellationToken ct) =>
        Task.FromResult<OnlineReceipt?>(authorize() && ExpiredLease != Guid.Empty ? new(target.Room, target.Seat, command.CommandId,
            OnlineVerdict.LeaseNoLongerCurrent, ExpiredLease, default, 2, target.RoomCategory)
            { CompletedHostRide = CompletedHostRide, TerminalReason = TerminalReason } : null);
    public Task<DepartureReceipt?> RequestDepartureAsync(CoopSelection target, DepartureCommand command, Func<bool> authorize, CancellationToken ct)
        => throw new NotSupportedException();
    public Task<DepartureReceipt?> ReadDepartureAsync(CoopSelection target, DepartureCommand command, CancellationToken ct)
        => throw new NotSupportedException();
    public Task<RunnerReply> StartNativeAsync(NativeCommand command, Func<bool> authorize, CancellationToken ct)
        => throw new NotSupportedException();
    public Task<NativeEvidence?> ReadNativeAsync(NativeCommand command, CancellationToken ct)
        => throw new NotSupportedException();
}

file sealed class GuestClock(DateTimeOffset initial) : TimeProvider
{
    internal DateTimeOffset UtcNow = initial;
    internal long Timestamp;
    public override DateTimeOffset GetUtcNow() => UtcNow;
    public override long GetTimestamp() => Timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}
