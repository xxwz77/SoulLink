using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Relay;
using SoulLink.Services;
using SoulLink.Views;
#if COOP_DOGFOOD_MODULE
using SoulLink.Services.CoopDispatch;
#endif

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
        public HostedDispatch? Dispatch { get; init; }
    }

    private sealed record HostedDispatch(CoopSelection Selection, Guid Ride, Guid Execution, Guid Lease, Guid OnlineCommand,
        string LocalAccountId, string HostUid, DateTimeOffset DispatchedAt, Guid DailyCommand,
        int SessionId, string OwnerSid, long LogonTime, FlowBgiRunReceipt Receipt)
    {
        public DateTimeOffset? RetryRequestedAt { get; init; }
        internal DateTimeOffset AttemptAt => RetryRequestedAt ?? DispatchedAt;
        internal bool Matches(CoopSelection selection, CoopPresenceRide ride) => Selection == selection &&
            Ride == ride.Ride && Execution == ride.Execution && Lease == ride.Lease && OnlineCommand == ride.OnlineCommand &&
            LocalAccountId == ride.LocalAccountId && HostUid == ride.HostUid && DispatchedAt == ride.DispatchedAt &&
            Receipt.TaskName == ride.GroupName;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SeatPlan> _plans;
    private readonly Dictionary<Guid, (CoopSelection Selection, CoopPresenceRide Ride, LocalGroup State)> _observed = [];
    private readonly Dictionary<Guid, (Guid Execution, FlowActionResult Action)> _dailyHandoffs = [];
    private readonly string _path;
    private readonly Func<string, int, string, long, FlowBgiRunReceipt, bool> _dispatchedSessionStillAvailable;

    internal bool LocalGroupCompleted(CoopSelection selection, CoopPresenceRide ride)
    {
        if (DispatchFor(selection, ride) is not { } dispatch || dispatch.DailyCommand == Guid.Empty ||
            !CoopMainOnlineKey.TryFrom(selection, out var key) || CoopMainOnlineRuntime.FindFlow(key) is not { } flow ||
            flow.AccountId != ride.LocalAccountId || flow.CoopOwnedOnlineCommand != dispatch.DailyCommand ||
            !CoopMainOnlineRuntime.IsCurrentDailyHostedRun(flow)) return false;
        flow.RunningActions.TryGetValue(CoopMainOnlinePlan.RunAfterHostedRide, out var action);
        if (action != null)
        {
            bool authorized;
            lock (_gate)
                authorized = _dailyHandoffs.TryGetValue(selection.Seat, out var handoff) &&
                    handoff.Execution == ride.Execution && ReferenceEquals(handoff.Action, action);
            if (authorized)
                return action.At <= DateTime.Now && DateTime.Now - action.At < TimeSpan.FromMinutes(2) &&
                    DispatchSessionBindingCurrent(dispatch.LocalAccountId, dispatch.SessionId, dispatch.OwnerSid,
                        dispatch.LogonTime, dispatch.Receipt.Exe);
        }

        if (LastObserved(selection, ride) != LocalGroup.Finished || !ContinuationAvailable(dispatch)) return false;
        if (action != null)
        {
            if (ReadDispatchGroup(dispatch).EndedAt is not { } completed || action.At < completed ||
                action.At > DateTime.Now || DateTime.Now - action.At >= TimeSpan.FromMinutes(2)) return false;
            lock (_gate) _dailyHandoffs[selection.Seat] = (ride.Execution, action);
        }
        return true;
    }

    internal bool RecordDispatch(CoopPresenceAccess? access, CoopRideRequest request, int sessionId, string ownerSid,
        DateTimeOffset requestedAt, FlowBgiRunReceipt receipt, FlowBgiRunReceipt? retryOf = null)
    {
        var now = DateTimeOffset.UtcNow;
        if (access == null || sessionId <= 0 || string.IsNullOrWhiteSpace(ownerSid) || request.Ride == Guid.Empty ||
            receipt.Pid <= 0 || receipt.OneDragon || receipt.TaskName != request.Group || receipt.CompletionGroup != null ||
            receipt.ProcessStartUtc.Kind != DateTimeKind.Utc || receipt.LogOffset < 0 ||
            receipt.LogOffset > 0 && (string.IsNullOrEmpty(receipt.LogIdentity) || string.IsNullOrEmpty(receipt.LogFingerprint)) ||
            !Path.IsPathFullyQualified(receipt.Exe) || requestedAt > now || now - requestedAt > CoopGameSeatLedger.OutcomeEvidenceWindow ||
            WtsSessionQuery.ReadIdentity(sessionId) is not { LogonTime: > 0 } identity) return false;

        if (access.AuthorizedSeats().SingleOrDefault(seat => seat.Selection.Seat == request.Seat) is not { } seat ||
            seat.Selection is not { Role: LocalRole.Main } selection || !access.HasUniqueSessionBinding(selection) ||
            !CoopMainOnlineKey.TryFrom(selection, out var key) ||
            access.Host.GameSeats.ReadPresenceRide(selection) is not { DispatchedAt: { } dispatched, HostUid: { } uid } ride ||
            ride.Ride != request.Ride || ride.OnlineCommand == Guid.Empty || ride.GroupName != request.Group ||
            ride.LocalAccountId != request.AccountId || (retryOf == null ? dispatched < requestedAt : dispatched >= requestedAt) ||
            dispatched > receipt.ProcessStartUtc || requestedAt > receipt.ProcessStartUtc ||
            receipt.ProcessStartUtc > now || receipt.ProcessStartUtc > requestedAt.AddMinutes(2) ||
            !request.Members.Any(member => member.Position == 1 && member.Seat == request.Seat && member.Uid == uid)) return false;

        var daily = DailyOwner(access, key, selection, ride.LocalAccountId, ride.OnlineCommand);
        var evidence = new HostedDispatch(selection, ride.Ride, ride.Execution, ride.Lease, ride.OnlineCommand, ride.LocalAccountId,
            uid, dispatched, daily?.CoopOwnedOnlineCommand ?? Guid.Empty, sessionId, ownerSid, identity.LogonTime, receipt);
        var id = PlanId(key, ride.LocalAccountId);
        lock (_gate)
        {
            var plan = _plans.GetValueOrDefault(id) ?? new SeatPlan(null, Guid.Empty, false);
            if (retryOf != null)
            {
                if (plan.Dispatch is not { RetryRequestedAt: null } prior || !prior.Matches(selection, ride) ||
                    prior.Receipt != retryOf || prior.SessionId != sessionId || prior.OwnerSid != ownerSid ||
                    prior.LogonTime != identity.LogonTime || prior.Receipt.Exe != receipt.Exe ||
                    prior.Receipt.ProcessStartUtc >= receipt.ProcessStartUtc ||
                    ReadDispatchGroup(prior).State != BgiDispatchedGroupState.StartupFailed) return false;
                evidence = evidence with { RetryRequestedAt = requestedAt };
                _observed.Remove(selection.Seat);
            }
            else if (plan.Dispatch is { } previous && (previous.Matches(selection, ride) || previous.DispatchedAt > dispatched)) return false;
            bool armed = plan.FailureAction is { IsValid: true, Kind: not CoopMainOnlineActionKind.None } &&
                plan.FailureEnabledAt <= ride.StartedAt;
            Write(id, plan.Ride == ride.Ride ? plan with { Dispatch = evidence } : plan with
            {
                Ride = ride.Ride, Dispatch = evidence, Claimed = false, ClaimedFailedCommand = Guid.Empty, FailureArmed = armed,
            });
        }
        ApplicationLog.Write("app", $"feature=coop_manual_host_task ride={ride.Ride:N} phase=dispatch_receipt result=recorded session={sessionId}");
        return true;
    }

    private HostedDispatch? DispatchFor(CoopSelection selection, CoopPresenceRide ride)
    {
        if (!CoopMainOnlineKey.TryFrom(selection, out var key)) return null;
        lock (_gate)
            return _plans.GetValueOrDefault(PlanId(key, ride.LocalAccountId))?.Dispatch is { } dispatch &&
                dispatch.Matches(selection, ride) ? dispatch : null;
    }

    private LocalGroup? LastObserved(CoopSelection selection, CoopPresenceRide ride)
    {
        lock (_gate)
            return _observed.TryGetValue(selection.Seat, out var match) && match.Selection == selection &&
                match.Ride.Ride == ride.Ride && match.Ride.Execution == ride.Execution &&
                match.Ride.Lease == ride.Lease && match.Ride.OnlineCommand == ride.OnlineCommand &&
                match.Ride.LocalAccountId == ride.LocalAccountId && match.Ride.HostUid == ride.HostUid &&
                match.Ride.DispatchedAt == ride.DispatchedAt && match.Ride.GroupName == ride.GroupName ? match.State : null;
    }

    private enum LocalGroup { Pending, Finished, Failed, Stopped, ReplacedAfterFinish }

    // Returning to single-player can precede the end of the script or group.
    // A missing return signal alone also does not establish an interruption.
    internal string? HostTerminalObservation(CoopPresenceAccess? access, Guid seatId, Guid rideId,
        BgiCoopSeatEvidence evidence, bool runtimeEnded)
    {
        if (access == null || seatId == Guid.Empty || rideId == Guid.Empty ||
            access.AuthorizedSeats().SingleOrDefault(s => s.Selection.Seat == seatId) is not { } seat ||
            !access.HasUniqueSessionBinding(seat.Selection) ||
            access.ReadRoleStatus(seat.Selection) is not { RideIsCurrent: true, Ride: { } ride, Settings.Main: true } status ||
            ride.Ride != rideId || ride.LocalAccountId != status.Settings.LocalAccountId) return null;
        if (evidence.Prohibition != null) return null; // handled separately by the presence host
        if (evidence.RosterCanceled || evidence.HostFailure != BgiCoopHostFailure.None) return "host-stopped";
        if (DispatchFor(seat.Selection, ride) is not { } dispatch)
            return evidence.HostReturned ? "host-returned" : runtimeEnded ? "host-stopped" : null;

        var group = ReadDispatchGroup(dispatch);
        if (group.StartedAt is { } started && evidence.GroupStartedAtMs != 0 &&
            new DateTimeOffset(started).ToUnixTimeMilliseconds() != evidence.GroupStartedAtMs) return null;
        return group.State switch
        {
            // A later launch blocks our follow-up, but does not change the outcome of this ride.
            BgiDispatchedGroupState.Completed or BgiDispatchedGroupState.Superseded when group.WasCompleted =>
                group.EndedAt <= DateTime.Now &&
                DispatchSessionStillAvailable(dispatch) ? "host-returned" : null,
            BgiDispatchedGroupState.StartupFailed or BgiDispatchedGroupState.Failed or BgiDispatchedGroupState.Stopped or
                BgiDispatchedGroupState.Superseded => "host-stopped",
            BgiDispatchedGroupState.Unavailable => null,
            _ => runtimeEnded ? "host-stopped" : null,
        };
    }

    private async Task<LocalGroup> ReadLocalGroupAsync(CoopPresenceRide ride, HostedDispatch? dispatch, CancellationToken ct)
    {
        if (ride.DispatchedAt is not { } dispatched) return LocalGroup.Stopped;
        var now = DateTimeOffset.UtcNow;
        if (dispatch == null || dispatched > now || now - dispatched >= CoopGameSeatLedger.OutcomeEvidenceWindow ||
            CoopRideLaunch.LocalAccounts().SingleOrDefault(a => a.Id == ride.LocalAccountId) is not { } account)
            return LocalGroup.Stopped;

        var group = ReadDispatchGroup(dispatch);
        if (group is { State: BgiDispatchedGroupState.Superseded, WasCompleted: true })
            return LocalGroup.ReplacedAfterFinish;
        if (group.State is BgiDispatchedGroupState.StartupFailed or BgiDispatchedGroupState.Stopped or BgiDispatchedGroupState.Superseded) return LocalGroup.Stopped;
        if (group.State == BgiDispatchedGroupState.AwaitingStart && now > dispatch.AttemptAt.AddMinutes(7)) return LocalGroup.Stopped;
        if (group.State is not (BgiDispatchedGroupState.Completed or BgiDispatchedGroupState.Failed) ||
            group.StartedAt is not { } start || group.EndedAt is not { } end || end < start || end > now.LocalDateTime)
            return LocalGroup.Pending;

        string user = LanAgentLogs.RecordAccountFor(account);
        var evidence = await RunRecordStore.ReadNativeCoopSeatAsync(user, ride.GroupName, dispatch.HostUid, dispatched, now, ct)
            .ConfigureAwait(false);
        if (evidence.GroupStartedAtMs == new DateTimeOffset(start).ToUnixTimeMilliseconds())
        {
            if (evidence.RosterCanceled || evidence.Prohibition != null) return LocalGroup.Stopped;
            if (evidence.HostFailure != BgiCoopHostFailure.None) return LocalGroup.Failed;
        }
        if (group.State == BgiDispatchedGroupState.Failed) return LocalGroup.Failed;
        return ContinuationAvailable(dispatch) ? LocalGroup.Finished : LocalGroup.Pending;
    }

    private static BgiDispatchedGroupStatus ReadDispatchGroup(HostedDispatch dispatch) =>
#if COOP_DOGFOOD_MODULE
        BgiDispatchedGroupEvidence.ReadHostedGroup(dispatch.Receipt, dispatch.AttemptAt, dispatch.HostUid);
#else
        BgiDataCenter.ReadHostedGroup(dispatch.Receipt, dispatch.DispatchedAt, dispatch.HostUid);
#endif

    private bool ContinuationAvailable(HostedDispatch dispatch) =>
        dispatch.DispatchedAt <= DateTimeOffset.UtcNow &&
        DateTimeOffset.UtcNow - dispatch.DispatchedAt < CoopGameSeatLedger.OutcomeEvidenceWindow &&
        ReadDispatchGroup(dispatch).State == BgiDispatchedGroupState.Completed && DispatchSessionStillAvailable(dispatch);

    private bool DispatchSessionStillAvailable(HostedDispatch dispatch) =>
        _dispatchedSessionStillAvailable(dispatch.LocalAccountId, dispatch.SessionId, dispatch.OwnerSid, dispatch.LogonTime, dispatch.Receipt);

    private static bool DispatchSessionBindingCurrent(string accountId, int sessionId, string ownerSid, long logonTime, string receiptExe) =>
        CurrentInstallation(accountId) is { } exe && string.Equals(exe, receiptExe, StringComparison.OrdinalIgnoreCase) &&
        WtsSessionQuery.ReadIdentity(sessionId)?.LogonTime == logonTime &&
        FlowRunner.BindLocalSession(accountId, sessionId, App.Config, () => true, out var sid) is { } owns && sid == ownerSid && owns();

    private static bool IsDispatchSessionAvailable(string accountId, int sessionId, string ownerSid, long logonTime, FlowBgiRunReceipt receipt)
    {
        try
        {
            if (!DispatchSessionBindingCurrent(accountId, sessionId, ownerSid, logonTime, receipt.Exe)) return false;
            var candidates = Process.GetProcessesByName("BetterGI");
            try
            {
                foreach (var candidate in candidates)
                {
                    if (BgiProcessProbe.ReadSessionId(candidate.Id) != sessionId) continue;
                    bool observed = BgiProcessProbe.TryRead(candidate, process =>
                    {
                        return candidate.Id == receipt.Pid && BgiProcessProbe.ReadStartedTicks(process) == receipt.ProcessStartUtc.Ticks &&
                            string.Equals(BgiProcessProbe.ReadImage(process), receipt.Exe, StringComparison.OrdinalIgnoreCase) &&
                            BrokerSecurity.InspectProcess(candidate.Id) is var identity && identity.Sid == ownerSid && identity.SessionId == sessionId &&
                            BgiProcessProbe.MatchesLiveSession(process, candidate.Id, sessionId, receipt.ProcessStartUtc.Ticks);
                    }, out bool sameProcess);
                    if (!observed || !sameProcess) return false;
                }
                return true;
            }
            finally { foreach (var candidate in candidates) candidate.Dispose(); }
        }
        catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex) ||
            ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    private static string? CurrentInstallation(string accountId)
    {
        if (CoopRideLaunch.LocalAccounts().SingleOrDefault(account => account.Id == accountId) is not { } account) return null;
        string path = !App.IsCoopClient && AccountScope.IsPrimaryUser(account, App.Config)
            ? BgiPathResolver.GetBoundPath(account.UserName) : BgiPathResolver.GetPath(account.UserName);
        return BgiSessionLaunch.TryExecutable(path, out var exe) && !BgiPathResolver.HasSharedBoundDirectory(account.UserName, exe)
            ? exe : null;
    }

    internal CoopManualHostTasks(string dataDirectory,
        Func<string, int, string, long, FlowBgiRunReceipt, bool>? dispatchedSessionStillAvailable = null)
    {
        _dispatchedSessionStillAvailable = dispatchedSessionStillAvailable ?? IsDispatchSessionAvailable;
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
            access.Host.GameSeats.ReadSettledHostedRide(selection, ride.OnlineCommand)?.Execution == ride.Execution &&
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
                    lock (_gate)
                    {
                        _observed.Remove(selection.Seat);
                        _dailyHandoffs.Remove(selection.Seat);
                    }
                    var failure = FailureAction(key, accountId);
                    bool failureEnabled = failure.IsValid && failure.Kind != CoopMainOnlineActionKind.None;
                    if (daily == null && (successEnabled || failureEnabled)) Arm(id, ride.Ride, failureEnabled);
                    continue;
                }
                bool Current() => !ct.IsCancellationRequested && CoopMainOnlineRuntime.Available &&
                    (!App.IsCoopClient || App.CoopClientAuthorized) && access.IsAuthorized(selection) &&
                    access.HasUniqueSessionBinding(selection) && access.ReadRoleSettings(selection)?.LocalAccountId == accountId;
                bool CompletionEligible() => Current() && ride.CompletedOnlineCommand != Guid.Empty &&
                    access.HasCompletedHostedRide(selection, ride.CompletedOnlineCommand) &&
                    DailyOwner(access, key, selection, accountId, ride.CompletedOnlineCommand) == null && ActionFor(key, accountId) == action;
                if (successEnabled && Pending(id, ride.Ride) && CompletionEligible())
                {
                    var dispatch = DispatchFor(selection, ride);
                    if (dispatch != null)
                    {
                        var group = ReadDispatchGroup(dispatch);
                        if (group.State == BgiDispatchedGroupState.Unavailable) continue;
                        if (group.State == BgiDispatchedGroupState.Superseded)
                        {
                            if (CompletionEligible() && TryClaim(id, ride.Ride, Guid.Empty))
                                CoopModuleActivity.Write(accountId, selection.Seat, "大号联机后续任务",
                                    "已确认联机完成，检测到新任务，跳过后续", $"车次标识 {ride.Ride:N}");
                            continue;
                        }
                        // Preserve the existing signed completion path when no local finish was observed.
                        if (!group.WasCompleted) dispatch = null;
                    }
                    await LaunchAsync(selection, ride, action, "已确认联机完成并下线", () => TryClaim(id, ride.Ride, Guid.Empty),
                        CompletionEligible, ct, dispatch: dispatch)
                        .ConfigureAwait(false);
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
        var dispatch = DispatchFor(selection, ride);
        var daily = DailyOwner(access, key, selection, ride.LocalAccountId, ride.OnlineCommand);
        bool Current() => current() && ReferenceEquals(daily, DailyOwner(access, key, selection, ride.LocalAccountId, ride.OnlineCommand)) &&
            (daily == null || CoopMainOnlineRuntime.IsCurrentDailyHostedRun(daily)) &&
            (dispatch == null || dispatch.DailyCommand == (daily?.CoopOwnedOnlineCommand ?? Guid.Empty));
        if (!Current()) return;
        var recovery = ReadRecovery(id, ride);
        if (recovery is { Finished: true }) return;
        if (recovery != null && (dispatch == null ||
            await ReadLocalGroupAsync(ride, dispatch, ct).ConfigureAwait(false) != LocalGroup.Failed ||
            !DispatchSessionStillAvailable(dispatch) || !Current())) return;
        if (recovery == null)
        {
            var last = LastObserved(selection, ride);
            if (last is LocalGroup.Stopped or LocalGroup.ReplacedAfterFinish) return;
            // A verified lease ending closes online admission only. A delayed
            // history response must not gate local BGI completion or its continuation.
            bool SameRide() => Current() && !access.HasHostedAssignment(selection) &&
                access.Host.GameSeats.ReadSettledHostedRide(selection, ride.OnlineCommand) is { } latest &&
                latest.Execution == ride.Execution && latest.Ride == ride.Ride && latest.Lease == ride.Lease &&
                latest.LocalAccountId == ride.LocalAccountId && latest.DispatchedAt == ride.DispatchedAt &&
                latest.HostUid == ride.HostUid && latest.GroupName == ride.GroupName &&
                access.ReadHostedRideRecovery(selection, ride, Guid.Empty).State != CoopHostedRideRecovery.Stopped;
            if (!SameRide()) return;
            var group = await ReadLocalGroupAsync(ride, dispatch, ct).ConfigureAwait(false);
            if (!SameRide()) return;
            if (group is LocalGroup.Pending or LocalGroup.Stopped or LocalGroup.ReplacedAfterFinish)
            {
                if (last != group)
                {
                    lock (_gate) _observed[selection.Seat] = (selection, ride, group);
                    CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat, "大号联机后续任务",
                        group switch
                        {
                            LocalGroup.Pending => "等待本车配置组结束",
                            LocalGroup.ReplacedAfterFinish => "本车配置组已完成，检测到新任务，跳过后续",
                            _ => "未确认本车正常完成，跳过后续",
                        },
                        $"车次标识 {ride.Ride:N} · 本地配置组");
                }
                return;
            }
            if (group == LocalGroup.Finished)
            {
                if (last != LocalGroup.Finished && access.ReadModerationReason(selection) == "frozen")
                {
                    var terminal = await access.ReadOnlineAsync(selection, new(selection.Room, ride.OnlineCommand), SameRide, ct)
                        .ConfigureAwait(false);
                    if (terminal is not { Verdict: OnlineVerdict.LeaseNoLongerCurrent, TerminalReason: "frozen" } ||
                        terminal.LeaseId != ride.Lease || terminal.FrozenByRideId != ride.Ride || !SameRide()) return;
                }
                if (daily != null)
                {
                    // Let the original automation consume this signal, including its own persistence and deduplication.
                    lock (_gate) _observed[selection.Seat] = (selection, ride, group);
                    if (last != group)
                        CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat, "大号联机后续任务",
                            "本地配置组已完成，交回每日安排", $"车次标识 {ride.Ride:N}");
                }
                else if (dispatch != null && Pending(id, ride.Ride) && ActionFor(key, ride.LocalAccountId) is { IsValid: true } continuation &&
                    continuation.Kind != CoopMainOnlineActionKind.None)
                {
                    await LaunchAsync(selection, ride, continuation, "本地配置组已完成", () => TryClaim(id, ride.Ride, Guid.Empty),
                        () => SameRide() && ActionFor(key, ride.LocalAccountId) == continuation,
                        ct, dispatch: dispatch).ConfigureAwait(false);
                }
                if (daily == null && !Pending(id, ride.Ride))
                    lock (_gate) _observed[selection.Seat] = (selection, ride, LocalGroup.Stopped);
                return;
            }
            if (group != LocalGroup.Failed || dispatch == null || !DispatchSessionStillAvailable(dispatch) ||
                access.ReadHostedRideSettlement(selection, ride.LocalAccountId, ride.OnlineCommand, refresh: true) is not
                    (CoopHostedRideFailure.Failed or CoopHostedRideFailure.Frozen) || !SameRide()) return;
            recovery = BeginRecovery(id, ride);
        }

        // Only a failed local group reaches recovery. A verified freeze permits offline work only.
        var (state, until) = await access.RecoverHostedRideAsync(selection, ride, recovery.RejoinCommand, Current, ct)
            .ConfigureAwait(false);
        if (!Current() || state == CoopHostedRideRecovery.Pending) return;
        if (state is not (CoopHostedRideRecovery.Waiting or CoopHostedRideRecovery.Frozen))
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
        bool Eligible() => Current() && !access.HasHostedAssignment(selection) && SelectedAction() == action &&
            access.ReadHostedRideRecovery(selection, ride, recovery.RejoinCommand, until).State == state;
        string phase = state == CoopHostedRideRecovery.Frozen ? "已确认本车冻结，离线运行" : "已确认补上线，等待发车";
        await LaunchAsync(selection, ride, action, phase, () => FinishRecovery(id, recovery), Eligible, ct,
            recovery: true, dispatch: dispatch)
            .ConfigureAwait(false);
    }

    private async Task LaunchAsync(CoopSelection selection, CoopPresenceRide ride, CoopMainOnlineAction action, string phase,
        Func<bool> claim, Func<bool> eligible, CancellationToken ct, bool recovery = false, HostedDispatch? dispatch = null)
    {
        int? sessionId = null;
        bool CanBegin() => eligible() && (dispatch == null || (recovery ? DispatchSessionStillAvailable(dispatch) : ContinuationAvailable(dispatch)));
        void Log(string result, string reason) => CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat,
            "大号联机后续任务", result, $"车次标识 {ride.Ride:N} · {reason}", sessionId);
        void Skip(string reason)
        {
            if (CanBegin() && claim()) Log("跳过", reason);
        }
        var config = App.Config;
        var account = CoopRideLaunch.LocalAccounts().SingleOrDefault(candidate => candidate.Id == ride.LocalAccountId);
        if (account == null)
        {
            Skip("当前角色未绑定本机 Windows 会话。");
            return;
        }
        if (CurrentInstallation(account.Id) is not { } fullExe || !File.Exists(fullExe) ||
            dispatch != null && !string.Equals(fullExe, dispatch.Receipt.Exe, StringComparison.OrdinalIgnoreCase))
        {
            Skip("找不到本会话专用的 BetterGI。");
            return;
        }
        var session = SessionService.Find(await SessionService.QueryAsync().ConfigureAwait(false), account.UserName);
        if (session == null || App.IsCoopClient && session.Id != SessionService.CurrentSessionId ||
            dispatch != null && session.Id != dispatch.SessionId)
        {
            Skip("无法确认目标 Windows 登录会话。");
            return;
        }
        sessionId = session.Id;
        bool Current() => eligible() && ReferenceEquals(App.Config, config) &&
            string.Equals(CurrentInstallation(account.Id), fullExe, StringComparison.OrdinalIgnoreCase);
        var owns = FlowRunner.BindLocalSession(account.Id, session.Id, config, Current, out string ownerSid);
        var gate = CoopRideLaunch.InstallationGate(fullExe);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (owns == null || !owns() || (dispatch != null && ownerSid != dispatch.OwnerSid))
            {
                Skip("无法核实目标会话的 Windows 用户或当前控制权。");
                return;
            }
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
            if (!owns() || !CanBegin() || !claim()) return;
            bool prepared = false;
            bool CanContinue()
            {
                if (!owns()) return false;
                if (dispatch == null || prepared) return true;
                var evidence = ReadDispatchGroup(dispatch);
                return evidence.State != BgiDispatchedGroupState.Superseded &&
                    (recovery || evidence.State == BgiDispatchedGroupState.Completed) && DispatchSessionStillAvailable(dispatch);
            }
            bool PrepareAfterStop(Func<bool> authorized) => prepared = authorized() &&
                !BgiTaskPreparer.HasRunningProcess(session.Id, fullExe);
            Log(phase, $"请求启动「{action.Name}」");
            string args = (dragon ? "--startOneDragon " : "--startGroups ") + BgiTaskArguments.QuoteName(action.Name);
            var launched = await SystemLauncher.LaunchRoleBgiAsync(session.Id, ownerSid, fullExe, args,
                Path.GetDirectoryName(fullExe)!, closeGame: false, waitSeconds: 0, CanContinue, ct,
                prepareAfterStop: recovery || dispatch != null ? PrepareAfterStop : null)
                .ConfigureAwait(false);
            if (!owns()) return;
            using var process = recovery && launched.Pid > 0 ? BgiProcessProbe.TryOpenLive(launched.Pid) : null;
            bool verified = launched.Ok && (!recovery || process != null && MatchesProcess(process, launched.Pid));
            Log(verified ? "已启动 BetterGI" : "未确认启动 BetterGI", launched.Message);
        }
        finally { gate.Release(); }
    }
}
