using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;
using LocalAccountState = SoulLink.Services.AccountState;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    private sealed class HostWatch(CoopSelection selection, CoopPresenceRide ride, string recordAccount)
    {
        internal CoopSelection Selection { get; } = selection;
        internal CoopPresenceRide Ride { get; } = ride;
        internal string RecordAccount { get; } = recordAccount;
        internal CoopHostSeatReports Reports { get; } = new();
    }

    private readonly ConcurrentDictionary<string, HostWatch> _localHosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, HostRuntimeObservation> _hostRuntime = new();
    private readonly Dictionary<Guid, Task> _prohibitionWork = [];

    private sealed class HostRuntimeObservation(Guid execution)
    {
        internal Guid Execution { get; } = execution;
        internal bool Started;
        internal BgiRuntimeStatus.Target? Target;
        internal CoopHostIdleWindow Idle { get; } = new();
    }

    private void OnLiveCoopProhibitionRecorded(string recordAccount)
    {
        var local = AccountScope.Accounts().Where(account => AccountScope.UsesLocalDelivery(account) &&
            string.Equals(LanAgentLogs.RecordAccountFor(account), recordAccount, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (local.Length != 1) return;
        foreach (var seat in AuthorizedSeats())
        {
            var selection = seat.Selection;
            if (ReadSlot(selection) is not { Canceled: false, PresenceRide: { DispatchedAt: not null } ride } ||
                ride.LocalAccountId != local[0].Id) continue;
            lock (_gate)
            {
                if (_heartbeatStopped || _rideRulesSuspended || !ClientAccessAllowed ||
                    _prohibitionWork.TryGetValue(selection.Seat, out var pending) && !pending.IsCompleted) continue;
                _prohibitionWork[selection.Seat] = Task.Run(() => ReportLiveRoleProhibitionAsync(selection, ride, _heartbeatLife.Token));
            }
        }
    }

    private async Task ReportLiveRoleProhibitionAsync(CoopSelection selection, CoopPresenceRide ride, CancellationToken ct)
    {
        try
        {
            if (Find(selection) is not { } profile || CurrentOwnerHistoryScope() is not { } scope) return;
            bool Current() => !ct.IsCancellationRequested && IsAuthorized(selection) && Find(selection) == profile &&
                ReadLease(selection)?.LeaseId == ride.Lease && CurrentOwnerHistoryScope() == scope;
            var observation = new NativeSeatObservation(this, selection, profile, ride, Current);
            if ((await observation.ReadEvidenceAsync(ct).ConfigureAwait(false)).Prohibition is { } prohibition)
                await observation.ReportProhibitionAsync(prohibition.Sequence, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or CryptographicException or
            InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence ride={ride.Ride:N} phase=role_prohibition_report error={error.GetType().Name}");
        }
        finally
        {
            lock (_gate)
            {
                _prohibitionWork.Remove(selection.Seat);
                QueueAssignmentWork(selection);
            }
        }
    }

    private void OnLiveCoopHostSeatChanged(string account, long atMs)
    {
        // Called after commit on the log writer. Only enqueue a read; never wait for network I/O here.
        foreach (var (id, watch) in _localHosts)
        {
            if (!string.Equals(account, watch.RecordAccount, StringComparison.OrdinalIgnoreCase) ||
                watch.Ride.DispatchedAt is not { } dispatched || atMs < dispatched.ToUnixTimeMilliseconds()) continue;
            lock (_gate)
            {
                if (_localHosts.TryGetValue(id, out var current) && current == watch)
                    QueueAssignmentWork(watch.Selection);
            }
        }
    }

    private void OnHostRuntimeChanged(LocalAccountState state)
    {
        if (!_localHosts.TryGetValue(state.AccountId, out var watch) || watch.Ride.DispatchedAt is not { } dispatched) return;
        var ride = watch.Ride;
        if (!state.BgiRunning || state.StoppedAt.ToUniversalTime() >= dispatched.UtcDateTime &&
            string.Equals(state.LastGroup, ride.GroupName, StringComparison.OrdinalIgnoreCase) ||
            state.GroupRunning && state.CurrentGroupAt.ToUniversalTime() >= dispatched.UtcDateTime &&
            !string.Equals(state.CurrentGroup, ride.GroupName, StringComparison.OrdinalIgnoreCase))
            QueueHeartbeat();
    }

    private async Task<string?> ReadHostRuntimeEndAsync(CoopSelection selection, CoopPresenceRide ride,
        BgiCoopSeatEvidence evidence, DateTimeOffset dispatched, Func<bool> current, CancellationToken ct)
    {
        var observation = _hostRuntime.AddOrUpdate(selection.Seat,
            _ => new(ride.Execution), (_, old) => old.Execution == ride.Execution ? old : new(ride.Execution));
        if (evidence.GroupStartedAtMs >= dispatched.ToUnixTimeMilliseconds())
            observation.Started = true;

        bool IsCurrent(LocalAccountState? value) => current() &&
            value is { LocalRuntimeSource: true, LanLogSource: false } && value.AccountId == ride.LocalAccountId &&
            value.UpdatedAt.ToUniversalTime() >= dispatched.UtcDateTime &&
            _clock.GetUtcNow().UtcDateTime - value.UpdatedAt.ToUniversalTime() <=
                TimeSpan.FromMilliseconds(Math.Max(5000L, AccountStateCenter.RefreshMs * 2L));
        var state = AccountStateCenter.Get(ride.LocalAccountId);
        if (!IsCurrent(state) || state == null)
        {
            observation.Idle.Observe(_clock, false);
            return null;
        }

        bool MatchingGroup(LocalAccountState value) => value.CurrentGroupAt.ToUniversalTime() >= dispatched.UtcDateTime &&
            string.Equals(value.CurrentGroup, ride.GroupName, StringComparison.OrdinalIgnoreCase);
        observation.Started |= MatchingGroup(state);
        if (observation.Started && state.GroupRunning && state.CurrentGroupAt.ToUniversalTime() >= dispatched.UtcDateTime &&
            !MatchingGroup(state)) return "BetterGI 已切换配置组";

        var target = state.RuntimeTarget is { } active && active.ProcessStartTicksUtc >= dispatched.UtcTicks ? active : null;
        if (target != observation.Target)
        {
            observation.Idle.Observe(_clock, false);
            if (observation.Started && observation.Target is { } previous && ProcessExited(previous))
                return "本车的 BetterGI 进程已退出";
            if (target != null)
                observation.Target = target;
        }
        if (target == null || !state.BgiRunning || !state.HasSession)
            return null;
        var runtime = await BgiRuntimeStatus.ReadAsync(target.ProcessId, target.SessionId, target.ProcessStartTicksUtc, ct)
            .ConfigureAwait(false);
        var latest = AccountStateCenter.Get(ride.LocalAccountId);
        if (!IsCurrent(latest) || latest?.RuntimeTarget != target || runtime == null)
        {
            observation.Idle.Observe(_clock, false);
            return null;
        }
        bool runtimeMatches = string.Equals(runtime.CurrentGroup, ride.GroupName, StringComparison.OrdinalIgnoreCase);
        observation.Started |= runtimeMatches;
        if (runtimeMatches && runtime.ExecutionStopRequested == true ||
            runtime.WasCancelled && (runtimeMatches || observation.Started && !runtime.Running))
            return "BetterGI 已请求结束运行";
        bool idle = !runtime.Running && !runtime.TaskPaused && runtime.ExecutionStopRequested != true;
        return observation.Idle.Observe(_clock, idle) ? "BetterGI 持续空闲 5 分钟" : null;
    }

    private static bool ProcessExited(BgiRuntimeStatus.Target previous)
    {
        try
        {
            using var process = BgiProcessProbe.TryOpenLive(previous.ProcessId);
            return process == null || BgiProcessProbe.ReadStartedTicks(process) != previous.ProcessStartTicksUtc;
        }
        catch (Exception error) when (BgiProcessProbe.IsProcessReadError(error) || error is UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void ForgetHostRuntime(CoopSelection selection, CoopPresenceRide ride)
    {
        if (_localHosts.TryGetValue(ride.LocalAccountId, out var watch) && watch.Selection == selection &&
            watch.Ride.Execution == ride.Execution && watch.Ride.Lease == ride.Lease)
            _localHosts.TryRemove(new KeyValuePair<string, HostWatch>(ride.LocalAccountId, watch));
        if (_hostRuntime.TryGetValue(selection.Seat, out var observation) && observation.Execution == ride.Execution)
            _hostRuntime.TryRemove(new KeyValuePair<Guid, HostRuntimeObservation>(selection.Seat, observation));
    }

    private sealed record NativeSeatReceipt(Guid RideId, Guid Seat, string Observation, bool MayClose, bool TimeoutDue);

    private sealed class NativeSeatObservation(CoopPresenceAccess access, CoopSelection selection, Profile profile,
        CoopPresenceRide ride, Func<bool> current, bool reconcile = false) : ICoopSeatObservation
    {
        private bool _mayClose, _rosterCanceled, _timeoutLogged;
        private BgiCoopHostFailure _hostFailure;
        private BgiCoopSeatEvidence? _evidence;
        private string? _runtimeEnded;
        private HostWatch? _watch;
        public bool IsHost => selection.Role == LocalRole.Main;
        public Guid RideId => ride.Ride;
        public Guid SeatId => selection.Seat;
        public bool HostInterrupted => access.IsHostInterrupted(selection, ride.Ride);
        public bool CloseAfterPositioned => !IsHost && access.AlternateSettings(selection, profile).CloseBgiOnAdmission;
        public bool HostRuntimeEnded => IsCurrent() && _runtimeEnded != null;

        private bool IsCurrent() => current() && access.Host.GameSeats.ReadPresenceRide(selection)?.Execution == ride.Execution &&
            access.ReadSlot(selection)?.GuestRelease?.AttemptId != ride.Ride;

        internal async Task<BgiCoopSeatEvidence> ReadEvidenceAsync(CancellationToken ct, bool trackHost = false)
        {
            if (!IsCurrent() || ride.DispatchedAt is not { } dispatched || ride.HostUid is not { } hostUid ||
                access._clock.GetUtcNow() - dispatched >= TimeSpan.FromHours(3)) return default;
            var accounts = AccountScope.Accounts().Where(AccountScope.UsesLocalDelivery).ToArray();
            var account = accounts.SingleOrDefault(a => a.Id == ride.LocalAccountId);
            if (account == null) return default;
            string recordAccount = LanAgentLogs.RecordAccountFor(account);
            if (trackHost && IsHost)
            {
                if (accounts.Count(a => string.Equals(LanAgentLogs.RecordAccountFor(a), recordAccount,
                    StringComparison.OrdinalIgnoreCase)) != 1) return default;
                // Register before the query so a commit during the read schedules another pass.
                _watch = access._localHosts.AddOrUpdate(ride.LocalAccountId,
                    _ => new(selection, ride, recordAccount),
                    (_, old) => old.Selection == selection && old.Ride.Execution == ride.Execution &&
                        old.Ride.Lease == ride.Lease && old.Ride.Ride == ride.Ride && old.RecordAccount == recordAccount
                        ? old : new(selection, ride, recordAccount));
            }
            var until = access._clock.GetUtcNow().AddSeconds(2);
            if (until > dispatched.AddHours(3)) until = dispatched.AddHours(3);
            return await RunRecordStore.ReadNativeCoopSeatAsync(recordAccount,
                ride.GroupName, hostUid, dispatched, until, ct).ConfigureAwait(false);
        }

        public async Task<BgiCoopSeatEvidence> ReadAsync(CancellationToken ct)
        {
            if (!IsCurrent() || ride.DispatchedAt is not { } dispatched || ride.HostUid is not { } hostUid ||
                access._clock.GetUtcNow() - dispatched >= TimeSpan.FromHours(3)) return default;
            if (_evidence is { } cached) return cached;
            var evidence = await ReadEvidenceAsync(ct, trackHost: IsHost).ConfigureAwait(false);
            if (evidence.Prohibition != null)
            {
                _evidence = evidence;
                return evidence;
            }
            _rosterCanceled = IsHost && evidence.RosterCanceled;
            _hostFailure = IsHost ? evidence.HostFailure : BgiCoopHostFailure.None;
            if (IsHost && !evidence.HostReturned)
            {
                if (!evidence.GroupEnded)
                    _runtimeEnded = await access.ReadHostRuntimeEndAsync(selection, ride, evidence, dispatched, IsCurrent, ct)
                        .ConfigureAwait(false);
                if (!evidence.RosterCanceled && (evidence.GroupEnded || _runtimeEnded != null))
                {
                    var account = AccountScope.Accounts().SingleOrDefault(a => a.Id == ride.LocalAccountId && AccountScope.UsesLocalDelivery(a));
                    if (account == null) return default;
                    string recordAccount = LanAgentLogs.RecordAccountFor(account);
                    var outcome = await RunRecordStore.ReadCoopOutcomeAsync(recordAccount, ride.Ride, ride.Execution, hostUid,
                        dispatched, dispatched.AddHours(3), ct).ConfigureAwait(false);
                    if (outcome?.Result.Outcome == "succeeded")
                        evidence = evidence with { HostReturned = true };
                }
            }
            if (_watch != null && evidence.ConfirmedHostKicks != 0 &&
                (evidence.HostReturned || !evidence.GroupEnded && _runtimeEnded == null))
                await _watch.Reports.FlushAsync(evidence.ConfirmedHostKicks, SendHostStageAsync, ct, reconcile).ConfigureAwait(false);
            _evidence = evidence;
            return evidence;
        }

        internal async Task ReportProhibitionAsync(long sequence, CancellationToken ct)
        {
            bool Current() => !ct.IsCancellationRequested && IsCurrent() &&
                access.ReadVerifiedRideFailure(selection, ride) == null;
            if (!Current() || !access.ReadRideMembers(selection, ride).Any(member => member.Seat == selection.Seat &&
                member.Uid == profile.Uid && member.Host == IsHost)) return;
            var accounts = AccountScope.Accounts().Where(AccountScope.UsesLocalDelivery).ToArray();
            if (accounts.SingleOrDefault(account => account.Id == ride.LocalAccountId) is not { } account) return;
            string recordAccount = LanAgentLogs.RecordAccountFor(account);
            if (accounts.Count(candidate => string.Equals(LanAgentLogs.RecordAccountFor(candidate), recordAccount,
                StringComparison.OrdinalIgnoreCase)) != 1 || !access.QueueRoleProhibition(selection, profile, ride, sequence, Current)) return;
            await access.ReportPendingRideOutcomeAsync(selection, profile, ride.Ride, ride.Execution, ride.Lease,
                structuredOutcome: null, ct).ConfigureAwait(false);
        }

        private async Task<bool> SendHostStageAsync(string stage, CancellationToken ct) =>
            !HostInterrupted && IsCurrent() && access.ReadVerifiedRideFailure(selection, ride) == null &&
            await SendObservationAsync(stage, null, ct).ConfigureAwait(false) != null;

        public async Task<bool> ReportAsync(string observation, int? position, CancellationToken ct)
        {
            if (access.ReadVerifiedRideFailure(selection, ride) != null) return false;
            var roleFailure = _evidence?.Prohibition;
            if (roleFailure == null && observation == "host-stopped")
                roleFailure = (await ReadEvidenceAsync(ct).ConfigureAwait(false)).Prohibition;
            if (roleFailure is { } prohibition)
            {
                await ReportProhibitionAsync(prohibition.Sequence, ct).ConfigureAwait(false);
                return false;
            }
            if (_rosterCanceled && observation == "host-stopped")
            {
                await CancelRosterAsync(ct).ConfigureAwait(false);
                return false;
            }
            if (observation == "host-positioned" && _watch != null)
            {
                await _watch.Reports.FlushAsync(0, SendHostStageAsync, ct).ConfigureAwait(false);
                return false; // Only guests may close BetterGI on admission.
            }
            bool stopped = observation == "host-stopped";
            bool explicitFailure = stopped && _hostFailure != BgiCoopHostFailure.None && IsCurrent() && !HostInterrupted &&
                access._clock.GetUtcNow() - ride.StartedAt < CoopGameSeatLedger.OutcomeEvidenceWindow;
            bool queuedFailure = false;
            if (explicitFailure)
            {
                string reason = _hostFailure == BgiCoopHostFailure.Group ? "group-failed" : "script-failed";
                try
                {
                    queuedFailure = access.QueueHostFailure(selection, profile, ride, reason, () =>
                        !ct.IsCancellationRequested && IsCurrent() && !HostInterrupted);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    ApplicationLog.Write("app", $"feature=coop_presence ride={ride.Ride:N} phase=host_failure_save error={error.GetType().Name}");
                }
            }
            var receipt = await SendObservationAsync(observation, position, ct).ConfigureAwait(false);
            if (receipt != null && stopped)
                await FinishHostInterruptionAsync(explicitFailure, ct).ConfigureAwait(false);
            if (receipt != null && queuedFailure)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await access.ReportPendingRideOutcomeAsync(selection, profile, ride.Ride, ride.Execution, ride.Lease,
                        structuredOutcome: null, deadline.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (error is HttpRequestException or IOException or JsonException or
                    UnauthorizedAccessException or CryptographicException or OperationCanceledException or InvalidOperationException)
                {
                    ApplicationLog.Write("app", $"feature=coop_presence ride={ride.Ride:N} phase=host_execution_failure result=unknown error={error.GetType().Name}");
                }
            }
            _mayClose = observation is ("guest-holding" or "guest-positioned") && receipt?.MayClose == true;
            return _mayClose;
        }

        private async Task FinishHostInterruptionAsync(bool queuedFailure, CancellationToken ct)
        {
            var gate = access.RoleGate(selection);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (access.ReadSlot(selection) is not { Canceled: false, Online: { } online } || online.Lease != ride.Lease)
                    return;
                bool SameCommand() =>
                    !ct.IsCancellationRequested && access.IsAuthorized(selection) && access.Find(selection) == profile &&
                    access.ReadSlot(selection) is { Canceled: false, Online: { } latest, PresenceRide: { } currentRide } &&
                    currentRide.Execution == ride.Execution && latest.CommandId == online.CommandId && latest.Lease == ride.Lease;
                if (!SameCommand()) return;
                if (!queuedFailure) access.RecordMainRoleManualStop(profile);
                var reconciled = await access.Host.ReconcileOnlineAsync(selection, online.CommandId, SameCommand, ct)
                    .ConfigureAwait(false);
                CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat, "房主中断，已释放小号",
                    reconciled == CoopWriteOutcome.Rejected ? "房主已下线" : "房主下线待确认",
                    $"车次 {ride.Ride:N} · " + (_hostFailure switch
                    {
                        BgiCoopHostFailure.Group => "配置组执行失败",
                        not BgiCoopHostFailure.None => "联机脚本执行失败",
                        _ => _runtimeEnded ?? "未发现本车正常完成记录，BetterGI 联机任务已停止"
                    }));
            }
            finally { gate.Release(); }
        }

        // A dispatched lease cannot match twice. Settle only the observed ride, then renew
        // under the role lock, retaining the user's binding and configured role window.
        private async Task CancelRosterAsync(CancellationToken ct)
        {
            var gate = access.RoleGate(selection);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool Authorized() => !ct.IsCancellationRequested && access.IsAuthorized(selection) &&
                    access.Find(selection) == profile && access.HasUniqueSessionBinding(selection);
                if (!Authorized() || !IsCurrent() || HostInterrupted ||
                    access.ReadSlot(selection)?.Online is not { } online || online.Lease != ride.Lease) return;
                if (!_timeoutLogged)
                {
                    _timeoutLogged = true;
                    CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat, "队友未齐，取消发车",
                        "房主等待队员到齐超时，正在释放席位", $"车次 {ride.Ride:N} · 可在发车记录查看未确认入场的队员");
                }
                Guid Command(string phase) => new(SHA256.HashData(Encoding.ASCII.GetBytes(
                    $"roster-cancel:{ride.Ride:N}:{ride.Execution:N}:{phase}")).AsSpan(0, 16));
                using var reply = await access.SendAsync(profile, "report-outcome", Command("reason"), ride.Lease, ct,
                    ride.Ride, effectiveRole: LocalRole.Main, rideOutcome: new("failed", "readiness-timeout", 1)).ConfigureAwait(false);
                if (!reply.IsSuccessStatusCode)
                {
                    if (reply.StatusCode != System.Net.HttpStatusCode.Conflict ||
                        (await reply.Content.ReadFromJsonAsync<PresenceError>(ct).ConfigureAwait(false))?.Error != "outcome_already_recorded") return;
                }
                else if (await reply.Content.ReadFromJsonAsync<RideOutcomeReceipt>(ct).ConfigureAwait(false)
                    is not { Ok: true, Outcome: "failed", OutcomeReason: "readiness-timeout" } ack || ack.RideId != ride.Ride) return;
                if (!Authorized() || !IsCurrent() || HostInterrupted ||
                    await SendObservationAsync("host-stopped", null, ct).ConfigureAwait(false) == null) return;
                if (!Authorized() || !IsCurrent()) return;
                await access.BeginRosterResumeLockedAsync(selection, profile, online.CommandId, ride.Ride,
                    ride.Execution, ct).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }

        // Legacy modules can still load, but the service now settles occupied seats directly.
        public Task<bool> IsHoldingTimeoutDueAsync(TimeSpan minimumRideAge, CancellationToken ct) => Task.FromResult(false);

        internal async Task<NativeSeatReceipt?> SendObservationAsync(string observation, int? position, CancellationToken ct)
        {
            if (!IsCurrent()) return null;
            string identity = $"native-seat:{ride.Ride:N}:{selection.Seat:N}:{observation}";
            var command = new Guid(SHA256.HashData(Encoding.ASCII.GetBytes(identity)).AsSpan(0, 16));
            using var reply = await access.SendAsync(profile, "observe-seat", command, ride.Lease, ct,
                ride.Ride, position: position, effectiveRole: selection.Role, seatObservation: observation).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode || !IsCurrent() ||
                await reply.Content.ReadFromJsonAsync<NativeSeatReceipt>(ct).ConfigureAwait(false) is not { } receipt ||
                receipt.RideId != ride.Ride || receipt.Seat != selection.Seat || receipt.Observation != observation)
                return null;
            if (!IsHost && position is >= 2 and <= 4 && IsCurrent() &&
                (observation is "guest-holding" or "guest-positioned" or "guest-returned" ||
                 observation.StartsWith("guest-watch-", StringComparison.Ordinal)))
                access.RecordGuestResult(selection, profile, ride.Ride, success: true);
            if (observation is "host-stopped" or "host-returned")
                access.ForgetHostRuntime(selection, ride);
            return receipt;
        }

        public Task CloseBetterGiAsync(long groupStartedAtMs, CancellationToken ct) => _mayClose && IsCurrent()
            ? access.ClosePositionedBetterGiAsync(selection, profile, ride,
                DateTimeOffset.FromUnixTimeMilliseconds(groupStartedAtMs), IsCurrent, ct) : Task.CompletedTask;

        public Task<bool> CloseGameAsync(CancellationToken ct) => Task.FromResult(false);
    }
    private sealed record RosterResume(CoopSelection Selection, Profile Profile, Guid Online, Guid Ride,
        Guid Release, Guid Renew, DateTimeOffset Until)
    {
        public bool WaitingLogged { get; set; }
    }
    private readonly ConcurrentDictionary<Guid, RosterResume> _rosterResumes = new();

    private Task BeginRosterResumeLockedAsync(CoopSelection selection, Profile profile, Guid online,
        Guid ride, Guid execution, CancellationToken ct)
    {
        Guid Command(string phase) => new(SHA256.HashData(Encoding.ASCII.GetBytes(
            $"roster-cancel:{ride:N}:{execution:N}:{phase}")).AsSpan(0, 16));
        var resume = new RosterResume(selection, profile, online, ride, Command("release"), Command("renew"),
            _clock.GetUtcNow().AddMinutes(15));
        _rosterResumes[selection.Seat] = resume;
        return ResumeRosterLockedAsync(resume, ct);
    }

    private async Task ResumeRosterLockedAsync(RosterResume item, CancellationToken ct)
    {
        var selection = item.Selection;
        bool SameBinding() => !ct.IsCancellationRequested && IsAuthorized(selection) &&
            Find(selection) == item.Profile && HasUniqueSessionBinding(selection);
        bool Original() => SameBinding() && ReadSlot(selection)?.Online is { OperatorStopped: false } online &&
            online.CommandId == item.Online && online.TerminalReason == null;
        void Finish(string message)
        {
            _rosterResumes.TryRemove(new KeyValuePair<Guid, RosterResume>(selection.Seat, item));
            CoopModuleActivity.Write(item.Profile.LocalAccountId, selection.Seat, "取消发车后复排", message, $"车次 {item.Ride:N}");
        }
        void LogWaiting()
        {
            if (item.WaitingLogged) return;
            item.WaitingLogged = true;
            CoopModuleActivity.Write(item.Profile.LocalAccountId, selection.Seat, "取消发车后复排",
                "正在核对原车下线结果，确认后自动复排", $"车次 {item.Ride:N}");
        }
        if (!Original() || _clock.GetUtcNow() >= item.Until)
        {
            Finish("已停止复排，原上线请求已变更、已手动停止或超过恢复期限");
            return;
        }
        try
        {
            if (!await OfflineAsync(selection, ct, Original, item.Online, item.Release).ConfigureAwait(false))
            {
                LogWaiting();
                return;
            }
            if (!Original()) return;
            var result = await JoinWithConfiguredRoleAsync(selection, item.Renew, SameBinding, ct, resumeRoster: item.Online).ConfigureAwait(false);
            Finish(result switch
            {
                CoopWriteOutcome.Confirmed => "已重新等车",
                CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown => "已提交复排，正在核对上线结果",
                _ => RoleKeyProblem(selection) ?? "当前排程、上线权限或手动停止状态不允许复排"
            });
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or
            JsonException or CryptographicException or OperationCanceledException)
        {
            LogWaiting();
            ApplicationLog.Write("app", $"feature=coop_presence ride={item.Ride:N} phase=roster_resume error={e.GetType().Name}");
        }
    }
}
