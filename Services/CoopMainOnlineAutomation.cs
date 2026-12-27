using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Relay;
using SoulLink.Views;

namespace SoulLink.Services;

internal static class CoopSoloRetryGuard
{
    private const string Schedule = CoopMainOnlinePlan.Schedule;
    private const string Solo = CoopMainOnlinePlan.Solo;

    private static string? Fingerprint(AutomationFlow flow)
    {
        if (!CoopMainOnlinePlan.IsStandaloneSupported(flow)) return null;
        var plan = FlowEdits.DraftOf(flow);
        plan.FindNode(Schedule)!.Set("time", "00:00:00");
        plan.EditorPlanId = null;
        plan.EditorTrees = null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FlowEdits.DefinitionOf(plan))));
    }

    // A replacement installation or a different file with the same name is not the original job.
    private static string? Inputs(AutomationFlow flow, string exe)
    {
        try
        {
            var settings = CoopMainOnlinePlan.ReadSettings(flow);
            if (!CoopRideLaunch.TryReadSoloGroup(exe, settings.SoloGroup, out var group, out var bytes, out _)) return null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFullPath(group)));
            hash.AppendData(SHA256.HashData(bytes));
            if (settings.SoloDragon.Length != 0)
            {
                string root = Path.GetDirectoryName(exe)!;
                var path = Path.Combine(root, "User", "OneDragon", settings.SoloDragon + ".json");
                if (!File.Exists(path) || !CoopRideLaunch.ValidPath(root, path)) return null;
                using var file = File.OpenRead(path);
                hash.AppendData(SHA256.HashData(file));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    internal static CoopSoloRetry? Rejected(AutomationFlow flow, Account account, string exe)
    {
        if (!flow.RunningActions.TryGetValue(Solo, out var attempt) || !attempt.IsUnconfirmed ||
            !flow.ContactPulseAt.TryGetValue(Schedule, out var pulse) || pulse != attempt.At || pulse.Date != DateTime.Today ||
            flow.ScheduleLastTriggeredDay.GetValueOrDefault(Schedule) != pulse.Date ||
            flow.RunningActions.Count != 1 || flow.ActionResults.Count != 0 || !flow.Enabled || flow.Paused ||
            !RemoteLink.State.SignedIn || Fingerprint(flow) is not { } definition || Inputs(flow, exe) is not { } inputs) return null;
        return new(flow.Id, account.Id, account.UserName, ModuleMessaging.ProfileKey, pulse, definition, inputs,
            CoopMainOnlinePlan.ReadSettings(flow).Time);
    }

    internal static bool Current(this CoopSoloRetry retry, AutomationFlow flow)
    {
        if (ScheduleRunnerHost.IsShuttingDown || RemoteLink.DesktopPluginAccountLifetime.IsCancellationRequested ||
            !RemoteLink.State.SignedIn || retry.ProfileKey != ModuleMessaging.ProfileKey ||
            flow.Id != retry.FlowId || flow.AccountId != retry.AccountId ||
            !App.Config.Accounts.Any(a => a.Id == retry.AccountId && a.UserName == retry.UserName) ||
            !CoopMainOnlineRuntime.FlowAvailable(flow) || Fingerprint(flow) != retry.Definition ||
            CoopMainOnlinePlan.ReadSettings(flow).Time != retry.Clock) return false;
        string exe = App.IsCoopClient ? BgiPathResolver.GetBoundPath(retry.UserName) : BgiPathResolver.GetTaskPath(retry.UserName);
        return retry.Inputs is { Length: 64 } && Inputs(flow, exe) == retry.Inputs;
    }

    internal static CoopSoloRetry? Edit(this CoopSoloRetry retry, AutomationFlow previous, AutomationFlow saved, DateTime now)
    {
        if (!retry.SameAttempt(previous, now) || !retry.Current(previous) ||
            previous.Id != saved.Id || previous.AccountId != saved.AccountId ||
            !saved.Enabled || saved.Paused || Fingerprint(saved) != retry.Definition) return null;
        var next = CoopMainOnlinePlan.ReadSettings(saved).Time;
        if (next == retry.Clock) return retry;
        var at = now.Date + next.ToTimeSpan();
        return at > now && (retry.RetryAt == null || retry.RetryAt > now)
            ? retry with { Clock = next, RetryAt = at } : null;
    }
}

internal static partial class CoopMainOnlineRuntime
{
    private static readonly ConditionalWeakTable<AutomationFlow, Dictionary<string, DateTime>> NextReceiptRead = new();

    internal static bool IsGenerated(AutomationFlow flow) => CoopMainOnlineKey.TryFrom(flow, out _);

    internal static bool FlowAvailable(AutomationFlow flow)
        => CoopMainOnlineKey.TryFrom(flow, out var key) &&
            TryTarget(Volatile.Read(ref _current), key, flow.AccountId, SoloGroup(flow), out _, out _);

    internal static bool AlternateFlowAvailable(AutomationFlow flow) =>
        Volatile.Read(ref _current)?.Access is CoopPresenceAccess access && TryAccount(flow.AccountId, out _) &&
        access.ConfiguredSeats().Any(item => item.Selection.Role == LocalRole.Alternate &&
            CoopAlternateOnlinePlan.Id(item.Selection) == flow.Id && access.ReadRoleSettings(item.Selection)?.LocalAccountId == flow.AccountId);

    private static string SoloGroup(AutomationFlow flow) => flow.FindNode(CoopMainOnlinePlan.Solo) is { } solo
        ? CoopMainOnlinePlan.SoloGroupName(solo) : "";

    private static bool TryTarget(Run? run, CoopMainOnlineKey key, string accountId, string soloGroup,
        out CoopSelection selection, out Account account)
    {
        selection = default!;
        account = default!;
        if (App.IsCoopClient && !App.CoopClientAuthorized ||
            run?.Access is not CoopPresenceAccess access || !key.IsValid || !CoopRideLaunch.ValidGroupName(soloGroup) ||
            !TryAccount(accountId, out account)) return false;
        var match = access.ConfiguredSeats().Where(seat => CoopMainOnlineKey.TryFrom(seat.Selection, out var id) &&
            id == key && access.IsAuthorized(seat.Selection)).Take(2).ToArray();
        if (match.Length != 1 || access.ReadRoleSettings(match[0].Selection) is not { Main: true } role ||
            role.LocalAccountId != accountId || !access.HasUniqueSessionBinding(match[0].Selection) ||
            access.RoleWindow(match[0].Selection) != null) return false;
        selection = match[0].Selection;
        return true;
    }

    private static bool TryAccount(string accountId, out Account account)
    {
        var matches = CoopRideLaunch.LocalAccounts().Where(candidate => candidate.Id == accountId).Take(2).ToArray();
        account = matches.Length == 1 ? matches[0] : null!;
        return matches.Length == 1;
    }

    internal static string? BlockingRide(string accountId, string action)
    {
        if (Volatile.Read(ref _current)?.Access is not CoopPresenceAccess access) return null;
        foreach (var candidate in access.ConfiguredSeats())
        {
            if (access.ReadRoleSettings(candidate.Selection)?.LocalAccountId != accountId ||
                access.ReadRoleStatus(candidate.Selection) is not { } status ||
                !status.RideIsCurrent && !access.HasHostedAssignment(candidate.Selection)) continue;
            string reason = $"联机进行中，已阻止「{action}」停止 BetterGI。请先结束本车。";
            CoopModuleActivity.Write(accountId, candidate.Selection.Seat, "联机任务保护", reason, status.RideIsCurrent && status.Ride is { } ride ? $"车次 {ride.Ride:N}" : "已收到新发车指令");
            return reason;
        }
        return null;
    }

    internal static string[] RoleOptions(string accountId)
    {
        if (Volatile.Read(ref _current)?.Access is not CoopPresenceAccess access || accountId.Length == 0) return [];
        return access.ConfiguredSeats().Where(seat => access.ReadRoleSettings(seat.Selection)?.LocalAccountId == accountId)
            .Select(seat => $"{(seat.Selection.Role == LocalRole.Main ? "大号" : "小号")} · {seat.Label.Replace('|', '／')}|" +
                CoopMainOnlineKey.RoleReference(seat.Selection.Seat, seat.Selection.EntitlementGeneration))
            .ToArray();
    }

    internal static async Task RetireRoleScheduleAsync(CoopSelection previous, string accountId)
    {
        string id = CoopMainOnlineKey.TryFrom(previous, out var main) ? main.FlowId : CoopAlternateOnlinePlan.Id(previous);
        var config = App.Config;
        if (!FlowRunner.SnapshotScheduleFlows(config, []).Any(flow => flow.Id == id && flow.AccountId == accountId)) return;
        try { await FlowRunner.SetAutomaticRunAsync(config, id, accountId, enabled: false).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence seat={previous.Seat:N} phase=retire_role_schedule error={error.GetType().Name}");
        }
    }

    internal static DogfoodEndingRoute Route(AutomationFlow flow, DateTime now)
    {
        var state = AccountStateCenter.Get(flow.AccountId);
        if (state is not { DogfoodValid: true } ||
            !string.Equals(state.DogfoodDate, DogfoodRecordReader.CurrentBusinessDay(now).ToString("yyyy/MM/dd",
                CultureInfo.InvariantCulture), StringComparison.Ordinal)) return DogfoodEndingRoute.Unknown;
        if (IsGenerated(flow) && (!flow.ActionResults.TryGetValue(CoopMainOnlinePlan.Solo, out var solo) ||
            solo.BgiRun is not { CompletedAt: not null } run ||
            state.DogfoodFileWriteAt.ToUniversalTime() < run.ProcessStartUtc.AddSeconds(-1))) return DogfoodEndingRoute.Unknown;
        return state.DogfoodRoute;
    }

    internal static PlcSignal ReadCompletion(AutomationFlow flow, FlowNode contact, string exe, bool mutable)
    {
        if (!IsGenerated(flow) || !flow.ActionResults.TryGetValue(contact.Get("task"), out var action) ||
            action is not { Ok: true, BgiRun: { } evidence } ||
            !string.Equals(evidence.Exe, exe, StringComparison.OrdinalIgnoreCase)) return new(false, false);
        if (contact.GetBool("wholeDragon", false))
        {
            if (evidence.RideObservedWhileWaiting) return true;
            if (CoopMainOnlineKey.TryFrom(flow, out var key) && Volatile.Read(ref _current) is { } run &&
                TryTarget(run, key, flow.AccountId, SoloGroup(flow), out var selection, out _) &&
                run.Access is CoopPresenceAccess access && (access.ReadRoleStatus(selection) is { RideIsCurrent: true } ||
                    HasCompletedHostedRide(run, flow, selection) || HasOwnedHostedRide(flow, selection, access)))
            {
                if (mutable) evidence.RideObservedWhileWaiting = true;
                return true;
            }
            return mutable && BgiDataCenter.ReadWholeDragonCompletion(evidence).HasValue;
        }
        if (evidence.CompletedAt.HasValue) return true;
        if (!mutable || BgiDataCenter.ReadDispatchedTaskCompletion(evidence) is not { } completed) return false;
        evidence.CompletedAt = completed;
        return true;
    }

    internal static PlcSignal ReadJoinLog(AutomationFlow flow, FlowNode contact, DateTime now, bool refresh)
    {
        if (!IsGenerated(flow) || Route(flow, now) != DogfoodEndingRoute.EndingA ||
            !flow.ActionResults.TryGetValue(CoopMainOnlinePlan.Solo, out var result) ||
            result.BgiRun?.CompletedAt is not { } after) return false;
        string pattern = contact.Get("pattern");
        if (!PlcLogMatcher.ValidPattern(pattern, false)) return new(false, false);
        var tail = BgiLogCenter.ReadAutomationTail(flow.AccountId, "", refresh);
        return tail?.Lines.Any(line => line.HasLogTime && line.At > after && line.At <= now &&
            PlcLogMatcher.MatchText(line.Text, pattern, false, "")) == true;
    }

    internal static PlcSignal ReadHostedRideCompletion(AutomationFlow flow)
    {
        if (!CoopMainOnlineKey.TryFrom(flow, out var key) || Volatile.Read(ref _current) is not { } run ||
            !TryTarget(run, key, flow.AccountId, SoloGroup(flow), out var selection, out _)) return new(false, false);
        return HasCompletedHostedRide(run, flow, selection);
    }

    // The saved node still carries the user's task choice. The module dispatches recovery for every host role.
    internal static PlcSignal ReadHostedRideFailure(AutomationFlow flow, bool refresh) => new(false, false);

    private static Guid? OwnedJoinCommand(AutomationFlow flow) =>
        flow.CoopOwnedOnlineCommand is { } command && flow.FindNode(CoopMainOnlinePlan.Join) is { } join &&
        flow.ActionResults.TryGetValue(join.Id, out var joined) && joined is { Ok: true, ReceiptVerifiedExecuted: true } &&
        command == StableCommand(flow, join, joined.At) ? command : null;

    internal static bool IsCurrentDailyHostedRun(AutomationFlow flow) => flow.Enabled && !flow.Paused &&
        (OwnedJoinCommand(flow).HasValue || flow.CoopOwnedOnlineCommand is { } original &&
            flow.FindNode(CoopMainOnlinePlan.Join) is { } join && flow.RunningActions.TryGetValue(join.Id, out var pending) &&
            original == StableCommand(flow, join, pending.At));

    private static bool HasOwnedHostedRide(AutomationFlow flow, CoopSelection selection, CoopPresenceAccess access) =>
        OwnedJoinCommand(flow) is { } command && access.Host.GameSeats.ReadPresenceRide(selection) is { } ride &&
        ride.LocalAccountId == flow.AccountId && access.OwnsHostedOnlineCommand(selection, command, ride.OnlineCommand);

    private static bool HasCompletedHostedRide(Run run, AutomationFlow flow, CoopSelection selection) =>
        flow.CoopOwnedOnlineCommand is { } command && flow.ActionResults.TryGetValue(CoopMainOnlinePlan.Join, out var joined) &&
        joined.Ok && run.Access is CoopPresenceAccess access &&
        access.HasCompletedHostedRide(selection, access.CurrentOwnedHostedOnlineCommand(selection, command));

    internal static async Task<FlowActionResult> RunTaskAsync(AutomationFlow flow, FlowNode node, int sessionId,
        AppConfig cfg, Func<bool> allowed, bool scheduled)
    {
        bool first = node.Id == CoopMainOnlinePlan.Solo;
        var retry = first && flow.CoopSoloRetry?.RetryAt?.Date == DateTime.Today ? flow.CoopSoloRetry : null;
        if (first) flow.CoopSoloRetry = null;
        if (node.Id == CoopMainOnlinePlan.RunAfterHostedRideFailure) return Fail("炸车后任务由联机狗粮模块处理。");
        if (!CoopMainOnlineKey.TryFrom(flow, out var key) || TakeRun() is not { } run) return Fail("联机狗粮模块未运行。");
        try
        {
            if (!TryTarget(run, key, flow.AccountId, SoloGroup(flow), out var selection, out var account))
                return Fail("大号绑定已变更，请重新生成自动化。");
            string exe = BgiPathResolver.GetTaskPath(account.UserName);
            var lifetime = RemoteLink.DesktopPluginAccountLifetime;
            if (retry != null && (!scheduled || !retry.Current(flow))) return Fail("重排的账号或任务已变化，本次未启动。");
            FlowActionResult Rejected(string message)
            {
                if (first && scheduled && retry == null && allowed() && !run.Lifetime.IsCancellationRequested &&
                    !lifetime.IsCancellationRequested && ReferenceEquals(cfg, App.Config) && FlowAvailable(flow))
                    flow.CoopSoloRetry = CoopSoloRetryGuard.Rejected(flow, account, exe);
                return Fail(message);
            }
            if (!BgiSessionLaunch.TryExecutable(exe, out var fullExe) || !File.Exists(fullExe))
                return Rejected("目标账号找不到 BetterGI.exe。");
            if (App.IsCoopClient && sessionId <= 0) sessionId = SessionService.CurrentSessionId;
            string? DirectoryConflict(bool refresh = false) =>
                BgiPathResolver.FindTaskDirectoryConflict(cfg, account.Id, fullExe,
                    writableData: node.Id == CoopMainOnlinePlan.Solo, refresh: refresh, sessionId: sessionId);
            if (await BgiPathResolver.CheckInitialTaskDirectoryAsync(cfg, account, fullExe,
                node.Id == CoopMainOnlinePlan.Solo, sessionId).ConfigureAwait(false) is { } conflict)
                return Rejected(conflict);

            bool BindingCurrent() => allowed() && ReferenceEquals(Volatile.Read(ref _current), run) && ReferenceEquals(App.Config, cfg) &&
                TryTarget(run, key, flow.AccountId, SoloGroup(flow), out var matched, out var target) && matched == selection &&
                ReferenceEquals(target, account) && string.Equals(BgiPathResolver.GetTaskPath(account.UserName), exe, StringComparison.OrdinalIgnoreCase);
            if (!BindingCurrent()) return Fail("大号会话或任务授权已变化。");
            if (node.Id == CoopMainOnlinePlan.Solo && run.Access is CoopPresenceAccess presence && presence.ScheduledSessionRules is { } rules)
            {
                var confirmed = await rules.PrepareScheduledSessionAsync(account.Id, selection.Seat, BindingCurrent,
                    run.Lifetime.Token).ConfigureAwait(false);
                if (confirmed is not { } current) return Rejected("未确认目标 Windows 会话已登录，未启动狗粮排程。");
                sessionId = current;
            }
            string name = CoopMainOnlinePlan.TaskName(node);
            bool dragon = node.Type == FlowNodeType.ActStartOneDragon;
            if (!BgiEditorRuntime.SafeName(name) || !BgiDataCenter.ListConfigs(account.UserName,
                dragon ? "OneDragon" : "ScriptGroup").Contains(name, StringComparer.Ordinal))
                return Rejected("目标账号的配置组或一条龙已变更。");
            var owns = FlowRunner.BindLocalSession(flow.AccountId, sessionId, cfg, BindingCurrent, out string ownerSid);
            if (owns == null || !owns()) return Rejected("无法确认大号 Windows 会话。");

            var gate = CoopRideLaunch.InstallationGate(fullExe);
            var ct = run.Lifetime.Token;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!owns()) return Rejected("大号 Windows 会话已变更。");
                if (DirectoryConflict(refresh: true) is { } changed) return Rejected(changed);
                bool solo = node.Id == CoopMainOnlinePlan.Solo;
                if (solo)
                {
                    if (!CoopRideLaunch.TryReadSoloGroup(fullExe, SoloGroup(flow), out _, out _, out _))
                        return Rejected("无法核实单人批发配置组。");
                    if (!await EndPreviousWaitAsync(run, flow, selection, owns).ConfigureAwait(false))
                        return Rejected("大号仍在线或有当前联机任务，暂未启动单人批发。");
                }
                var dispatch = new CoopTaskDispatch(() => owns() && DirectoryConflict() == null
                    ? CheckPhase(run, flow, node, selection) : CoopTaskPermission.Denied);
                if (retry != null && (lifetime.IsCancellationRequested || !retry.Current(flow))) return Fail("重排的账号或任务已变化，本次未启动。");
                if (!dispatch.MayLaunch()) return dispatch.Refused("无法确认大号 Windows 会话或当前路线。");
                bool needsCompletion = node.Id is CoopMainOnlinePlan.Solo or CoopMainOnlinePlan.BeforeJoin;
                bool afterRide = node.Id == CoopMainOnlinePlan.RunAfterHostedRide;
                var requestedUtc = DateTime.UtcNow;
                var baseline = needsCompletion || afterRide ? BgiDataCenter.ReadTaskLogBaseline(fullExe, DateTime.Now) : default;
                string args = (dragon ? "--startOneDragon " : "--startGroups ") + BgiTaskArguments.QuoteName(name);
                var launched = await SystemLauncher.LaunchRoleBgiAsync(sessionId, ownerSid, fullExe, args,
                    Path.GetDirectoryName(fullExe)!, closeGame: false, waitSeconds: 0, dispatch.MayLaunch, ct,
                    prepareAfterStop: solo ? current => DirectoryConflict(refresh: true) == null &&
                        CoopRideLaunch.TryApplySoloGroup(fullExe, SoloGroup(flow), sessionId, current) : null)
                    .ConfigureAwait(false);
                // Window readiness alone must not consume the after-ride execution receipt.
                if (afterRide && (!launched.Ok || launched.BgiForegroundConfirmed != true) && launched.Pid > 0)
                {
                    if (!owns()) return new() { OutcomeUnknown = true, Message = "后续任务所属会话已变化。" };
                    using var child = Process.GetProcessById(launched.Pid);
                    var owner = BrokerSecurity.InspectProcess(child.Id);
                    var start = child.StartTime.ToUniversalTime();
                    if (owner.SessionId == sessionId && owner.Sid == ownerSid && start >= requestedUtc &&
                        string.Equals(child.MainModule?.FileName, fullExe, StringComparison.OrdinalIgnoreCase))
                    {
                        var binding = new FlowBgiRunReceipt(fullExe, name, dragon, child.Id, start, baseline.Day,
                            baseline.Offset, baseline.Identity, baseline.Fingerprint);
                        if (BgiDataCenter.HasVerifiedExecution(binding) && owns())
                            return new() { Ok = true, ReceiptVerifiedExecuted = true, BgiRun = binding,
                                Message = "已从本次 BetterGI 进程核实后续任务启动。" };
                        return new() { OutcomeUnknown = true, BgiRun = binding, Message = "等待本次 BetterGI 任务启动记录。" };
                    }
                    return new() { OutcomeUnknown = true, Message = "未确认本次 BetterGI 后续任务的进程身份。" };
                }
                if (!launched.Ok)
                    return dispatch.Refused(launched.Message, launched.Pid, launched.DispatchRoute == "角色代理",
                        !ct.IsCancellationRequested && owns());
                if (!needsCompletion) return new()
                {
                    Ok = true, Message = launched.Message,
                    ReceiptVerifiedExecuted = node.Id == CoopMainOnlinePlan.RunAfterHostedRide
                };
                using var process = Process.GetProcessById(launched.Pid);
                var identity = BrokerSecurity.InspectProcess(process.Id);
                if (identity.SessionId != sessionId || identity.Sid != ownerSid ||
                    !string.Equals(process.MainModule?.FileName, fullExe, StringComparison.OrdinalIgnoreCase))
                    return new() { OutcomeUnknown = true, Message = "未确认本次 BetterGI 启动的进程身份。" };
                return new()
                {
                    Ok = true, Message = launched.Message,
                    BgiRun = new(fullExe, name, dragon, launched.Pid, process.StartTime.ToUniversalTime(),
                        baseline.Day, baseline.Offset, baseline.Identity, baseline.Fingerprint)
                    { CompletionGroup = solo && dragon ? SoloGroup(flow) : null },
                };
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            ApplicationLog.Write("app", $"feature=coop_main_online session={sessionId} phase=task result=unconfirmed error={ex.GetType().Name}");
            return new() { OutcomeUnknown = true, Message = "BetterGI 任务投送结果待确认。" };
        }
        finally { Release(run); }
    }

    private static async Task<bool> EndPreviousWaitAsync(Run run, AutomationFlow flow, CoopSelection selection, Func<bool> allowed)
    {
        if (run.Access is not CoopPresenceAccess access || access.ReadRoleStatus(selection) is not { } status) return false;
        if (status.RideIsCurrent || access.HasHostedAssignment(selection)) return false;
        if (status.Online.Online == CoopWriteOutcome.Rejected) return true;
        if (flow.CoopOwnedOnlineCommand is not { } original) return false;
        Guid command = access.CurrentOwnedHostedOnlineCommand(selection, original);
        if (command == Guid.Empty) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var host = access.Host;
        selection = access.CurrentLeaseRole(selection);
        var exact = host.ReadOnline(selection, command);
        if (exact is CoopWriteOutcome.Unknown or CoopWriteOutcome.Pending)
            exact = await host.ReconcileOnlineAsync(selection, command, allowed, timeout.Token).ConfigureAwait(false);
        if (exact == CoopWriteOutcome.Rejected) return host.Read(selection).Online == CoopWriteOutcome.Rejected;
        return exact == CoopWriteOutcome.Confirmed && !access.HasHostedAssignment(selection) &&
            await access.OfflineAsync(selection, timeout.Token, () => allowed() && !access.HasHostedAssignment(selection), expectedOnlineCommand: command,
                offlineCommand: CommandId($"{command:N}/next-batch"), onlyIdle: true).ConfigureAwait(false);
    }

    private static CoopTaskPermission CheckPhase(Run run, AutomationFlow flow, FlowNode node, CoopSelection selection)
    {
        if (run.Access is not CoopPresenceAccess access || access.ReadRoleStatus(selection) is not { } status)
            return CoopTaskPermission.Denied;
        if (node.Id == CoopMainOnlinePlan.Waiting && (status.RideIsCurrent || access.HasHostedAssignment(selection) ||
            HasCompletedHostedRide(run, flow, selection) ||
            HasOwnedHostedRide(flow, selection, access) ||
            (flow.ActionResults.TryGetValue(CoopMainOnlinePlan.Solo, out var dispatched) &&
             dispatched.BgiRun?.RideObservedWhileWaiting == true)))
            return CoopTaskPermission.RideTakesPriority;
        if (status.RideIsCurrent || access.HasHostedAssignment(selection)) return CoopTaskPermission.Denied;
        bool allowed = node.Id switch
        {
            CoopMainOnlinePlan.Solo => status.Online.Online == CoopWriteOutcome.Rejected,
            CoopMainOnlinePlan.BeforeJoin => Route(flow, DateTime.Now) == DogfoodEndingRoute.EndingA,
            CoopMainOnlinePlan.RunB => Route(flow, DateTime.Now) == DogfoodEndingRoute.EndingB,
            CoopMainOnlinePlan.RunAfterHostedRide => HasCompletedHostedRide(run, flow, selection),
            CoopMainOnlinePlan.Waiting => Route(flow, DateTime.Now) == DogfoodEndingRoute.EndingA &&
                status.Online.Online == CoopWriteOutcome.Confirmed &&
                flow.ActionResults.TryGetValue(CoopMainOnlinePlan.Join, out var joined) && joined.Ok,
            _ => false,
        };
        return allowed ? CoopTaskPermission.Allowed : CoopTaskPermission.Denied;
    }

    internal static async Task<FlowActionResult> JoinAsync(AutomationFlow flow, FlowNode node, string accountId,
        Func<bool> allowed, bool reconcileOnly = false, bool manual = false)
    {
        if (TakeRun() is not { } run) return Fail("联机狗粮模块未运行。");
        try
        {
            if (run.Access is not CoopPresenceAccess access || !TryAccount(accountId, out _)) return Fail("找不到本机角色账号。");
            await run.Access.EnsureFreshAsync(run.Lifetime.Token).ConfigureAwait(false);
            bool generated = CoopMainOnlineKey.TryFrom(flow, out var key);
            bool alternatePlan = CoopAlternateOnlinePlan.IsGenerated(flow) && node.Id == CoopAlternateOnlinePlan.Join;
            CoopSelection selection;
            if (generated)
            {
                if (node.Id != CoopMainOnlinePlan.Join || !TryTarget(run, key, accountId, SoloGroup(flow), out selection, out _))
                    return Fail("当前大号角色绑定已变更。");
            }
            else
            {
                var matches = access.AuthorizedSeats().Where(item => access.ReadRoleSettings(item.Selection) is { } settings &&
                    settings.LocalAccountId == accountId && (alternatePlan
                    ? item.Selection.Role == LocalRole.Alternate &&
                        CoopAlternateOnlinePlan.Id(item.Selection) == flow.Id
                    : CoopMainOnlineKey.MatchesRole(node, item.Selection, settings.Main))).Take(2).ToArray();
                if (matches.Length != 1) return Fail("请选择唯一绑定在该 Windows 账号下的联机狗粮角色。");
                selection = matches[0].Selection;
            }

            bool Current() => allowed() && ReferenceEquals(Volatile.Read(ref _current), run) && access.IsAuthorized(selection) &&
                access.ReadRoleSettings(selection) is { } role && role.LocalAccountId == accountId &&
                (!generated || TryTarget(run, key, accountId, SoloGroup(flow), out var matched, out _) && matched == selection) &&
                (selection.Role != LocalRole.Main || (generated ? Route(flow, DateTime.Now) : TodayRoute(accountId)) == DogfoodEndingRoute.EndingA);
            if (!Current()) return Fail("大号仅在今日 A 线确认后才能上线。");
            if (!flow.RunningActions.TryGetValue(node.Id, out var attempted)) return Fail("缺少上线执行检查点。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var host = access.Host;
            var commandId = StableCommand(flow, node, attempted.At);
            var leaseRole = access.CurrentLeaseRole(selection);
            if (reconcileOnly && generated && flow.CoopOwnedOnlineCommand == commandId && Current() &&
                (host.GameSeats.ReadSettledHostedRide(leaseRole, commandId) is { } settled && settled.LocalAccountId == accountId ||
                    access.CurrentOwnedHostedOnlineCommand(selection, commandId) is var latest && latest != Guid.Empty && latest != commandId))
                return ConfirmedOnline();
            var status = host.Read(leaseRole);
            bool DirectScheduleOwnsJoin() => alternatePlan && !manual && access.OwnsAlternateSchedule(selection);
            if (DirectScheduleOwnsJoin())
            {
                if (status.Online == CoopWriteOutcome.Confirmed)
                    return ConfirmedOnline();
                if (access.ReadAlternateSchedule(selection)?.ScheduledDay(DateTime.Now) != null)
                    return new() { Message = "等待小号排程确认上线。", OutcomeUnknown = true };
                return Fail("小号排程已接管此定时上线。");
            }
            var result = reconcileOnly ? host.ReadOnline(leaseRole, commandId) : status.AccessRefusal ?? status.Online;
            if (result is CoopWriteOutcome.Unknown or CoopWriteOutcome.Pending)
                result = reconcileOnly
                    ? await host.ReconcileOnlineAsync(leaseRole, commandId, Current, timeout.Token).ConfigureAwait(false)
                    : await host.ReconcileOnlineAsync(leaseRole, Current, timeout.Token).ConfigureAwait(false);
            if (!reconcileOnly && result == CoopWriteOutcome.Rejected && Current())
            {
                bool MaySetOnline() => Current() && !DirectScheduleOwnsJoin();
                if (!MaySetOnline()) return Fail("当前时间不在小号上线计划内。");
                if (generated && flow.CoopOwnedOnlineCommand != commandId)
                {
                    var previous = flow.CoopOwnedOnlineCommand;
                    flow.CoopOwnedOnlineCommand = commandId;
                    try { await ConfigStore.SaveConfirmedAsync(App.Config).ConfigureAwait(false); }
                    catch
                    {
                        flow.CoopOwnedOnlineCommand = previous;
                        throw;
                    }
                }
                result = await access.JoinScheduledOnlineAsync(selection, commandId, MaySetOnline, timeout.Token).ConfigureAwait(false);
            }
            if (!Current() || timeout.IsCancellationRequested) result = CoopWriteOutcome.Unknown;
            ApplicationLog.Write("app", $"feature=coop_main_online phase=join result={result.ToString().ToLowerInvariant()}");
            if (result == CoopWriteOutcome.Confirmed) return ConfirmedOnline();
            return new() { Message = access.RoleKeyProblem(selection) ?? "联机大厅尚未确认上线。", OutcomeUnknown = result is CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown };
        }
        catch (OperationCanceledException)
        {
            return new() { OutcomeUnknown = true, Message = "联机大厅回执待确认。" };
        }
        finally { Release(run); }
    }

    internal static async Task<FlowActionResult> OfflineWaitingAsync(AutomationFlow flow, FlowNode node,
        string accountId, Func<bool> allowed)
    {
        if (TakeRun() is not { } run) return Fail("联机狗粮模块未运行。");
        try
        {
            if (run.Access is not CoopPresenceAccess access || !TryAccount(accountId, out var account))
                return Fail("找不到目标会话的本机账号。");
            bool Matches(CoopSelection seat) => access.ReadRoleSettings(seat) is { } role &&
                role.LocalAccountId == accountId && CoopMainOnlineKey.MatchesRole(node, seat, role.Main);
            var matches = access.ConfiguredSeats().Where(item => Matches(item.Selection)).Take(2).ToArray();
            if (matches.Length == 0) return Fail("目标会话未绑定所选角色，请检查会话和候车角色。");
            if (matches.Length != 1 || !access.HasUniqueSessionBinding(matches[0].Selection))
                return Fail("目标会话绑定了多个角色，请先在联机狗粮里保留唯一绑定。");
            if (!flow.RunningActions.TryGetValue(node.Id, out var attempted)) return Fail("缺少下线执行检查点。");
            var selection = matches[0].Selection;
            string label = $"{account.UserName} · {(selection.Role == LocalRole.Main ? "大号" : "小号")}";
            bool Current() => allowed() && ReferenceEquals(Volatile.Read(ref _current), run) &&
                access.IsAuthorized(selection) && access.HasUniqueSessionBinding(selection) && Matches(selection);
            if (!Current() || access.ReadRoleStatus(selection) is not { } status)
                return Fail("目标会话绑定或联机权限已变化。");
            if (status.RideIsCurrent || access.HasHostedAssignment(selection))
                return Fail($"{label} 已发车或正在占位，未下线。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            bool offline = await access.OfflineWaitingAsync(selection, StableCommand(flow, node, attempted.At),
                Current, timeout.Token).ConfigureAwait(false);
            return new() { Ok = offline, Message = offline ? $"{label} 已退出候车。" : $"{label} 尚未确认退出候车。" };
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or System.Net.Http.HttpRequestException)
        {
            return Fail("联机大厅尚未确认退出候车。");
        }
        finally { Release(run); }
    }

    private static FlowActionResult ConfirmedOnline() =>
        new() { Ok = true, Message = "联机大厅已确认上线。", ReceiptVerifiedExecuted = true };

    private static DogfoodEndingRoute TodayRoute(string accountId)
    {
        var status = AccountStateCenter.Get(accountId);
        return status is { DogfoodValid: true } && status.DogfoodDate ==
            DogfoodRecordReader.CurrentBusinessDay().ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)
            ? status.DogfoodRoute : DogfoodEndingRoute.Unknown;
    }

    internal static Guid StableCommand(AutomationFlow flow, FlowNode node, DateTime attempted)
        => CommandId($"{flow.Id}/{node.Id}/{attempted.Ticks}");

    private static Guid CommandId(string source)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes(source)).AsSpan(0, 16));

    internal static async Task ReconcileJoinsAsync(AutomationFlow flow, AppConfig cfg,
        Func<FlowNode, string> account, Func<FlowNode, bool> allowed, DateTime now)
    {
        if (Available && IsGenerated(flow) && flow.FindNode(CoopMainOnlinePlan.RunAfterHostedRide) is { } after &&
            flow.RunningActions.TryGetValue(after.Id, out var attempt) && attempt.IsUnconfirmed &&
            attempt.BgiRun is { } binding && allowed(after) && account(after) == flow.AccountId &&
            TryAccount(flow.AccountId, out var local) &&
            string.Equals(BgiPathResolver.GetTaskPath(local.UserName), binding.Exe, StringComparison.OrdinalIgnoreCase) &&
            binding.OneDragon == (after.Type == FlowNodeType.ActStartOneDragon) &&
            binding.TaskName == CoopMainOnlinePlan.TaskName(after) &&
            BgiDataCenter.HasVerifiedExecution(binding) && allowed(after))
        {
            flow.RunningActions.Remove(after.Id);
            flow.ActionResults[after.Id] = new() { At = attempt.At, Ok = true, ReceiptVerifiedExecuted = true,
                BgiRun = binding, Message = "已核实本次后续任务启动，不重复投送。" };
            try { await ConfigStore.SaveConfirmedAsync(cfg).ConfigureAwait(false); }
            catch
            {
                flow.ActionResults.Remove(after.Id);
                flow.RunningActions[after.Id] = attempt;
                throw;
            }
        }
        var nodes = flow.Nodes.Where(node => node.Type == FlowNodeType.ActCoopWaitRoomJoin &&
            flow.RunningActions.TryGetValue(node.Id, out var pending) && pending.IsUnconfirmed).ToArray();
        if (nodes.Length == 0 || !Available) return;
        var throttle = NextReceiptRead.GetOrCreateValue(flow);
        foreach (var node in nodes)
        {
            if (!allowed(node) || throttle.TryGetValue(node.Id, out var next) && next > now && next <= now.AddSeconds(15)) continue;
            throttle[node.Id] = now.AddSeconds(15);
            var pending = flow.RunningActions[node.Id];
            var result = await JoinAsync(flow, node, account(node), () => allowed(node), reconcileOnly: true).ConfigureAwait(false);
            if (result.IsUnconfirmed) continue;
            result.At = pending.At;
            flow.ActionResults[node.Id] = result;
            flow.RunningActions.Remove(node.Id);
            try { await ConfigStore.SaveConfirmedAsync(cfg).ConfigureAwait(false); }
            catch
            {
                flow.ActionResults.Remove(node.Id);
                flow.RunningActions[node.Id] = pending;
                throw;
            }
        }
    }

    private static Run? TakeRun()
    {
        lock (Gate)
        {
            var run = _current;
            if (run == null) return null;
            run.Pending++;
            return run;
        }
    }

    private static void Release(Run run)
    {
        lock (Gate)
            if (--run.Pending == 0 && !ReferenceEquals(_current, run)) run.Stopped.TrySetResult();
    }

    private static FlowActionResult Fail(string message) => new() { Message = message };
}
