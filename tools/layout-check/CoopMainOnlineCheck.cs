using System.Text.Json;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;
using SoulLink.Views;

var selection = new CoopSelection(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), LocalRole.Main,
    false, "Test main seat", LobbyRoomCategory.Main, Guid.NewGuid());
Require(CoopMainOnlineKey.TryFrom(selection, out var key), "main seat is eligible");
var offlineNode = new FlowNode { Type = FlowNodeType.ActCoopWaitRoomOffline };
bool MatchesOffline(bool main) => CoopMainOnlineKey.MatchesRole(offlineNode, selection, main);
Require(!MatchesOffline(true) && MatchesOffline(false), "legacy node without role only accepts alternate");
offlineNode.Set("role", "");
Require(!MatchesOffline(true) && MatchesOffline(false), "legacy blank role cannot take a main account offline");
FlowNodeCatalog.Get(offlineNode.Type)!.Apply(offlineNode);
Require(offlineNode.Get("role") == "auto" && offlineNode.Params.ContainsKey("user") &&
    MatchesOffline(true) && MatchesOffline(false), "new session node can leave either configured role");
offlineNode.Set("role", "main");
Require(MatchesOffline(true) && !MatchesOffline(false), "main filter");
offlineNode.Set("role", "alternate");
Require(!MatchesOffline(true) && MatchesOffline(false), "alternate filter");
offlineNode.Set("role", CoopMainOnlineKey.RoleReference(selection.Seat, selection.EntitlementGeneration));
Require(MatchesOffline(true) && !CoopMainOnlineKey.MatchesRole(offlineNode, selection with { Seat = Guid.NewGuid() }, true) &&
    !CoopMainOnlineKey.MatchesRole(offlineNode, selection with { EntitlementGeneration = Guid.NewGuid() }, true),
    "a saved seat cannot follow a changed binding");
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
const string cleanupError = "运行结束部分发生异常: Cannot read properties of undefined (reading 'memberOnly')";
var withCleanupError = strict.Take(5).ToList();
withCleanupError.Add((1007, "test", "本次运行正常结束"));
withCleanupError.Add((1008, "test", cleanupError));
withCleanupError.Add((1009, "test", strict.Last().Text));
withCleanupError.Add((1010, "test", "配置组 \"入场\" 执行结束"));
Require(BgiLogParser.ReadNativeCoopSeat(withCleanupError, 1000, "入场", "123456789") is
    { HostReturned: true, GroupEnded: true, HostFailure: BgiCoopHostFailure.None },
    "a cleanup diagnostic does not turn a normal host return into a script failure");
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
{
    var reports = new CoopHostSeatReports();
    var sent = new List<string>();
    Task<bool> Send(string stage, CancellationToken token)
    {
        sent.Add(stage);
        return Task.FromResult(true);
    }
    await reports.FlushAsync(0, Send, default);
    await reports.FlushAsync(4, Send, default);
    await reports.FlushAsync(4, Send, default);
    Require(sent.SequenceEqual(["host-positioned", "host-kicked-2"]), "2P is sent once without waiting for 3P");
    await reports.FlushAsync(28, (stage, _) => { sent.Add(stage); return Task.FromResult(false); }, default);
    Require(sent.Count == 3 && sent.Last() == "host-kicked-3", "a missing 3P receipt blocks 4P");
    try
    {
        await reports.FlushAsync(28, (stage, _) => { sent.Add(stage); throw new HttpRequestException(); }, default);
        throw new InvalidOperationException("network failure not propagated");
    }
    catch (HttpRequestException) { }
    await reports.FlushAsync(28, Send, default);
    await reports.FlushAsync(28, Send, default);
    Require(sent.Skip(2).SequenceEqual(["host-kicked-3", "host-kicked-3", "host-kicked-3", "host-kicked-4"]),
        "next pass retries unconfirmed stages in order without repeating confirmed releases");
    sent.Clear();
    await new CoopHostSeatReports().FlushAsync(28, Send, default);
    Require(sent.SequenceEqual(["host-positioned", "host-kicked-2", "host-kicked-3", "host-kicked-4"]),
        "new ride has independent receipts and can catch up all positions in one pass");
    var late = new CoopHostSeatReports();
    sent.Clear();
    await late.FlushAsync(4, Send, default);
    await late.FlushAsync(4, Send, default);
    await late.FlushAsync(12, Send, default, reconcile: true);
    Require(sent.SequenceEqual(["host-positioned", "host-kicked-2", "host-kicked-3", "host-kicked-2"]),
        "a new 3P report takes priority over rechecking the late 2P binding");
    Console.WriteLine("PASS immediate host seat reports, coalescing, late positions, lost receipt and network retry");
}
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
var oldFollowUp = JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(immediate.Flow))!;
oldFollowUp.RunningActions.Clear();
oldFollowUp.RunningActions[CoopMainOnlinePlan.RunAfterHostedRide] = new()
    { OutcomeUnknown = true, At = day.AddHours(7) };
Require(CoopMainOnlinePlan.PrepareRound(oldFollowUp, day.AddHours(8), null) &&
    oldFollowUp.RunningActions.ContainsKey(CoopMainOnlinePlan.RunAfterHostedRide), "same-day follow-up cannot be duplicated");
Require(CoopMainOnlinePlan.PrepareRound(oldFollowUp, day.AddDays(1).AddHours(5), null) &&
    !oldFollowUp.RunningActions.ContainsKey(CoopMainOnlinePlan.RunAfterHostedRide), "old unconfirmed final action does not block a fresh day");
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
    await run.Scan(due.AddSeconds(2));
    run.Restart();
    await run.Scan(due.AddSeconds(3));
    string[] expected = outcome == "succeeded" ? [CoopMainOnlinePlan.RunAfterHostedRide] : [];
    Require(run.Writes.Skip(3).SequenceEqual(expected), "only successful completion dispatches through the daily graph");
}
Require(CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "host-offline") == false &&
    CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "readiness-timeout") == false &&
    CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "guest-start-failed") == false &&
    CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "guest-route-failed") == false &&
    CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "guest-executor-failed") == false &&
    CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "guest-template-unavailable") == false &&
    CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "unrecognized") == null &&
    CoopMainOnlinePlan.HostedRideFailedOutcome("failed", "coop-prohibited") == true, "only known failures are recognized for recovery");
var uncertainFallback = new Fixture(CoopMainOnlinePlan.Create(key, "local", failureSettings, day));
await uncertainFallback.Scan(day.AddHours(4));
uncertainFallback.SoloDone = true;
uncertainFallback.Route = "A";
await uncertainFallback.Scan(day.AddHours(4).AddSeconds(1));
uncertainFallback.Flow.RunningActions[CoopMainOnlinePlan.RunAfterHostedRideFailure] = new()
    { OutcomeUnknown = true, At = day.AddHours(4).AddSeconds(2) };
uncertainFallback.Restart();
await uncertainFallback.Scan(day.AddHours(4).AddSeconds(3));
Require(uncertainFallback.Flow.RunningActions[CoopMainOnlinePlan.RunAfterHostedRideFailure].IsUnconfirmed &&
    !uncertainFallback.Writes.Contains(CoopMainOnlinePlan.RunAfterHostedRideFailure),
    "an unconfirmed legacy recovery action remains recorded for that round and is never reissued");
Require(CoopMainOnlinePlan.PrepareRound(uncertainFallback.Flow, day.AddDays(1).AddHours(4), null) &&
    !uncertainFallback.Flow.RunningActions.ContainsKey(CoopMainOnlinePlan.RunAfterHostedRideFailure),
    "an unconfirmed legacy recovery action does not block the next day's solo round");
Console.WriteLine("PASS signed failure classification, retained daily settings, normal completion and legacy recovery rollover");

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
    foreach (var mode in new[] { "main", "alternate", "standby", "assigned", "ride", "racing", "revoked", "pending" })
    {
        var alt = selection with { Role = LocalRole.Alternate, AlternateEnabled = true, RoomCategory = LobbyRoomCategory.Alternate };
        var configuredSeat = mode == "alternate" ? alt : selection;
        var activeSeat = mode == "standby" ? alt : configuredSeat;
        var lobby = new TestPresence(activeSeat) { LoseOnlineReply = mode == "pending" };
        var journal = SqliteCoopJournal.CreateNew(Path.Combine(data.FullName, $"offline-{mode}.sqlite"), Guid.NewGuid());
        var engine = new NativeCoopHost(journal, lobby, lobby, TimeProvider.System);
        var client = new CoopPresenceAccess(engine, configuredSeat, journal, lobby) { Standby = activeSeat };
        var command = Guid.NewGuid();
        var accepted = await engine.SetOnlineAsync(activeSeat, Guid.NewGuid(), () => true);
        Require(accepted == (mode == "pending" ? CoopWriteOutcome.Unknown : CoopWriteOutcome.Confirmed), "seed " + mode);
        if (mode == "assigned") client.PushAssignment(lobby.CurrentLease);
        if (mode == "ride") Require(engine.GameSeats.ReservePresenceRide(activeSeat, Guid.NewGuid(), lobby.CurrentLease,
            "local", "联机", () => true) != null, "live ride before leaving");
        int calls = 0;
        client.IdleRequest = (sent, leaseId, role) =>
        {
            calls++;
            Require(sent == command && leaseId == lobby.CurrentLease && role == activeSeat.Role, "exact lease " + mode);
            if (mode == "racing") return System.Net.HttpStatusCode.Conflict;
            lobby.ExpiredLease = leaseId;
            return System.Net.HttpStatusCode.OK;
        };
        bool left = await client.OfflineWaitingAsync(configuredSeat, command, () => mode != "revoked", default);
        bool expected = mode is "main" or "alternate" or "standby" or "pending";
        Require(left == expected && calls == (expected || mode == "racing" ? 1 : 0) &&
            client.StoppedWindow == (expected && mode != "alternate") && client.AlternateStopped == (mode == "alternate") &&
            engine.Read(activeSeat).Online == (expected ? CoopWriteOutcome.Rejected : CoopWriteOutcome.Confirmed), "leave " + mode);
        if (left) Require(await client.OfflineWaitingAsync(configuredSeat, command, () => true, default) && calls == 1,
            "already offline is idempotent " + mode);
    }
    Console.WriteLine("PASS  session waiting exit, legacy binding, role windows, assignment and dispatch races");
    const string script = "BetterGenshinImpact.Service.ScriptService";
    const int pid = 4200;
    string exe = Path.Combine(data.FullName, "BetterGI.exe");
    var now = DateTime.Now.AddSeconds(-10);
    string file = BgiDailyLogProbe.ExpectedPath(exe, now.Date);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    const string selectLogger = "BetterGenshinImpact.ViewModel.Pages.ScriptControlViewModel";
    const string controlLogger = "BetterGenshinImpact.GameTask.Common.TaskControl";
    const string taskLogger = "BetterGenshinImpact.GameTask.TaskRunner";
    const string selectionMessage = "开始连续执行选中配置组:\"联机狗粮\"";
    const string startupFailure = "游戏启动准备失败，未开始执行任务：\"等待游戏就绪超时\"";
    var attemptTime = new DateTimeOffset(now);
    var first = new FlowBgiRunReceipt(exe, "联机狗粮", false, pid, now.ToUniversalTime(), now.Date, 0, "", "");
    BgiDispatchedGroupStatus State(FlowBgiRunReceipt run) => BgiDispatchedGroupEvidence.ReadHostedGroup(run, attemptTime);
    File.WriteAllText(file, Log(1, selectionMessage, selectLogger));
    Require(State(first).State == BgiDispatchedGroupState.AwaitingStart, "selection is not execution");
    File.AppendAllText(file, Log(2, startupFailure, controlLogger).Replace("P4200:", "P4201:") +
        Log(2, startupFailure, controlLogger).Replace("S4:", "S5:") +
        Log(2, startupFailure, controlLogger).Replace(":T1]", ":T2]") + Log(2, startupFailure, script));
    Require(State(first).State == BgiDispatchedGroupState.AwaitingStart, "unrelated process or script cannot authorize retry");
    File.AppendAllText(file, Log(3, startupFailure, controlLogger));
    Require(State(first).State == BgiDispatchedGroupState.StartupFailed &&
        State(first with { TaskName = "其他任务" }).State == BgiDispatchedGroupState.Superseded,
        "startup failure belongs to the selected group and process");
    var retryBase = BgiDispatchedGroupEvidence.ReadTaskLogBaseline(exe, now);
    var second = first with { LogOffset = retryBase.Offset, LogIdentity = retryBase.Identity, LogFingerprint = retryBase.Fingerprint };
    Require(State(second).State == BgiDispatchedGroupState.AwaitingStart, "retry ignores old failure");
    File.AppendAllText(file, Log(4, selectionMessage, selectLogger) +
        Log(5, "配置组 \"联机狗粮\" 加载完成，共1个脚本，开始执行"));
    Require(!State(second).TaskStarted && State(first).State == BgiDispatchedGroupState.Superseded,
        "new selection disarms old retry and loading alone does not confirm execution");
    File.AppendAllText(file, Log(6, "→ \"任务启动！\"", taskLogger) + Log(7, startupFailure, controlLogger));
    Require(State(second) is { State: BgiDispatchedGroupState.Running, TaskStarted: true },
        "runner confirms startup and late failure cannot replay a running task");
    Console.WriteLine("Coop dispatch startup checks passed");
    File.WriteAllText(file, Log(-1, "配置组 \"采集\" 执行结束"));
    var baseline = BgiDispatchedGroupEvidence.ReadTaskLogBaseline(exe, now);
    var evidence = new FlowBgiRunReceipt(exe, "采集", false, pid, now.ToUniversalTime(), baseline.Day,
        baseline.Offset, baseline.Identity, baseline.Fingerprint);
    Require(BgiDispatchedGroupEvidence.ReadDispatchedTaskCompletion(evidence) == null, "no completion before this dispatch begins");
    File.AppendAllText(file, Log(1, "配置组 \"采集\" 加载完成，共1个脚本，开始执行") +
        Log(2, "→ 开始执行JS脚本: \"批发\""));
    Require(BgiDispatchedGroupEvidence.ReadDispatchedTaskCompletion(evidence) == null, "wait while the dispatched task is active");
    var resumed = JsonSerializer.Deserialize<FlowBgiRunReceipt>(JsonSerializer.Serialize(evidence))!;
    File.AppendAllText(file, Log(3, "配置组 \"采集\" 执行结束"));
    Require(BgiDispatchedGroupEvidence.ReadDispatchedTaskCompletion(evidence) != null &&
        BgiDispatchedGroupEvidence.ReadDispatchedTaskCompletion(resumed) != null, "completion is available before and after restoring the dispatch baseline");

    const string dragonLogger = "BetterGenshinImpact.GameTask.OneDragon.OneDragonTask";
    var launchBaseline = BgiDispatchedGroupEvidence.ReadTaskLogBaseline(exe, now);
    var launch = new FlowBgiRunReceipt(exe, "后续", true, pid, now.ToUniversalTime(), launchBaseline.Day,
        launchBaseline.Offset, launchBaseline.Identity, launchBaseline.Fingerprint);
    File.AppendAllText(file, Log(3, "启用一条龙配置：后续", dragonLogger));
    Require(!BgiDispatchedGroupEvidence.HasVerifiedExecution(launch), "selection alone cannot confirm a launch");
    File.AppendAllText(file, Log(3, "一条龙任务执行: 1/2", dragonLogger));
    Require(BgiDispatchedGroupEvidence.HasVerifiedExecution(launch) &&
        !BgiDispatchedGroupEvidence.HasVerifiedExecution(launch with { Pid = pid + 1 }) &&
        !BgiDispatchedGroupEvidence.HasVerifiedExecution(launch with { TaskName = "其他" }),
        "lost focus receipt reconciles only against the matching process and task");
    var childBaseline = BgiDispatchedGroupEvidence.ReadTaskLogBaseline(exe, now);
    var child = new FlowBgiRunReceipt(exe, "日常", true, pid, now.ToUniversalTime(), childBaseline.Day,
        childBaseline.Offset, childBaseline.Identity, childBaseline.Fingerprint) { CompletionGroup = "采集" };
    var whole = child with { CompletionGroup = null };
    var missing = child with { CompletionGroup = "其他组" };
    File.AppendAllText(file, Log(4, "启用一条龙配置：日常", dragonLogger) +
        Log(5, "配置组任务执行：1/2", dragonLogger) + Log(6, "配置组 \"采集\" 加载完成，共1个脚本，开始执行") +
        Log(7, "→ 开始执行JS脚本: \"批发\"") + Log(8, "配置组 \"采集\" 执行结束"));
    Require(BgiDispatchedGroupEvidence.ReadDispatchedTaskCompletion(child) != null &&
        BgiDispatchedGroupEvidence.ReadDispatchedTaskCompletion(whole) == null, "target child finished before parent");
    File.AppendAllText(file, Log(9, "一条龙和配置组任务结束", dragonLogger));
    Require(BgiDispatchedGroupEvidence.ReadDispatchedTaskCompletion(missing) == null &&
        BgiDispatchedGroupEvidence.ReadDispatchedTaskCompletion(whole) != null, "parent completion cannot satisfy a missing child");

    var presence = new TestPresence(selection);
    var host = new NativeCoopHost(SqliteCoopJournal.CreateNew(Path.Combine(data.FullName, "journal.sqlite"), Guid.NewGuid()),
        presence, presence, TimeProvider.System);
    var idleCommand = Guid.NewGuid();
    Require(await host.SetOnlineAsync(selection, idleCommand, () => true) == CoopWriteOutcome.Confirmed &&
        !host.CancelIdleOnline(selection, Guid.NewGuid()) && host.CancelIdleOnline(selection, idleCommand),
        "only the exact automation-owned idle lease can be canceled");
    // Lost status during a roster timeout must not produce a second online write before expiry is proven.
    var waitingPorts = new TestPresence(selection);
    var waitingHost = new NativeCoopHost(SqliteCoopJournal.CreateNew(Path.Combine(data.FullName, "roster.sqlite"), Guid.NewGuid()),
        waitingPorts, waitingPorts, TimeProvider.System);
    var originalCommand = Guid.NewGuid();
    Require(await waitingHost.SetOnlineAsync(selection, originalCommand, () => true) == CoopWriteOutcome.Confirmed &&
        waitingHost.CancelRoom(selection), "roster cancellation starts");
    waitingPorts.AllowPositiveReadback = false;
    Require(await waitingHost.ReconcileOnlineAsync(selection, originalCommand, () => true) == CoopWriteOutcome.Unknown &&
        waitingPorts.OnlineWrites == 1, "missing status is never release evidence");
    var renew = Guid.NewGuid();
    Require(await waitingHost.ResumeRosterAsync(selection, renew, () => true, default, originalCommand)
        == CoopWriteOutcome.Rejected, "unknown release prevents resume");
    waitingPorts.ExpiredLease = waitingPorts.CurrentLease;
    Require(waitingHost.CancelRoom(selection) &&
        await waitingHost.ReconcileOnlineAsync(selection, originalCommand, () => true) == CoopWriteOutcome.Rejected &&
        await waitingHost.ResumeRosterAsync(selection, renew, () => true, default, Guid.NewGuid()) == CoopWriteOutcome.Rejected &&
        await waitingHost.ResumeRosterAsync(selection, renew, () => true, default, originalCommand) == CoopWriteOutcome.Confirmed &&
        waitingPorts.OnlineWrites == 2, "verified release allows one fresh online write");
    var resumedLease = waitingHost.ReadVerifiedOnline(selection, renew)!;
    Require(waitingHost.GameSeats.ReservePresenceRide(selection, Guid.NewGuid(), resumedLease.LeaseId, "local", "联机", () => true)
        is { OriginalOnlineCommand: var firstOnline } && firstOnline == originalCommand, "new ride preserves the daily schedule");
    waitingPorts.ExpiredLease = waitingPorts.CurrentLease;
    Require(waitingHost.CancelRoom(selection, operatorStopped: true) &&
        await waitingHost.ReconcileOnlineAsync(selection, renew, () => true) == CoopWriteOutcome.Rejected &&
        await waitingHost.ResumeRosterAsync(selection, Guid.NewGuid(), () => true, default, renew) == CoopWriteOutcome.Rejected &&
        waitingPorts.OnlineWrites == 2, "manual offline blocks a stale roster resume");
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
    CheckRoleLaunchReceipt();
    void CheckRoleLaunchReceipt()
    {
        const string owner = "S-1-5-21-Fixture";
        var request = DateTimeOffset.UtcNow.AddSeconds(-10);
        long started = BgiProcessProbe.StartedTicks = request.UtcTicks + 1;
        var yielded = new RelayClient.RelayResponse(false, "roleBgiStartV4", 1234, false, started);
        SystemLauncher.Result Read(RelayClient.RelayResponse? reply, int existing = 0, Func<bool>? current = null,
            int session = 42, string sid = owner, string? image = null) =>
            RoleBgiLaunchReceipt.Read(reply, existing, session, sid, image ?? exe, request.UtcTicks, current ?? (() => true), "");
        foreach (var stamp in new long?[] { started, null })
        {
            var result = Read(yielded with { BgiReadyStartUtcTicks = stamp });
            Require(result is { Ok: true, BgiWindowReady: true, BgiForegroundConfirmed: false, Pid: 1234 }
                && CoopHostLaunchReceipt.Verify(result, 42, owner, exe, request, () => true)?.Ticks == started,
                "a responsive new role window survives declined foreground and establishes a verified departure, including old V4");
            Require(Read(yielded with { Ok = true, BgiForegroundConfirmed = true, BgiReadyStartUtcTicks = stamp })
                is { Ok: true, BgiWindowReady: true, BgiForegroundConfirmed: true }, "focused startup succeeds");
        }
        var activate = yielded with { BgiReadyStartUtcTicks = 0 };
        Require(Read(activate, 1234) is { Ok: false, BgiAlreadyRunning: true } &&
            Read(activate with { Ok = true, BgiForegroundConfirmed = true }, 1234) is { Ok: true, BgiAlreadyRunning: true } &&
            !Read(activate, 3456).Ok, "an existing instance must receive focus, with the expected PID");
        int checks = 0;
        Require(!Read(null).Ok && !Read(yielded with { BgiChildPid = 0 }).Ok &&
            !Read(yielded with { Info = "other" }).Ok && !Read(yielded with { BgiForegroundConfirmed = null }).Ok &&
            !Read(yielded with { Ok = true }).Ok && !Read(yielded with { BgiReadyStartUtcTicks = started + 1 }).Ok &&
            !Read(activate).Ok && !Read(yielded, current: () => ++checks == 1).Ok &&
            !Read(yielded, session: 43).Ok && !Read(yielded, sid: "changed").Ok && !Read(yielded, image: exe + ".other").Ok,
            "missing, inconsistent or unauthorized replies cannot acknowledge a new process");
        BgiProcessProbe.StartedTicks = request.UtcTicks - 1;
        Require(!Read(yielded with { BgiReadyStartUtcTicks = null }).Ok, "legacy replies cannot reuse an old process");
        BgiProcessProbe.StartedTicks = started;
        BgiProcessProbe.Exited = true;
        Require(!Read(yielded).Ok, "a process exiting during confirmation cannot be accepted");
        BgiProcessProbe.Exited = false;
    }
    var manualPorts = new TestPresence(selection);
    var manualJournal = SqliteCoopJournal.CreateNew(Path.Combine(data.FullName, "manual.sqlite"), Guid.NewGuid());
    var manualHost = new NativeCoopHost(manualJournal, manualPorts, manualPorts, TimeProvider.System);
    var access = new CoopPresenceAccess(manualHost, selection, manualJournal, manualPorts);
    var successAction = new CoopMainOnlineAction(CoopMainOnlineActionKind.Group, "正常后续");
    var failureAction = new CoopMainOnlineAction(CoopMainOnlineActionKind.OneDragon, "本车失败");
    File.WriteAllText(manualSettingsPath, JsonSerializer.Serialize(new Dictionary<string, object>
    {
        [key.FlowId + "/local"] = new { Action = successAction, Ride = Guid.Empty, Claimed = false },
    }));
    CoopManualHostTasks LoadTasks() => access._rideRules = new(data.FullName, (_, _, _, _, _) => true);
    var manualTasks = LoadTasks();
    Require(manualTasks.Override(key, "local") == successAction && manualTasks.FailureAction(key, "local") == CoopMainOnlineAction.None,
        "legacy manual settings keep successful completion and leave failure dispatch off");
    manualTasks.Save(key, "local", successAction, failureAction);
    manualTasks = LoadTasks();
    Require(manualTasks.Override(key, "local") == successAction && manualTasks.FailureAction(key, "local") == failureAction,
        "both manual follow-up choices reload independently");

    var failureRide = await ReserveManualRideAsync();
    access.RideIsCurrent = true;
    var ended = new BgiCoopSeatEvidence(0, false, false, false, false, 0, GroupEnded: true);
    string? Terminal(CoopPresenceRide ride, BgiCoopSeatEvidence observed, bool runtimeEnded = false) =>
        manualTasks.HostTerminalObservation(access, selection.Seat, ride.Ride, observed, runtimeEnded);
    Require(Terminal(failureRide, ended) == "host-stopped", "verified group failure stops the ride");
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(failureRide);
    Require(manualTasks.HoldRoleWindowAfterRide(access, selection, failureRide), "a finished lease awaits its signed result before automatic login");
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 0 && manualPorts.OnlineWrites == 1, "no rejoin or launch while the signed result is unknown");
    access.VerifiedFailure = CoopHostedRideFailure.None;
    Require(!manualTasks.HoldRoleWindowAfterRide(access, selection, failureRide), "a nonfailure receipt does not hold the host phase");
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 0, "a canceled or otherwise settled nonfailure ride never starts either task");
    access.VerifiedFailure = CoopHostedRideFailure.Failed;
    manualPorts.LoseOnlineReply = true;
    manualPorts.AllowPositiveReadback = false;
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 0 && manualPorts.OnlineWrites == 2, "an unknown rejoin result never starts a task");
    var rejoin = manualPorts.LatestCommand;
    manualHost = new NativeCoopHost(manualJournal, manualPorts, manualPorts, TimeProvider.System);
    access = new CoopPresenceAccess(manualHost, selection, manualJournal, manualPorts);
    manualTasks = LoadTasks();
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 0 && manualPorts.OnlineWrites == 2 && manualPorts.LatestCommand == rejoin,
        "restarting reconciles the same rejoin command without another online write");
    manualPorts.AllowPositiveReadback = true;
    manualPorts.LoseOnlineReply = false;
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 1 && SystemLauncher.Launches[0].StartsWith("--startOneDragon", StringComparison.Ordinal) &&
        SystemLauncher.Launches[0].Contains(failureAction.Name, StringComparison.Ordinal) && access.SignaledToAwait &&
        manualHost.ReadOnline(selection, rejoin) == CoopWriteOutcome.Confirmed,
        "signed rejoin and waiting acknowledgement precede the configured task");
    manualTasks = LoadTasks();
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 1 && manualTasks.HoldRoleWindowAfterRide(access, selection, failureRide),
        "restarting retains the exact failure claim and holds the scheduled host phase");

    var successRide = await ReserveManualRideAsync(rejoin);
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(successRide, completed: true);
    access.VerifiedFailure = CoopHostedRideFailure.Failed;
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 2 && SystemLauncher.Launches[1].StartsWith("--startGroups", StringComparison.Ordinal) &&
        SystemLauncher.Launches[1].Contains(successAction.Name, StringComparison.Ordinal), "normal signed completion still runs the original task");

    manualTasks.Save(key, "local", successAction, CoopMainOnlineAction.None);
    var oldRide = await ReserveManualRideAsync();
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(oldRide);
    manualTasks.Save(key, "local", successAction, failureAction);
    var onlineWrites = manualPorts.OnlineWrites;
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 2 && manualPorts.OnlineWrites == onlineWrites + 1,
        "no selected action for the original run still rejoins without starting a retroactive task");

    access.Window = new CoopMainRoleWindow(LocalRole.Main);
    var scheduledRide = await ReserveManualRideAsync(manualPorts.LatestCommand);
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(scheduledRide);
    access.StoppedWindow = true;
    onlineWrites = manualPorts.OnlineWrites;
    await manualTasks.CheckAsync(access, default);
    Require(manualPorts.OnlineWrites == onlineWrites && SystemLauncher.Launches.Count == 2,
        "manual stop in a timed host phase prevents the recovery write");
    access.StoppedWindow = false;
    var resumedTimedRide = await ReserveManualRideAsync();
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(resumedTimedRide);
    onlineWrites = manualPorts.OnlineWrites;
    access.AssignOnWaitingRead = true;
    await manualTasks.CheckAsync(access, default);
    Require(manualPorts.OnlineWrites == onlineWrites + 1 && SystemLauncher.Launches.Count == 2,
        "an immediate assignment after timed rejoin takes priority over the waiting task");
    access.AssignOnWaitingRead = false;
    access.Window = null;

    var timedNextRide = await ReserveManualRideAsync(manualPorts.LatestCommand);
    await SettleManualRideAsync(timedNextRide, completed: true);
    var dailyRide = await ReserveManualRideAsync(deferDispatch: true);
    var daily = CoopMainOnlinePlan.Create(key, "local", settings with { OnHostedRideFailure = successAction }, day);
    daily.CoopOwnedOnlineCommand = dailyRide.OnlineCommand;
    CoopMainOnlineRuntime.Flow = daily;
    RegisterGroup(dailyRide, running: false);
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(dailyRide);
    await manualTasks.CheckAsync(access, default);
    var dailyRejoin = manualPorts.LatestCommand;
    Require(SystemLauncher.Launches.Count == 3 && SystemLauncher.Launches[2].Contains(successAction.Name, StringComparison.Ordinal) &&
        access.CurrentOwnedHostedOnlineCommand(selection, dailyRide.OnlineCommand) == dailyRejoin, "daily recovery alone selects the daily task and keeps the daily owner");
    var dailySecondRide = await ReserveManualRideAsync(dailyRejoin);
    await SettleManualRideAsync(dailySecondRide);
    SystemLauncher.BeforeDispatch = () => access.PushAssignment(manualPorts.CurrentLease);
    await manualTasks.CheckAsync(access, default);
    SystemLauncher.BeforeDispatch = null;
    Require(SystemLauncher.Launches.Count == 3 && access.CurrentOwnedHostedOnlineCommand(selection, dailyRide.OnlineCommand) == manualPorts.LatestCommand &&
        access.OwnsHostedOnlineCommand(selection, dailyRide.OnlineCommand, dailySecondRide.OnlineCommand),
        "the daily owner survives consecutive failures and a last-moment assignment wins");
    var dailySuccessRide = await ReserveManualRideAsync(manualPorts.LatestCommand);
    await SettleManualRideAsync(dailySuccessRide, completed: true);
    Require(access.HasCompletedHostedRide(selection, access.CurrentOwnedHostedOnlineCommand(selection, dailyRide.OnlineCommand)),
        "daily completion follows the recovered command");
    CoopMainOnlineRuntime.Flow = null;

    var frozen = await ReserveManualRideAsync(running: true);
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    access.VerifiedFailure = CoopHostedRideFailure.Frozen;
    manualPorts.TerminalReason = "frozen";
    manualPorts.FrozenByRide = frozen.Ride;
    manualPorts.FrozenUntil = DateTimeOffset.UtcNow.AddHours(1);
    await SettleManualRideAsync(frozen);
    onlineWrites = manualPorts.OnlineWrites;
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 3 && manualPorts.OnlineWrites == onlineWrites,
        "ending the lease during a running group must neither rejoin nor start a continuation");
    AppendGroup("本次运行正常结束");
    AppendGroup(cleanupError, "ERR");
    AppendGroup("→ 脚本执行结束: \"AAA狗粮联机团购\", 耗时: 39分51.953秒");
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 3, "script messages alone cannot complete the group");
    AppendGroup("配置组 \"联机\" 执行结束");
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 4 && SystemLauncher.Launches.Last().Contains(successAction.Name),
        "a verified child without foreground confirmation keeps tracking until the same local group finishes");
    manualTasks = LoadTasks();
    await manualTasks.CheckAsync(access, default);
    Require(manualPorts.OnlineWrites == onlineWrites && manualHost.ReadOnline(selection, frozen.OnlineCommand) == CoopWriteOutcome.Rejected &&
        SystemLauncher.Launches.Count == 4, "a signed current freeze runs once offline across restarts without rejoining");

    var frozenAtRejoin = await ReserveManualRideAsync();
    manualPorts.TerminalReason = "host-interrupted";
    access.VerifiedFailure = CoopHostedRideFailure.Failed;
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(frozenAtRejoin);
    manualPorts.OnOnline = () =>
    {
        manualPorts.TerminalReason = "frozen";
        manualPorts.FrozenByRide = frozenAtRejoin.Ride;
        return "frozen";
    };
    await manualTasks.CheckAsync(access, default);
    manualPorts.OnOnline = null;
    Require(SystemLauncher.Launches.Count == 5 && SystemLauncher.Launches.Last().Contains(failureAction.Name) &&
        manualHost.ReadOnline(selection, manualPorts.LatestCommand) == CoopWriteOutcome.Rejected,
        "a frozen rejoin readback must verify the original lease and runs offline only after that proof");

    var unrelatedFreeze = await ReserveManualRideAsync();
    manualPorts.TerminalReason = "host-interrupted";
    access.VerifiedFailure = CoopHostedRideFailure.Failed;
    await SettleManualRideAsync(unrelatedFreeze);
    manualPorts.OnOnline = () =>
    {
        manualPorts.TerminalReason = "frozen";
        manualPorts.FrozenByRide = Guid.NewGuid();
        return "frozen";
    };
    onlineWrites = manualPorts.OnlineWrites;
    await manualTasks.CheckAsync(access, default);
    await manualTasks.CheckAsync(access, default);
    manualPorts.OnOnline = null;
    Require(manualPorts.OnlineWrites == onlineWrites + 1 && SystemLauncher.Launches.Count == 5,
        "an unrelated freeze refusal neither starts a task nor repeats an online write");

    var expiredFreeze = await ReserveManualRideAsync();
    manualPorts.TerminalReason = "frozen";
    manualPorts.FrozenByRide = expiredFreeze.Ride;
    manualPorts.FrozenUntil = DateTimeOffset.UtcNow.AddMinutes(-1);
    access.VerifiedFailure = CoopHostedRideFailure.Frozen;
    await SettleManualRideAsync(expiredFreeze);
    onlineWrites = manualPorts.OnlineWrites;
    await manualTasks.CheckAsync(access, default);
    Require(manualPorts.OnlineWrites == onlineWrites && SystemLauncher.Launches.Count == 5,
        "an expired freeze cannot start the offline task");

    manualPorts.TerminalReason = "host-interrupted";
    access.VerifiedFailure = CoopHostedRideFailure.Failed;
    foreach (var interruption in new[] { "取消执行配置组: \"联机\"", "配置组 \"其他\" 加载完成，共1个脚本，开始执行" })
    {
        var interrupted = await ReserveManualRideAsync(running: true);
        await SettleManualRideAsync(interrupted);
        onlineWrites = manualPorts.OnlineWrites;
        AppendGroup(interruption);
        AppendGroup("配置组 \"联机\" 执行结束");
        await manualTasks.CheckAsync(access, default);
        Require(manualPorts.OnlineWrites == onlineWrites && SystemLauncher.Launches.Count == 5,
            "a cancelled or replaced group cannot use a later finish marker");
    }

    var manuallyStopped = await ReserveManualRideAsync();
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    await SettleManualRideAsync(manuallyStopped);
    Require(manualHost.CancelRoom(selection, operatorStopped: true), "record explicit manual stop under the role gate");
    onlineWrites = manualPorts.OnlineWrites;
    await manualTasks.CheckAsync(access, default);
    Require(manualPorts.OnlineWrites == onlineWrites && SystemLauncher.Launches.Count == 5,
        "a confirmed failure followed by manual offline never automatically renews the command");

    const string hotkeyLogger = "BetterGenshinImpact.ViewModel.Pages.HotKeyPageViewModel";
    const string endKey = "检测到您配置的停止快捷键\"End\"按下，停止当前执行任务";
    const string groupFinish = "配置组 \"联机\" 执行结束";
    var lateFinish = await ReserveManualRideAsync(running: true);
    access.RideIsCurrent = true;
    Require(Terminal(lateFinish, ended) == null && Terminal(lateFinish, ended with { HostReturned = true }) == null,
        "neither an early script end nor returning to solo play settles a running group");
    Require(Terminal(lateFinish, ended, runtimeEnded: true) == "host-stopped", "confirmed runtime interruption stops the ride");
    await SettleManualRideAsync(lateFinish);
    onlineWrites = manualPorts.OnlineWrites;
    await manualTasks.CheckAsync(access, default);
    Require(manualPorts.OnlineWrites == onlineWrites && SystemLauncher.Launches.Count == 5,
        "a failed lobby result must not prematurely end the local group");
    manualTasks = LoadTasks();
    AppendGroup(cleanupError, "ERR");
    AppendGroup("→ 脚本执行结束: \"AAA狗粮联机团购\", 耗时: 39分51.953秒");
    AppendGroup(groupFinish);
    AppendAttempt(hotkeyLogger, endKey);
    await manualTasks.CheckAsync(access, default);
    await manualTasks.CheckAsync(access, default);
    Require(manualPorts.OnlineWrites == onlineWrites && SystemLauncher.Launches.Count == 6 &&
        SystemLauncher.Launches.Last().Contains(successAction.Name), "late local completion wins once over lobby failure");

    var dailyFinish = await ReserveManualRideAsync(deferDispatch: true);
    var dailyFlow = CoopMainOnlinePlan.Create(key, "local", settings with { AfterHostedRide = successAction }, day);
    dailyFlow.CoopOwnedOnlineCommand = dailyFinish.OnlineCommand;
    CoopMainOnlineRuntime.Flow = dailyFlow;
    RegisterGroup(dailyFinish, running: true);
    access.RideIsCurrent = true;
    AppendGroup(cleanupError, "ERR");
    Require(Terminal(dailyFinish, ended) == null, "cleanup diagnostics must not produce an interruption report");
    await manualTasks.CheckAsync(access, default);
    Require(!access.HasCompletedHostedRide(selection, dailyFinish.OnlineCommand), "daily plan waits through cleanup");
    AppendGroup("→ 脚本执行结束: \"AAA狗粮联机团购\", 耗时: 39分51.953秒");
    AppendGroup("配置组 \"联机\" 执行结束");
    Require(Terminal(dailyFinish, ended) == "host-returned" && Terminal(lateFinish, ended) == null &&
        Terminal(dailyFinish, ended with { GroupStartedAtMs = 1 }) == null,
        "normal group completion settles only this dispatch even without a return signal");
    Require(Terminal(dailyFinish, ended with { RosterCanceled = true }) == "host-stopped",
        "roster cancellation cannot masquerade as normal completion");
    AppendAttempt(hotkeyLogger, endKey);
    await SettleManualRideAsync(dailyFinish);
    onlineWrites = manualPorts.OnlineWrites;
    await manualTasks.CheckAsync(access, default);
    Require(access.HasCompletedHostedRide(selection, dailyFinish.OnlineCommand) &&
        manualPorts.OnlineWrites == onlineWrites && SystemLauncher.Launches.Count == 6,
        "handoff goes only to the owning daily plan without starting a separate manual task");
    CoopMainOnlineRuntime.Flow = null;
    var stoppedEarly = await ReserveManualRideAsync(running: true);
    access.RideIsCurrent = true;
    AppendAttempt(hotkeyLogger, endKey);
    AppendGroup(groupFinish);
    Require(Terminal(stoppedEarly, ended) == "host-stopped", "stop during the group survives a trailing finish");
    await SettleManualRideAsync(stoppedEarly);
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 6, "a real stop cannot start a continuation");

    var stoppedLate = await ReserveManualRideAsync(running: true);
    access.RideIsCurrent = true;
    AppendGroup("命令2: start-dragon");
    AppendGroup("→ 脚本执行结束: \"AAA狗粮联机团购\", 耗时: 5分43.657秒");
    AppendAttempt(taskLogger, "→ \"任务结束\"");
    AppendGroup(groupFinish);
    AppendAttempt(hotkeyLogger, endKey);
    Require(Terminal(stoppedLate, ended) == "host-returned", "an idle stop after a group finish cannot interrupt the ride");
    await SettleManualRideAsync(stoppedLate, completed: true);
    manualTasks = LoadTasks();
    await manualTasks.CheckAsync(access, default);
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 7 && SystemLauncher.Launches.Last().Contains(successAction.Name),
        "after reload the completed group starts its configured follow-up exactly once");

    var nextTask = await ReserveManualRideAsync(running: true);
    access.RideIsCurrent = true;
    AppendGroup(groupFinish);
    Require(Terminal(nextTask, ended) == "host-returned", "finish recorded before the next poll");
    AppendAttempt(hotkeyLogger, endKey);
    AppendAttempt(taskLogger, "→ \"任务启动！\"");
    Require(Terminal(nextTask, ended) == "host-returned", "a later task cannot undo the original completion");
    await SettleManualRideAsync(nextTask, completed: true);
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 7, "do not replace a task that started after the group finished");
    var autoDragon = await ReserveManualRideAsync(running: true);
    access.RideIsCurrent = true;
    AppendGroup(groupFinish);
    AppendAttempt("BetterGenshinImpact.GameTask.OneDragon.OneDragonTask", "启用一条龙配置: 后续");
    Require(Terminal(autoDragon, ended) == "host-returned", "a new dragon belongs to a separate task");
    await SettleManualRideAsync(autoDragon);
    await manualTasks.CheckAsync(access, default);
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 7, "local completion cannot replace an already started dragon");
    Console.WriteLine("PASS stop before/after completion, reload and a new task after completion");

    App.IsCoopClient = true;
    var manualDragon = new CoopMainOnlineAction(CoopMainOnlineActionKind.OneDragon, "手动 日常");
    var dailyDragon = new CoopMainOnlineAction(CoopMainOnlineActionKind.OneDragon, "定时 日常");
    manualTasks.Save(key, "local", manualDragon, CoopMainOnlineAction.None);
    var scheduled = new Fixture(CoopMainOnlinePlan.Create(key, "local", settings with
    {
        AfterHostedRide = dailyDragon, WhileWaiting = CoopMainOnlineAction.None,
        BeforeJoin = CoopMainOnlineAction.None, JoinWhen = CoopMainOnlineJoinWhen.Immediate
    }, day));
    scheduled.Restart();
    Require(CoopMainOnlinePlan.IsStandaloneSupported(scheduled.Flow), "daily dragon survives standalone plan validation");
    CoopMainOnlineRuntime.Flow = scheduled.Flow;
    manualTasks = LoadTasks();
    var manualOnly = await ReserveManualRideAsync(running: true);
    access.RideIsCurrent = true;
    await manualTasks.CheckAsync(access, default);
    AppendGroup(groupFinish);
    AppendAttempt(hotkeyLogger, endKey);
    await SettleManualRideAsync(manualOnly, completed: true);
    await manualTasks.CheckAsync(access, default);
    manualTasks = LoadTasks();
    await manualTasks.CheckAsync(access, default);
    Require(SystemLauncher.Launches.Count == 8 && SystemLauncher.Launches.Last() == "--startOneDragon \"手动 日常\"",
        "standalone manual ride uses its own named dragon once across reload");

    var at = day.Add(settings.Time.ToTimeSpan());
    await scheduled.Scan(at);
    scheduled.SoloDone = true;
    scheduled.Route = "A";
    await scheduled.Scan(at.AddSeconds(1));
    Require(scheduled.Writes.SequenceEqual([CoopMainOnlinePlan.Solo, CoopMainOnlinePlan.Join]), "daily A route joined");
    var scheduledDragonRide = await ReserveManualRideAsync(deferDispatch: true);
    scheduled.Flow.CoopOwnedOnlineCommand = scheduledDragonRide.OnlineCommand;
    RegisterGroup(scheduledDragonRide, running: true);
    access.RideIsCurrent = true;
    await SettleManualRideAsync(scheduledDragonRide);
    await manualTasks.CheckAsync(access, default);
    scheduled.HostedRideDone = access.HasCompletedHostedRide(selection, scheduledDragonRide.OnlineCommand);
    await scheduled.Scan(at.AddSeconds(2));
    Require(!scheduled.HostedRideDone && scheduled.Writes.Count == 2, "lobby release alone cannot start a dragon");
    AppendGroup(groupFinish);
    AppendAttempt(hotkeyLogger, endKey);
    await manualTasks.CheckAsync(access, default);
    scheduled.HostedRideDone = access.HasCompletedHostedRide(selection, scheduledDragonRide.OnlineCommand);
    await scheduled.Scan(at.AddSeconds(3));
    scheduled.Restart();
    CoopMainOnlineRuntime.Flow = scheduled.Flow;
    await manualTasks.CheckAsync(access, default);
    await scheduled.Scan(at.AddSeconds(4));
    var post = scheduled.Flow.FindNode(CoopMainOnlinePlan.RunAfterHostedRide)!;
    Require(scheduled.HostedRideDone && scheduled.Writes.Count == 3 && scheduled.Writes.Last() == post.Id &&
        post.Type == FlowNodeType.ActStartOneDragon && CoopMainOnlinePlan.TaskName(post) == dailyDragon.Name &&
        SystemLauncher.Launches.Count == 8, "only the owning schedule dispatches the selected dragon once");
    Console.WriteLine("PASS standalone manual and scheduled dragons, delayed completion, distinct selections and no duplicates");
    CoopMainOnlineRuntime.Flow = null;
    App.IsCoopClient = false;

    var retryRide = await ReserveManualRideAsync(deferDispatch: true);
    access.RideIsCurrent = true;
    var retryRequest = new CoopRideRequest("local", "联机", retryRide.Ride, selection.Seat, [new(selection.Seat, retryRide.HostUid!, 1)]);
    const string retrySid = "S-1-5-21-Fixture";
    FlowBgiRunReceipt AttemptReceipt(DateTimeOffset time, int process)
    {
        var cursor = BgiDispatchedGroupEvidence.ReadTaskLogBaseline(exe, DateTime.Now);
        return new(exe, "联机", false, process, time.UtcDateTime, cursor.Day, cursor.Offset, cursor.Identity, cursor.Fingerprint);
    }
    var dispatchedAt = retryRide.DispatchedAt!.Value;
    var original = AttemptReceipt(dispatchedAt, pid);
    Require(manualTasks.RecordDispatch(access, retryRequest, 42, retrySid, dispatchedAt, original), "original receipt");
    await Task.Delay(5);
    void AppendAttempt(string logger, string body) =>
        File.AppendAllText(file, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [INF] [Primary:S42:P{pid}:T1] {logger}\r\n{body}\r\n\r\n");
    AppendAttempt(selectLogger, "开始连续执行选中配置组:\"联机\"");
    var retryAt = DateTimeOffset.UtcNow;
    Require(!manualTasks.RecordDispatch(access, retryRequest, 42, retrySid, retryAt, AttemptReceipt(retryAt, pid + 1), original),
        "a selection without a verified startup failure cannot be replaced");
    AppendAttempt(controlLogger, startupFailure);
    Require(Terminal(retryRide, ended) == "host-stopped", "startup failure terminates the original receipt");
    retryAt = DateTimeOffset.UtcNow;
    var nextReceipt = AttemptReceipt(retryAt, pid + 1);
    Require(!manualTasks.RecordDispatch(access, retryRequest, 42, "wrong-sid", retryAt, nextReceipt, original) &&
        !manualTasks.RecordDispatch(access, retryRequest, 42, retrySid, retryAt, nextReceipt, original with { Pid = 10 }) &&
        manualTasks.RecordDispatch(access, retryRequest, 42, retrySid, retryAt, nextReceipt, original),
        "only the exact failed launch on the same session can be replaced");
    manualTasks = LoadTasks();
    Require(Terminal(retryRide, ended) == null, "first failure does not contaminate second process");
    await Task.Delay(5);
    foreach (var (logger, body) in new[] { (selectLogger, "开始连续执行选中配置组:\"联机\""), (controlLogger, startupFailure) })
        File.AppendAllText(file, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [INF] [Primary:S42:P{pid + 1}:T2] {logger}\r\n{body}\r\n\r\n");
    var thirdAt = DateTimeOffset.UtcNow;
    Require(Terminal(retryRide, ended) == "host-stopped" &&
        !manualTasks.RecordDispatch(access, retryRequest, 42, retrySid, thirdAt, AttemptReceipt(thirdAt, pid + 2), nextReceipt) &&
        manualHost.GameSeats.ReadPresenceRide(selection)!.DispatchedAt == dispatchedAt,
        "retry retains one dispatch after reload and old failure is excluded");
    Console.WriteLine("PASS single retry receipt, owner, process and dispatch continuity");
    Console.WriteLine("PASS foreground unconfirmed, cleanup error, normal finish after lease expiry, daily handoff, cancellation and replacement");
    Console.WriteLine("PASS shared host recovery, signed waiting and freezes, daily lineage, manual stop, assignment priority, and restart idempotency");

    async Task<CoopPresenceRide> ReserveManualRideAsync(Guid command = default, bool running = false, bool deferDispatch = false)
    {
        if (command == Guid.Empty)
        {
            command = Guid.NewGuid();
            Require(await manualHost.SetOnlineAsync(selection, command, () => true) == CoopWriteOutcome.Confirmed, "manual host has a verified lease");
        }
        var verified = manualHost.ReadVerifiedOnline(selection, command)!;
        var ride = manualHost.GameSeats.ReservePresenceRide(selection, Guid.NewGuid(), verified.LeaseId, "local", "联机", () => true, "123456789")!;
        Require(manualHost.GameSeats.MarkPresenceDispatch(selection, ride, () => true), "record exact host dispatch in the local journal");
        var dispatched = manualHost.GameSeats.ReadPresenceRide(selection)!;
        if (!deferDispatch) RegisterGroup(dispatched, running);
        return dispatched;
    }

    void AppendGroup(string message, string level = "INF") =>
        File.AppendAllText(file, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [Primary:S42:P{pid}:T1] {script}\r\n{message}\r\n\r\n");

    void RegisterGroup(CoopPresenceRide ride, bool running)
    {
        var requested = ride.DispatchedAt!.Value;
        var before = BgiDispatchedGroupEvidence.ReadTaskLogBaseline(exe, DateTime.Now);
        const string sid = "S-1-5-21-Fixture";
        var launch = new SystemLauncher.Result(!running, "", pid, DispatchRoute: App.IsCoopClient ? "当前会话" : "角色代理",
            BgiForegroundConfirmed: running ? (App.IsCoopClient ? false : null) : true);
        DateTime? Verify(SystemLauncher.Result result, Func<bool> owns) =>
            CoopHostLaunchReceipt.Verify(result, 42, sid, exe, requested, owns);
        BgiProcessProbe.StartedTicks = requested.UtcTicks - 1;
        Require(Verify(launch, () => true) == null, "an older process cannot establish the dispatch");
        BgiProcessProbe.StartedTicks = requested.UtcTicks;
        Require(Verify(launch with { Pid = 0 }, () => true) == null &&
            Verify(new(false, "", pid), () => true) == null &&
            CoopHostLaunchReceipt.Verify(launch, 42, "other-owner", exe, requested, () => true) == null &&
            CoopHostLaunchReceipt.Verify(launch, 42, sid, exe + ".other", requested, () => true) == null &&
            Verify(launch with { SessionMismatch = true }, () => true) == null &&
            Verify(launch with { BgiAlreadyRunning = true }, () => true) == null &&
            Verify(launch, () => false) == null, "missing PID, reused process or lost authority cannot establish a dispatch");
        var started = Verify(launch, () => true);
        Require(started.HasValue && manualTasks.RecordDispatch(access,
            new("local", "联机", ride.Ride, selection.Seat, [new(selection.Seat, ride.HostUid!, 1)]), 42, sid, requested,
            new(exe, "联机", false, pid, started.Value, before.Day, before.Offset, before.Identity, before.Fingerprint)),
            "persist verified host dispatch before tracking the group");
        AppendGroup("配置组 \"联机\" 加载完成，共1个脚本，开始执行");
        AppendGroup("→ 开始执行JS脚本: \"AAA狗粮联机团购\"");
        AppendGroup("是1p，检测当前总人数");
        AppendGroup("当前联机世界玩家总数（含自己）：4");
        if (!running) AppendGroup("配置组 \"联机\" 未成功完成，结果: Failed");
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
    internal bool SoloDone, TaskDone, LogMatched, UnconfirmedJoin, WholeDragonDone, HostedRideDone, OtherReady;
    internal Func<FlowActionResult>? WaitingAttempt;

    internal async Task Scan(DateTime now)
    {
        await PlcScanEngine.ScanAsync(Flow, node => Task.FromResult(Read(node, now)), node =>
        {
            Writes.Add(node.Id);
            if (node.Id == CoopMainOnlinePlan.Waiting && WaitingAttempt != null) return Task.FromResult(WaitingAttempt());
            bool unconfirmed = node.Id == CoopMainOnlinePlan.Join && UnconfirmedJoin;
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
        "other-manual" => OtherReady,
        _ => false,
    };

    internal void Restart() => Flow = JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(Flow))!;
}

file sealed class TestPresence(CoopSelection role) : INativeCoopPorts, IModuleEntitlementSource
{
    private readonly Dictionary<Guid, OnlineReceipt> _receipts = [];
    internal Guid ExpiredLease;
    internal Guid? CompletedHostRide;
    internal string? TerminalReason;
    internal Guid? FrozenByRide;
    internal DateTimeOffset? FrozenUntil;
    internal bool LoseOnlineReply;
    internal bool AllowPositiveReadback = true;
    internal int OnlineWrites { get; private set; }
    internal Guid LatestCommand { get; private set; }
    internal Guid CurrentLease => _receipts.GetValueOrDefault(LatestCommand)?.LeaseId ?? Guid.Empty;
    internal Func<string?>? OnOnline;
    public ModuleEntitlement Read(Guid account) => account == role.Account
        ? new(EntitlementStatus.Granted, role.EntitlementGeneration, DateTimeOffset.UtcNow.AddMinutes(1)) : default;

    public Task<OnlineReceipt?> SetOnlineAsync(CoopSelection target, OnlineCommand command, Func<bool> authorize, CancellationToken ct)
    {
        if (!authorize()) return Task.FromResult<OnlineReceipt?>(null);
        OnlineWrites++;
        LatestCommand = command.CommandId;
        var refused = OnOnline?.Invoke();
        var receipt = refused == null
            ? new OnlineReceipt(target.Room, target.Seat, command.CommandId, OnlineVerdict.LeaseConfirmed, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddMinutes(20), 1, target.RoomCategory)
            : new OnlineReceipt(target.Room, target.Seat, command.CommandId, OnlineVerdict.Rejected, Guid.Empty, default, 0,
                target.RoomCategory) { TerminalReason = refused };
        _receipts[command.CommandId] = receipt;
        return Task.FromResult<OnlineReceipt?>(LoseOnlineReply ? null : receipt);
    }

    public Task<OnlineReceipt?> ReadOnlineAsync(CoopSelection target, OnlineCommand command, Func<bool> authorize, CancellationToken ct)
    {
        if (!authorize() || !_receipts.TryGetValue(command.CommandId, out var receipt)) return Task.FromResult<OnlineReceipt?>(null);
        if (ExpiredLease == receipt.LeaseId && ExpiredLease != Guid.Empty)
            return Task.FromResult<OnlineReceipt?>(receipt with { Verdict = OnlineVerdict.LeaseNoLongerCurrent, RosterRevision = 2,
                CompletedHostRide = CompletedHostRide, TerminalReason = TerminalReason, FrozenByRideId = FrozenByRide, FrozenUntil = FrozenUntil });
        return Task.FromResult<OnlineReceipt?>(AllowPositiveReadback ? receipt : null);
    }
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
