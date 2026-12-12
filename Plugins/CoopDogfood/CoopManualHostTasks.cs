using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SoulLink.CoopDogfood.Native;
using SoulLink.Relay;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopManualHostTasks
{
    private sealed record RideRecovery(Guid Ride, Guid Execution, Guid OnlineCommand, Guid RejoinCommand, bool Finished)
    {
        internal bool Matches(CoopPresenceRide ride) => Ride == ride.Ride && Execution == ride.Execution && OnlineCommand == ride.OnlineCommand;
    }

    private sealed record SeatPlan(CoopMainOnlineAction? Action, Guid Ride, bool Claimed)
    {
        public CoopMainOnlineAction? FailureAction { get; init; }
        public DateTimeOffset? FailureEnabledAt { get; init; }
        public bool FailureArmed { get; init; }
        public Guid ClaimedFailedCommand { get; init; }
        public RideRecovery? Recovery { get; init; }
    }
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SeatPlan> _plans;
    private readonly string _path;

    internal CoopManualHostTasks(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "coop-wait-room", "manual-host-tasks.json");
        try
        {
            using var file = File.OpenRead(_path);
            _plans = JsonSerializer.Deserialize<Dictionary<string, SeatPlan>>(file) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (ex is not (FileNotFoundException or DirectoryNotFoundException))
                ApplicationLog.Write("app", $"feature=coop_manual_host_task phase=read error={ex.GetType().Name}");
            _plans = [];
        }
    }

    internal CoopMainOnlineAction? Override(CoopMainOnlineKey key, string accountId)
    {
        lock (_gate) return _plans.GetValueOrDefault(PlanId(key, accountId))?.Action;
    }

    internal CoopMainOnlineAction FailureAction(CoopMainOnlineKey key, string accountId)
    {
        lock (_gate) return _plans.GetValueOrDefault(PlanId(key, accountId))?.FailureAction ?? CoopMainOnlineAction.None;
    }

    internal void Save(CoopMainOnlineKey key, string accountId, CoopMainOnlineAction? action, CoopMainOnlineAction failureAction)
    {
        var id = PlanId(key, accountId);
        if (failureAction.Kind == CoopMainOnlineActionKind.None) failureAction = CoopMainOnlineAction.None;
        lock (_gate)
        {
            var current = _plans.GetValueOrDefault(id) ?? new SeatPlan(null, Guid.Empty, false);
            if (current.Action == action && (current.FailureAction ?? CoopMainOnlineAction.None) == failureAction) return;
            Write(id, current with
            {
                Action = action,
                FailureAction = failureAction,
                FailureEnabledAt = failureAction.Kind == CoopMainOnlineActionKind.None ? null :
                    current.FailureEnabledAt ?? DateTimeOffset.UtcNow,
                FailureArmed = failureAction.Kind != CoopMainOnlineActionKind.None && current.FailureArmed,
            });
        }
    }

    private static string PlanId(CoopMainOnlineKey key, string accountId) => key.FlowId + "/" + accountId;

    private void Write(string id, SeatPlan plan)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var updated = new Dictionary<string, SeatPlan>(_plans) { [id] = plan };
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, updated);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            _plans[id] = plan;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private CoopMainOnlineAction ActionFor(CoopMainOnlineKey key, string accountId) =>
        Override(key, accountId) ?? (CoopMainOnlineRuntime.FindFlow(key) is { } flow && flow.AccountId == accountId
            ? CoopMainOnlinePlan.ReadSettings(flow).AfterHostedRide : CoopMainOnlineAction.None);

    private static SoulLink.Models.AutomationFlow? DailyOwner(CoopPresenceAccess access, CoopMainOnlineKey key,
        CoopSelection selection, string accountId, Guid command) =>
        CoopMainOnlineRuntime.FindFlow(key) is { CoopOwnedOnlineCommand: { } original } flow &&
        flow.AccountId == accountId && access.OwnsHostedOnlineCommand(selection, original, command) ? flow : null;

    private void Arm(string id, Guid ride, bool failureEnabled)
    {
        lock (_gate)
        {
            var current = _plans.GetValueOrDefault(id) ?? new SeatPlan(null, Guid.Empty, false);
            if (current.Ride != ride)
                Write(id, current with { Ride = ride, Claimed = false, ClaimedFailedCommand = Guid.Empty, FailureArmed = failureEnabled });
            else if (failureEnabled && !current.FailureArmed && !current.Claimed)
                Write(id, current with { FailureArmed = true });
        }
    }

    private bool Pending(string id, Guid ride)
    {
        lock (_gate) return _plans.GetValueOrDefault(id) is { Claimed: false } plan && plan.Ride == ride;
    }

    private bool TryClaim(string id, Guid ride, Guid failedCommand)
    {
        lock (_gate)
        {
            if (_plans.GetValueOrDefault(id) is not { Claimed: false } plan || plan.Ride != ride) return false;
            Write(id, plan with { Claimed = true, ClaimedFailedCommand = failedCommand });
            return true;
        }
    }

    private bool WatchesFailure(string id, CoopPresenceRide ride)
    {
        lock (_gate)
            return _plans.GetValueOrDefault(id) is { FailureAction: { IsValid: true } action } plan &&
                action.Kind != CoopMainOnlineActionKind.None &&
                (plan.Ride != ride.Ride || !plan.Claimed) &&
                (plan.Ride == ride.Ride && plan.FailureArmed || plan.FailureEnabledAt <= ride.StartedAt);
    }

    private RideRecovery? ReadRecovery(string id, CoopPresenceRide ride)
    {
        lock (_gate)
            return _plans.GetValueOrDefault(id)?.Recovery is { } recovery && recovery.Matches(ride) ? recovery : null;
    }

    private RideRecovery BeginRecovery(string id, CoopPresenceRide ride)
    {
        lock (_gate)
        {
            var plan = _plans.GetValueOrDefault(id) ?? new SeatPlan(null, Guid.Empty, false);
            if (plan.Recovery is { } prior && prior.Matches(ride)) return prior;
            var recovery = new RideRecovery(ride.Ride, ride.Execution, ride.OnlineCommand, Guid.NewGuid(), false);
            Write(id, plan with { Recovery = recovery });
            return recovery;
        }
    }

    private bool FinishRecovery(string id, RideRecovery recovery)
    {
        lock (_gate)
        {
            if (_plans.GetValueOrDefault(id) is not { } plan || plan.Recovery != recovery || recovery.Finished) return false;
            Write(id, plan with { Recovery = recovery with { Finished = true } });
            return true;
        }
    }

    internal bool HoldRoleWindowAfterRide(CoopPresenceAccess access, CoopSelection selection, CoopPresenceRide ride)
    {
        if (!CoopMainOnlineKey.TryFrom(selection, out var key) || !access.HasUniqueSessionBinding(selection) ||
            access.ReadRoleSettings(selection)?.LocalAccountId != ride.LocalAccountId) return false;
        string id = PlanId(key, ride.LocalAccountId);
        return ReadRecovery(id, ride) != null ||
            access.Host.GameSeats.ReadSettledHostedRide(selection, ride.OnlineCommand)?.Ride == ride.Ride &&
            access.ReadHostedRideSettlement(selection, ride.LocalAccountId, ride.OnlineCommand, refresh: true) != CoopHostedRideFailure.None;
    }

    internal async Task CheckAsync(CoopPresenceAccess access, CancellationToken ct)
    {
        if (!CoopMainOnlineRuntime.Available || App.IsCoopClient && !App.CoopClientAuthorized) return;
        foreach (var seat in access.AuthorizedSeats())
        {
            ct.ThrowIfCancellationRequested();
            var selection = seat.Selection;
            if (!CoopMainOnlineKey.TryFrom(selection, out var key) ||
                access.ReadRoleStatus(selection) is not { Settings.Main: true, Ride: { } ride } status ||
                status.Settings.LocalAccountId != ride.LocalAccountId || !access.HasUniqueSessionBinding(selection)) continue;
            string accountId = ride.LocalAccountId;
            string id = PlanId(key, accountId);
            try
            {
                var action = ActionFor(key, accountId);
                var daily = DailyOwner(access, key, selection, accountId, ride.OnlineCommand);
                bool successEnabled = ride.DispatchedAt.HasValue && action.IsValid && action.Kind != CoopMainOnlineActionKind.None;
                if (status.RideIsCurrent)
                {
                    var failure = FailureAction(key, accountId);
                    bool failureEnabled = failure.IsValid && failure.Kind != CoopMainOnlineActionKind.None;
                    if (daily == null && (successEnabled || failureEnabled)) Arm(id, ride.Ride, failureEnabled);
                    continue;
                }
                bool Current() => !ct.IsCancellationRequested && CoopMainOnlineRuntime.Available &&
                    (!App.IsCoopClient || App.CoopClientAuthorized) && access.IsAuthorized(selection) &&
                    access.HasUniqueSessionBinding(selection) && access.ReadRoleSettings(selection)?.LocalAccountId == accountId;
                bool CompletionEligible() => Current() && access.HasCompletedHostedRide(selection, ride.CompletedOnlineCommand) &&
                    DailyOwner(access, key, selection, accountId, ride.CompletedOnlineCommand) == null && ActionFor(key, accountId) == action;
                if (successEnabled && Pending(id, ride.Ride) && CompletionEligible())
                {
                    await LaunchAsync(selection, ride, action, "已确认联机完成并下线", () => TryClaim(id, ride.Ride, Guid.Empty),
                        CompletionEligible, ct).ConfigureAwait(false);
                    continue;
                }
                await CheckRecoveryAsync(access, key, selection, ride, id, Current, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or System.ComponentModel.Win32Exception or System.Net.Http.HttpRequestException or JsonException or
                System.Security.Cryptography.CryptographicException)
            {
                CoopModuleActivity.Write(accountId, selection.Seat, "大号联机后续任务", "失败",
                    $"车次标识 {ride.Ride:N} · {ex.GetType().Name}");
            }
        }
    }

    private async Task CheckRecoveryAsync(CoopPresenceAccess access, CoopMainOnlineKey key, CoopSelection selection,
        CoopPresenceRide ride, string id, Func<bool> current, CancellationToken ct)
    {
        if (ride.OnlineCommand == Guid.Empty || ride.CompletedOnlineCommand == ride.OnlineCommand) return;
        var daily = DailyOwner(access, key, selection, ride.LocalAccountId, ride.OnlineCommand);
        bool Current() => current() && ReferenceEquals(daily, DailyOwner(access, key, selection, ride.LocalAccountId, ride.OnlineCommand)) &&
            (daily == null || CoopMainOnlineRuntime.IsCurrentDailyHostedRun(daily));
        if (!Current()) return;
        var recovery = ReadRecovery(id, ride);
        if (recovery is { Finished: true }) return;
        if (recovery == null)
        {
            if (access.ReadHostedRideSettlement(selection, ride.LocalAccountId, ride.OnlineCommand, refresh: true) is not
                (CoopHostedRideFailure.Failed or CoopHostedRideFailure.Frozen)) return;
            recovery = BeginRecovery(id, ride);
        }

        var (state, until) = await access.RecoverHostedRideAsync(selection, ride, recovery.RejoinCommand, Current, ct).ConfigureAwait(false);
        if (state == CoopHostedRideRecovery.Pending || !Current()) return;
        if (state is CoopHostedRideRecovery.Stopped or CoopHostedRideRecovery.Assigned)
        {
            FinishRecovery(id, recovery);
            return;
        }
        CoopMainOnlineAction SelectedAction()
        {
            if (daily != null)
                return daily.RunningActions.ContainsKey(CoopMainOnlinePlan.RunAfterHostedRideFailure) ||
                    daily.ActionResults.ContainsKey(CoopMainOnlinePlan.RunAfterHostedRideFailure)
                    ? CoopMainOnlineAction.None : CoopMainOnlinePlan.ReadSettings(daily).OnHostedRideFailure;
            return WatchesFailure(id, ride) ? FailureAction(key, ride.LocalAccountId) : CoopMainOnlineAction.None;
        }
        var action = SelectedAction();
        if (!action.IsValid || action.Kind == CoopMainOnlineActionKind.None)
        {
            FinishRecovery(id, recovery);
            return;
        }
        if (state == CoopHostedRideRecovery.Waiting &&
            !await access.ConfirmHostedRideWaitingAsync(selection, ride, recovery.RejoinCommand, ct).ConfigureAwait(false)) return;
        bool Eligible() => Current() && SelectedAction() == action &&
            access.ReadHostedRideRecovery(selection, ride, recovery.RejoinCommand, until).State == state;
        string phase = state == CoopHostedRideRecovery.Frozen ? "已确认本车冻结，离线运行" : "已确认补上线，等待发车";
        await LaunchAsync(selection, ride, action, phase, () => FinishRecovery(id, recovery), Eligible, ct, recovery: true)
            .ConfigureAwait(false);
    }

    private static async Task LaunchAsync(CoopSelection selection, CoopPresenceRide ride, CoopMainOnlineAction action, string phase,
        Func<bool> claim, Func<bool> eligible, CancellationToken ct, bool recovery = false)
    {
        int? sessionId = null;
        void Log(string result, string reason) => CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat,
            "大号联机后续任务", result, $"车次标识 {ride.Ride:N} · {reason}", sessionId);
        void Skip(string reason)
        {
            if (eligible() && claim()) Log("跳过", reason);
        }
        var config = App.Config;
        var account = CoopRideLaunch.LocalAccounts().SingleOrDefault(candidate => candidate.Id == ride.LocalAccountId);
        if (account == null)
        {
            Skip("当前角色未绑定本机 Windows 会话。");
            return;
        }
        string exe = BgiPathResolver.GetPath(account.UserName);
        if (!BgiSessionLaunch.TryExecutable(exe, out var fullExe) || !File.Exists(fullExe) ||
            BgiPathResolver.HasSharedBoundDirectory(account.UserName, fullExe))
        {
            Skip("找不到本会话专用的 BetterGI。");
            return;
        }
        var session = SessionService.Find(await SessionService.QueryAsync().ConfigureAwait(false), account.UserName);
        if (session == null || App.IsCoopClient && session.Id != SessionService.CurrentSessionId)
        {
            Skip("无法确认目标 Windows 登录会话。");
            return;
        }
        sessionId = session.Id;
        bool Current() => eligible() && ReferenceEquals(App.Config, config) &&
            string.Equals(BgiPathResolver.GetPath(account.UserName), exe, StringComparison.OrdinalIgnoreCase);
        var owns = FlowRunner.BindLocalSession(account.Id, session.Id, config, Current, out string ownerSid);
        var gate = CoopRideLaunch.InstallationGate(fullExe);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (owns == null || !owns()) { Skip("无法核实目标会话的 Windows 用户或当前控制权。"); return; }
            bool dragon = action.Kind == CoopMainOnlineActionKind.OneDragon;
            if (!BgiDataCenter.ListConfigs(account.UserName, dragon ? "OneDragon" : "ScriptGroup").Contains(action.Name, StringComparer.Ordinal))
            {
                Skip("该会话已找不到选定的配置组或一条龙。");
                return;
            }
            bool MatchesProcess(SafeProcessHandle process, int pid) => BrokerSecurity.InspectProcess(pid) is var identity &&
                identity.Sid == ownerSid && identity.SessionId == session.Id &&
                string.Equals(BgiProcessProbe.ReadImage(process), fullExe, StringComparison.OrdinalIgnoreCase) &&
                BgiProcessProbe.MatchesLiveSession(process, pid, session.Id, 0);
            int previousPid = recovery ? BgiTaskPreparer.FindBgiPid(session.Id, fullExe) : 0;
            if (previousPid > 0)
            {
                using var previous = BgiProcessProbe.TryOpenLive(previousPid);
                if (previous == null || !MatchesProcess(previous, previousPid)) return;
            }
            if (!owns() || !claim()) return;
            Log(phase, $"请求启动「{action.Name}」");
            string args = (dragon ? "--startOneDragon " : "--startGroups ") + BgiTaskArguments.QuoteName(action.Name);
            var launched = await SystemLauncher.LaunchRoleBgiAsync(session.Id, ownerSid, fullExe, args,
                Path.GetDirectoryName(fullExe)!, closeGame: false, waitSeconds: 0, owns, ct,
                prepareAfterStop: recovery ? authorized => authorized() && !BgiTaskPreparer.HasRunningProcess(session.Id, fullExe) : null)
                .ConfigureAwait(false);
            if (!owns()) return;
            using var process = recovery && launched.Pid > 0 ? BgiProcessProbe.TryOpenLive(launched.Pid) : null;
            bool verified = launched.Ok && (!recovery || process != null && MatchesProcess(process, launched.Pid));
            Log(verified ? "已启动 BetterGI" : "未确认启动 BetterGI", launched.Message);
        }
        finally { gate.Release(); }
    }
}
