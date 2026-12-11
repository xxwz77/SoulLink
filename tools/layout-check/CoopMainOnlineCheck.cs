using System.Text.Json;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Services;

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
    Require(assignedHost.GameSeats.ReservePresenceRide(assignedProfile, Guid.NewGuid(), lease.LeaseId, "local",
        "联机", () => true) != null && !assignedHost.CancelIdleOnline(assignedProfile, activeCommand) &&
        assignedHost.ReadVerifiedOnline(assignedProfile, activeCommand) != null, "a live ride lease cannot be canceled by the daily batch");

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
    internal bool SoloDone, TaskDone, LogMatched, UnconfirmedJoin;

    internal async Task Scan(DateTime now)
    {
        await PlcScanEngine.ScanAsync(Flow, node => Task.FromResult(Read(node, now)), node =>
        {
            Writes.Add(node.Id);
            return Task.FromResult(new FlowActionResult
            {
                Ok = node.Id != CoopMainOnlinePlan.Join || !UnconfirmedJoin,
                OutcomeUnknown = node.Id == CoopMainOnlinePlan.Join && UnconfirmedJoin,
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
        _ => false,
    };

    internal void Restart() => Flow = JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(Flow))!;
}

file sealed class TestPresence(CoopSelection role) : INativeCoopPorts, IModuleEntitlementSource
{
    public ModuleEntitlement Read(Guid account) => account == role.Account
        ? new(EntitlementStatus.Granted, role.EntitlementGeneration, DateTimeOffset.UtcNow.AddMinutes(1)) : default;

    public Task<OnlineReceipt?> SetOnlineAsync(CoopSelection target, OnlineCommand command, Func<bool> authorize, CancellationToken ct) =>
        Task.FromResult<OnlineReceipt?>(authorize() ? new(target.Room, target.Seat, command.CommandId,
            OnlineVerdict.LeaseConfirmed, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(20), 1, target.RoomCategory) : null);

    public Task<OnlineReceipt?> ReadOnlineAsync(CoopSelection target, OnlineCommand command, Func<bool> authorize, CancellationToken ct)
        => throw new NotSupportedException();
    public Task<DepartureReceipt?> RequestDepartureAsync(CoopSelection target, DepartureCommand command, Func<bool> authorize, CancellationToken ct)
        => throw new NotSupportedException();
    public Task<DepartureReceipt?> ReadDepartureAsync(CoopSelection target, DepartureCommand command, CancellationToken ct)
        => throw new NotSupportedException();
    public Task<RunnerReply> StartNativeAsync(NativeCommand command, Func<bool> authorize, CancellationToken ct)
        => throw new NotSupportedException();
    public Task<NativeEvidence?> ReadNativeAsync(NativeCommand command, CancellationToken ct)
        => throw new NotSupportedException();
}
