using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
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

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    private sealed record Assignment(Guid RideId, Guid Seat, Guid LeaseId, DateTimeOffset ExpiresAt, CoopRideMember[]? Members,
        DateTimeOffset? DepartedAt = null);
    private readonly ICoopRideRules? _rideRules;
    internal ICoopScheduledSessionRules? ScheduledSessionRules => _rideRules as ICoopScheduledSessionRules;
    private bool _rideRulesSuspended;
    private sealed record Release(Guid RideId, Guid EventId, Guid RecipientSeat, string? RecipientUid, int Position, long AdmissionSequence,
        DateTimeOffset? RequeueAt = null, bool Forced = false, bool HostInterrupted = false, string? GuestFailure = null);

    private sealed record PendingGuestFailure(Guid Ride, Guid Execution, Guid Lease, string Reason);
    private readonly ConcurrentDictionary<Guid, PendingGuestFailure> _guestFailures = new();

    private void QueueGuestFailure(CoopSelection selection, CoopPresenceRide ride, string reason)
    {
        if (selection.Role != LocalRole.Alternate || GuestFailureReason(reason) == null) return;
        lock (_gate)
        {
            if (_heartbeatStopped || _rideRulesSuspended || !ClientAccessAllowed ||
                Host.GameSeats.ReadPresenceRide(selection)?.Execution != ride.Execution) return;
            _guestFailures[selection.Seat] = new(ride.Ride, ride.Execution, ride.Lease, reason);
            QueueAssignmentWork(selection);
        }
        CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat, "上报小号失败", GuestFailureReason(reason)!,
            $"车次 {ride.Ride:N}");
    }

    private static string? GuestFailureReason(string? code) => code switch
    {
        "guest-start-failed" => "小号启动失败",
        "guest-route-failed" => "小号已入场，执行占位失败",
        "guest-executor-failed" => "小号入场前执行失败",
        "guest-template-unavailable" => "小号未能取得房主昵称截图",
        _ => null
    };

    private async Task FlushGuestFailureAsync(CoopSelection selection, Profile profile, CoopPresenceRide? ride,
        Func<bool> current, CancellationToken ct)
    {
        if (!_guestFailures.TryGetValue(selection.Seat, out var pending)) return;
        if (ride == null || ride.Execution != pending.Execution || ride.Ride != pending.Ride ||
            ride.Lease != pending.Lease || IsHostInterrupted(selection, ride.Ride) ||
            ReadSlot(selection)?.GuestRelease?.AttemptId == ride.Ride)
        {
            _guestFailures.TryRemove(new(selection.Seat, pending));
            return;
        }
        bool Authorized() => current() && IsAuthorized(selection) && HasUniqueSessionBinding(selection) &&
            ReadSlot(selection) is { Online: { OperatorStopped: false, TerminalReason: null } online } &&
            online.CommandId == ride.OnlineCommand && online.Lease == ride.Lease &&
            !HasPushedRideFailure(ride.Ride) && !IsHostInterrupted(selection, ride.Ride);
        if (!Authorized()) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var observer = new NativeSeatObservation(this, selection, profile, ride, Authorized);
        if (await observer.SendObservationAsync(pending.Reason, null, timeout.Token).ConfigureAwait(false) != null)
            _guestFailures.TryRemove(new(selection.Seat, pending));
    }

    private async Task<bool> HandleGuestFailureAsync(CoopSelection selection, Profile profile, CoopPresenceRide? ride,
        Func<bool> current, CancellationToken ct)
    {
        if (selection.Role != LocalRole.Main ||
            !_pushedAssignments.TryGetValue(selection.Seat, out var notice) || !notice.HostInterrupted ||
            GuestFailureReason(notice.GuestFailure) is not { } reason || notice.FailedGuest == Guid.Empty ||
            notice.FailedGuest == selection.Seat) return false;
        var active = ride?.Lease == notice.LeaseId ? ride : null;
        if (active != null && (active.Ride != notice.RideId || active.LocalAccountId != profile.LocalAccountId ||
            !active.Members.IsDefaultOrEmpty && !active.Members.Any(m => !m.Host && m.Seat == notice.FailedGuest))) return false;
        bool OwnsLease() => current() && IsAuthorized(selection) && HasUniqueSessionBinding(selection) &&
            _pushedAssignments.TryGetValue(selection.Seat, out var latest) && latest == notice &&
            ReadSlot(selection) is { Online: { OperatorStopped: false, TerminalReason: null } online } &&
            online.Lease == notice.LeaseId && (active == null || active.OnlineCommand == online.CommandId &&
            Host.GameSeats.ReadPresenceRide(selection)?.Execution == active.Execution);
        if (!OwnsLease()) return false;
        // This assignment may have been canceled before the host even reserved it.
        if (active?.DispatchedAt != null && !await StopRideApplicationAsync(selection, profile, active, OwnsLease,
            ct, prohibition: true, guestFailed: true).ConfigureAwait(false)) return true;
        var gate = RoleGate(selection);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!OwnsLease() || ReadSlot(selection)?.Online is not { } online) return true;
            if (active != null) ForgetHostRuntime(selection, active);
            var uid = active == null || active.Members.IsDefaultOrEmpty ? null :
                active.Members.FirstOrDefault(m => m.Seat == notice.FailedGuest)?.Uid;
            CoopModuleActivity.Write(profile.LocalAccountId, selection.Seat, "小号失败，结束等待", reason,
                $"车次 {notice.RideId:N}" + (uid == null ? "" : $" · 小号 UID {uid}"));
            await BeginRosterResumeLockedAsync(selection, profile, online.CommandId, notice.RideId,
                active?.Execution ?? notice.LeaseId, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
        return true;
    }

    private readonly ConcurrentDictionary<Guid, (Guid Ride, int Position, long Admission)> _boundEntries = new();

    private bool IsHostInterrupted(CoopSelection selection, Guid ride) =>
        _pushedAssignments.TryGetValue(selection.Seat, out var notice) && notice.RideId == ride && notice.HostInterrupted;

    private ImmutableArray<CoopGameMember> ReadRideMembers(CoopSelection selection, CoopPresenceRide ride)
    {
        if (!ride.Members.IsDefaultOrEmpty) return ride.Members;
        return _verifiedAssignments.TryGetValue(selection.Seat, out var assignment) && assignment.RideId == ride.Ride &&
            assignment.LeaseId == ride.Lease && assignment.Members is { } members ? ToGameMembers(members) : [];
    }

    private static ImmutableArray<CoopGameMember> ToGameMembers(CoopRideMember[] members) =>
        members.Select(member => new CoopGameMember(member.Seat, member.Uid, member.Position == 1)).ToImmutableArray();

    internal bool TrySuspendRideRules()
    {
        lock (_gate)
        {
            if (_heartbeatStopped || !_leaseHeartbeatPending.IsCompleted || !_heartbeatPending.IsCompleted ||
                _pushWork.Values.Any(work => !work.IsCompleted) ||
                _prohibitionWork.Values.Any(work => !work.IsCompleted) ||
                _hostedRideChecks.Values.Any(check => !check.Result.IsCompleted)) return false;
            _rideRulesSuspended = true;
            return true;
        }
    }

    internal void ResumeRideRules()
    {
        lock (_gate) _rideRulesSuspended = false;
        QueueHeartbeat();
    }

    internal async Task<bool> ConfirmAssignmentAsync(CoopSelection selection, CancellationToken ct)
    {
        selection = CurrentLeaseRole(selection);
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct, _heartbeatLife.Token);
        var token = life.Token;
        if (selection.Role != LocalRole.Main || Find(selection) is not { } profile || !HasLaunchProfile(profile) ||
            ReadLease(selection) is not { } lease) return false;
        var gate = WriteGate(selection);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Find(selection) != profile || ReadLease(selection)?.LeaseId != lease.LeaseId) return false;
            return _pushedAssignments.TryGetValue(selection.Seat, out var notice) && notice.LeaseId == lease.LeaseId;
        }
        finally { gate.Release(); }
    }

    private async Task<bool> MaintainAssignmentAsync(CoopSelection selection, CancellationToken ct, bool pushed = false)
    {
        if (ReadSlot(selection) is { Selection: var rideSelection, PresenceRide: { } ride } &&
            (HasPushedRideFailure(ride.Ride) || ReadVerifiedRideFailure(rideSelection, ride) != null)) selection = rideSelection;
        var gate = _assignmentGates.GetOrAdd(selection.Seat, static _ => new SemaphoreSlim(1, 1));
        if (!pushed && !await gate.WaitAsync(0, ct).ConfigureAwait(false)) return false;
        if (pushed) await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool waiting = await MaintainVerifiedAssignmentAsync(selection, ct, reconcile: !pushed).ConfigureAwait(false);
            if (!pushed) await MaintainRideOutcomesAsync(selection, ct).ConfigureAwait(false);
            return waiting;
        }
        finally { gate.Release(); }
    }

    private async Task<bool> MaintainVerifiedAssignmentAsync(CoopSelection selection, CancellationToken ct, bool reconcile)
    {
        if (!ClientAccessAllowed || _rideRules is not { } rules || Find(selection) is not { } profile ||
            !HasLaunchProfile(profile, selection.Role)) return false;
        var clientSession = RemoteLink.CoopOwnerSession;
        bool SameProfile() => ClientAccessAllowed && ReferenceEquals(clientSession, RemoteLink.CoopOwnerSession) &&
            !ct.IsCancellationRequested && !_heartbeatLife.IsCancellationRequested && Find(selection) == profile &&
            ReadSlot(selection) is { Canceled: false } slot && slot.Selection.Role == selection.Role && HasLaunchProfile(profile, selection.Role);

        try
        {
            var ride = Host.GameSeats.ReadPresenceRide(selection);
            if (await HandleGuestFailureAsync(selection, profile, ride, SameProfile, ct).ConfigureAwait(false)) return false;
            if (selection.Role == LocalRole.Alternate)
                await FlushGuestFailureAsync(selection, profile, ride, SameProfile, ct).ConfigureAwait(false);
            if (ride != null && await MaintainVerifiedRideFailureAsync(selection, profile, ride, ct).ConfigureAwait(false)) return false;
            if (await ReconcilePushedTerminationAsync(selection, ct).ConfigureAwait(false) || !SameProfile()) return false;
            NativeSeatObservation? observation = null;
            if (ride is { DispatchedAt: not null } currentRide && currentRide.LocalAccountId == profile.LocalAccountId &&
                currentRide.GroupName == LaunchGroup(profile, selection.Role) && ReadLease(selection)?.LeaseId == currentRide.Lease &&
                !IsHostInterrupted(selection, currentRide.Ride))
            {
                observation = new(this, selection, profile, currentRide,
                    () => SameProfile() && ReadLease(selection)?.LeaseId == currentRide.Lease, reconcile);
                if ((await observation.ReadAsync(ct).ConfigureAwait(false)).Prohibition is { } prohibition)
                {
                    await observation.ReportProhibitionAsync(prohibition.Sequence, ct).ConfigureAwait(false);
                    await MaintainVerifiedRideFailureAsync(selection, profile, currentRide, ct).ConfigureAwait(false);
                    return false;
                }
            }
            // Cancellation can reach a staggered guest before it ever received a launch order.
            if (selection.Role == LocalRole.Alternate && _pushedAssignments.TryGetValue(selection.Seat, out var canceled) &&
                canceled.HostInterrupted && ReadLease(selection)?.LeaseId == canceled.LeaseId && ride?.Ride != canceled.RideId)
            {
                if (ReadSlot(selection)?.HasPendingPresenceGuestRelease == true) return false;
                ride = Host.GameSeats.ReservePresenceRide(selection, canceled.RideId, canceled.LeaseId,
                    profile.LocalAccountId!, LaunchGroup(profile, selection.Role), () => SameProfile() &&
                    _pushedAssignments.TryGetValue(selection.Seat, out var current) && current == canceled);
                if (ride == null) return false;
                Host.GameSeats.RecordPresenceLaunch(selection, ride, false, SameProfile);
                if (await MaintainVerifiedRideFailureAsync(selection, profile, ride, ct).ConfigureAwait(false)) return false;
            }
            if (selection.Role == LocalRole.Alternate && ride is not null && await MaintainGuestReleaseAsync(
                    selection, profile, ride, rules, SameProfile, ct).ConfigureAwait(false)) return false;

            // A new notification can arrive while this seat has a renewal in progress.
            // Wait for the write gate, then require the ordinary verified receipt.
            if (_pushedAssignments.ContainsKey(selection.Seat) &&
                ReadSlot(selection)?.Online is { Status: CoopWriteOutcome.Confirmed, RecheckRequired: true })
            {
                var renewalGate = WriteGate(selection);
                await renewalGate.WaitAsync(ct).ConfigureAwait(false);
                renewalGate.Release();
            }
            if (ReadLease(selection) is not { } lease || !SameProfile())
            {
                if (selection.Role == LocalRole.Main && ride != null && ReadSlot(selection)?.Online?.Lease != ride.Lease)
                    ForgetHostRuntime(selection, ride);
                return false;
            }
            if (_pushedAssignments.TryGetValue(selection.Seat, out var stopped) &&
                stopped.LeaseId == lease.LeaseId && stopped.HostInterrupted) return false;
            bool SameLease() => SameProfile() && ReadLease(selection)?.LeaseId == lease.LeaseId;
            Assignment? assignment = null;
            if (_pushedAssignments.TryGetValue(selection.Seat, out var notice) && notice.LeaseId == lease.LeaseId)
            {
                if (!_verifiedAssignments.TryGetValue(selection.Seat, out var cached) || cached.RideId != notice.RideId ||
                    cached.LeaseId != lease.LeaseId)
                {
                    using var response = await SendAsync(profile, "assignment", Guid.NewGuid(), lease.LeaseId, ct,
                        effectiveRole: selection.Role).ConfigureAwait(false);
                    if (response.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.Gone &&
                        SameLease() && ReadSlot(selection)?.Online is { } previous)
                        await Host.ReconcileOnlineAsync(selection, previous.CommandId, SameProfile, ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode || !SameLease()) return false;
                    cached = await ReadAssignmentAsync(response, profile, selection.Role, lease.LeaseId, ct).ConfigureAwait(false);
                    if (cached == null || cached.RideId != notice.RideId) return false;
                    _verifiedAssignments[selection.Seat] = cached;
                }
                assignment = cached;
            }
            if (selection.Role == LocalRole.Main && ride?.Lease == lease.LeaseId &&
                assignment?.RideId != ride.Ride &&
                Host.GameSeats.ReadHost(selection) is { } pending && pending.AttemptId == ride.Ride && pending.Unsent.Length > 0)
                await FlushHostReleasesAsync(selection, profile, ride, pending, SameLease, ct).ConfigureAwait(false);
            if (assignment is not { Members: { } members })
            {
                if (selection.Role == LocalRole.Main && ride?.Lease == lease.LeaseId && _assignmentStreamReady &&
                    !_pushedAssignments.ContainsKey(selection.Seat) && ReadSlot(selection)?.Online is { } previous)
                    await Host.ReconcileOnlineAsync(selection, previous.CommandId, SameProfile, ct).ConfigureAwait(false);
                return _assignmentStreamReady && SameLease();
            }
            if (!SameLease()) return false;
            if (ride?.Ride != assignment.RideId)
            {
                // A new launch still needs a confirmed lease. Hold the write gate only
                // while reserving and handing off the task, never during game startup.
                var dispatchGate = WriteGate(selection);
                await dispatchGate.WaitAsync(ct).ConfigureAwait(false);
                Task<bool>? launch = null;
                CoopPresenceRide reserved;
                try
                {
                    bool AssignmentCurrent() => SameProfile() && HasUniqueSessionBinding(selection) &&
                        _pushedAssignments.TryGetValue(selection.Seat, out var current) &&
                        current.RideId == assignment.RideId && current.LeaseId == lease.LeaseId && !current.HostInterrupted &&
                        (!_pushedTerminations.TryGetValue(selection.Seat, out var terminal) || terminal.LeaseId != lease.LeaseId) &&
                        !HasPushedRideFailure(assignment.RideId);
                    if (!AssignmentCurrent() || !SameLease()) return false;
                    ride = Host.GameSeats.ReservePresenceRide(selection, assignment.RideId, lease.LeaseId,
                        profile.LocalAccountId!, LaunchGroup(profile, selection.Role), () => AssignmentCurrent() && SameLease(),
                        members.Single(member => member.Position == 1).Uid, ToGameMembers(members));
                    if (ride is null) return false;
                    reserved = ride;
                    var receivedAt = _clock.GetUtcNow();
                    long? delayMs = assignment.DepartedAt is { } departed && departed <= receivedAt && departed >= receivedAt.AddHours(-3)
                        ? (long)(receivedAt - departed).TotalMilliseconds : null;
                    bool CanContinue() => AssignmentCurrent() && Host.MayContinuePresenceRide(selection, reserved);
                    void MarkDispatched()
                    {
                        if (!Host.GameSeats.MarkPresenceDispatch(selection, reserved, CanContinue))
                            throw new InvalidOperationException("无法记录当前配置组的发车时间。");
                    }
                    if (AssignmentCurrent() && SameLease())
                        launch = rules.LaunchAsync(new(reserved.LocalAccountId, reserved.GroupName, reserved.Ride, selection.Seat,
                            members, delayMs, MarkDispatched)
                        {
                            ReportGuestFailure = reason =>
                            {
                                if (CanContinue()) QueueGuestFailure(selection, reserved, reason);
                            }
                        }, CanContinue, ct);
                }
                finally { dispatchGate.Release(); }
                bool accepted = launch != null && await launch.ConfigureAwait(false);
                Host.GameSeats.RecordPresenceLaunch(selection, reserved, accepted, SameProfile);
                ride = Host.GameSeats.ReadPresenceRide(selection);
                observation = null;
                ApplicationLog.Write("app", $"feature=coop_presence ride={reserved.Ride:N} launch={(accepted ? "accepted" : "unconfirmed")}");
            }
            if (ride == null || ride.Ride != assignment.RideId || ride.Lease != lease.LeaseId ||
                ride.LocalAccountId != profile.LocalAccountId || ride.GroupName != LaunchGroup(profile, selection.Role)) return false;
            if (ride.DispatchedAt.HasValue || IsHostInterrupted(selection, ride.Ride))
            {
                observation ??= new(this, selection, profile, ride, SameLease, reconcile);
                var evidence = await observation.ReadAsync(ct).ConfigureAwait(false);
                if (evidence.Prohibition is { } prohibition)
                {
                    await observation.ReportProhibitionAsync(prohibition.Sequence, ct).ConfigureAwait(false);
                    await MaintainVerifiedRideFailureAsync(selection, profile, ride, ct).ConfigureAwait(false);
                    return false;
                }
                if (selection.Role == LocalRole.Main)
                {
                    if (evidence.HostReturned || !evidence.GroupEnded && !observation.HostRuntimeEnded)
                        await MaintainHostReleaseAsync(selection, profile, ride, members, SameLease, ct).ConfigureAwait(false);
                }
                await rules.ObserveSeatAsync(observation, ct).ConfigureAwait(false);
                return false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or CryptographicException or
            OperationCanceledException or InvalidOperationException or UnauthorizedAccessException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence ride_poll=unknown error={ex.GetType().Name}");
        }
        return false;
    }

    private OnlineReceipt? ReadLease(CoopSelection selection) => ReadSlot(selection)?.Online is { } online
        ? Host.ReadVerifiedOnline(selection, online.CommandId) : null;

    private static bool HasLaunchProfile(Profile profile, LocalRole? role = null) => !string.IsNullOrWhiteSpace(profile.LocalAccountId) &&
        !string.IsNullOrWhiteSpace(LaunchGroup(profile, role ?? (profile.Main ? LocalRole.Main : LocalRole.Alternate))) && AccountScope.Accounts().Any(account =>
            account.Id == profile.LocalAccountId && AccountScope.UsesLocalDelivery(account));

    private async Task<Assignment?> ReadAssignmentAsync(HttpResponseMessage response, Profile profile, LocalRole role, Guid lease, CancellationToken ct)
    {
        var value = await response.Content.ReadFromJsonAsync<Assignment>(ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        if (value is not { Members.Length: 4 } || value.RideId == Guid.Empty || value.Seat != profile.Seat ||
            value.LeaseId != lease || value.ExpiresAt <= now || value.ExpiresAt > now + MaxLease ||
            value.Members.Any(member => member is null || member.Seat == Guid.Empty || !ValidUid(member.Uid) ||
                string.IsNullOrWhiteSpace(member.Name) || member.Name.Length > 40 || member.Name.Any(char.IsControl)) ||
            value.Members.Select(member => member.Seat).Distinct().Count() != 4 ||
            value.Members.Select(member => member.Uid).Distinct(StringComparer.Ordinal).Count() != 4 ||
            !value.Members.Select(member => member.Position).Order().SequenceEqual([1, 2, 3, 4])) return null;
        var own = value.Members.SingleOrDefault(member => member.Seat == profile.Seat);
        bool main = role == LocalRole.Main;
        if (main && value.Members.Any(member => member.Position != 1 &&
            CoopRoleImage.Preview(member.NameImageBase64) == null)) return null;
        return own != null && own.Uid == profile.Uid && own.Name == profile.Name && (own.Position == 1) == main
            ? value : null;
    }

    private static bool ValidUid(string? uid) => uid is { Length: >= 9 and <= 10 } && uid[0] != '0' && uid.All(char.IsAsciiDigit);

    private async Task MaintainHostReleaseAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
        CoopRideMember[] members, Func<bool> isCurrent, CancellationToken ct)
    {
        var account = AccountScope.Accounts().FirstOrDefault(value => value.Id == ride.LocalAccountId && AccountScope.UsesLocalDelivery(value));
        var until = ride.StartedAt.AddHours(3);
        if (account is null || _clock.GetUtcNow() >= until || !isCurrent()) return;
        var attempt = new CoopGameRosterBinding(ride.Ride, ride.Ride, members.Select(member =>
            new CoopGameMember(member.Seat, member.Uid, member.Position == 1)).ToImmutableArray());
        var evidence = await CoopGameLogReader.RefreshHostAsync(Host.GameSeats, selection, attempt,
            new(ride.Ride, ride.Execution, ride.StartedAt.AddSeconds(-1), until), LanAgentLogs.RecordAccountFor(account), isCurrent, ct)
            .ConfigureAwait(false);
        if (evidence is null) return;
        await FlushHostReleasesAsync(selection, profile, ride, evidence, isCurrent, ct).ConfigureAwait(false);
        foreach (var guest in evidence.Guests)
            await BindEntryAsync(profile, ride, guest.Seat, guest.Uid, guest.Position, guest.Sequence, evidence.Sequence, isCurrent, ct)
                .ConfigureAwait(false);
    }

    private async Task FlushHostReleasesAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
        CoopHostSeatState evidence, Func<bool> isCurrent, CancellationToken ct)
    {
        foreach (var release in evidence.Unsent)
        {
            if (!isCurrent()) return;
            if (evidence.Guests.Any(guest => guest.Seat == release.GuestSeat && guest.Sequence > release.AdmissionSequence))
            {
                Host.GameSeats.AcknowledgeHostRelease(selection, ride.Ride, release.EventId, isCurrent);
                continue;
            }
            if (release.KickObservation is not { } observed) continue;
            await BindEntryAsync(profile, ride, release.GuestSeat, release.GuestUid,
                release.Position, release.AdmissionSequence, observed, isCurrent, ct).ConfigureAwait(false);
            if (!isCurrent()) return;
            using var result = await SendAsync(profile, "release", release.EventId, ride.Lease, ct, ride.Ride,
                release.GuestSeat, release.GuestUid, release.Position, release.AdmissionSequence).ConfigureAwait(false);
            if (result.IsSuccessStatusCode && await result.Content.ReadFromJsonAsync<Release>(ct).ConfigureAwait(false) is { } receipt &&
                receipt.RideId == ride.Ride && receipt.EventId == release.EventId && receipt.RecipientSeat == release.GuestSeat &&
                receipt.RecipientUid == release.GuestUid && receipt.Position == release.Position &&
                receipt.AdmissionSequence == release.AdmissionSequence)
                Host.GameSeats.AcknowledgeHostRelease(selection, ride.Ride, release.EventId, isCurrent);
        }
    }

    private async Task<bool> BindEntryAsync(Profile profile, CoopPresenceRide ride, Guid guest, string uid, int position,
        long sequence, long observation, Func<bool> isCurrent, CancellationToken ct)
    {
        var admission = (ride.Ride, position, sequence);
        if (_boundEntries.TryGetValue(guest, out var known) && known == admission) return true;
        if (!isCurrent()) return false;
        var material = string.Create(CultureInfo.InvariantCulture, $"entry:{ride.Ride:N}:{guest:N}:{position}:{sequence}:{observation}");
        var command = new Guid(SHA256.HashData(Encoding.ASCII.GetBytes(material)).AsSpan(0, 16));
        using var result = await SendAsync(profile, "bind-entry", command, ride.Lease, ct, ride.Ride, guest, uid, position, sequence, observation)
            .ConfigureAwait(false);
        if (!result.IsSuccessStatusCode || !isCurrent()) return false;
        _boundEntries[guest] = admission;
        return true;
    }

    private async Task<bool> MaintainGuestReleaseAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
        ICoopRideRules rules, Func<bool> isCurrent, CancellationToken ct)
    {
        if (!isCurrent() || ride.LocalAccountId != profile.LocalAccountId ||
            ride.GroupName != LaunchGroup(profile, selection.Role)) return false;
        if (_clock.GetUtcNow() >= ride.StartedAt + CoopGameSeatLedger.OutcomeEvidenceWindow)
        {
            if (Host.GameSeats.ReadDueGuestRelease(selection, ride.Ride) is { } expired)
                Host.GameSeats.CloseGuestRelease(selection, ride.Ride, expired.EventId, isCurrent);
            return false;
        }
        if (ReadSlot(selection)?.GuestRelease?.AttemptId != ride.Ride)
        {
            using var result = await SendAsync(profile, "release-status", Guid.NewGuid(), ride.Lease, ct, ride.Ride,
                effectiveRole: selection.Role).ConfigureAwait(false);
            if (!result.IsSuccessStatusCode) return false;
            var receipt = await result.Content.ReadFromJsonAsync<Release>(ct).ConfigureAwait(false);
            if (receipt == null || receipt.RideId != ride.Ride || receipt.RecipientSeat != selection.Seat || receipt.RecipientUid != profile.Uid)
                return false;
            bool hostInterrupted = receipt.HostInterrupted || IsHostInterrupted(selection, ride.Ride) ||
                ReadVerifiedRideFailure(selection, ride) != null;
            bool forced = receipt.Forced || receipt.RequeueAt.HasValue;
            if (forced && receipt.GuestFailure is ("guest-start-failed" or "guest-executor-failed" or "guest-route-failed") &&
                isCurrent() && ReadSlot(selection)?.Online?.Lease == ride.Lease)
                RecordGuestResult(selection, profile, ride.Ride, success: false);
            var release = new CoopGameRelease(receipt.RideId, receipt.EventId,
                receipt.RecipientSeat, receipt.RecipientUid, receipt.Position, receipt.AdmissionSequence)
                { Forced = forced, HostInterrupted = forced && hostInterrupted };
            DateTimeOffset? requeueAt = receipt.RequeueAt ?? (forced ? _clock.GetUtcNow() : null);
            if (Host.GameSeats.ReceiveGuestRelease(selection, ride.Ride, profile.Uid, release, isCurrent, requeueAt))
                CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat, "释放席位",
                    forced ? "服务端已确认异常释放" : "已收到服务端确认",
                    $"车次标识 {ride.Ride:N}");
        }
        if (Host.GameSeats.ReadDueGuestRelease(selection, ride.Ride) is not { } due)
            return ReadSlot(selection)?.HasPendingPresenceGuestRelease == true;
        bool OwnsRelease()
        {
            var slot = ReadSlot(selection);
            return CoopGameSeatLedger.OwnsReleasedPresenceRide(slot, ride) ||
                slot?.Online?.CommandId == due.EventId;
        }
        if (!OwnsRelease())
        {
            Host.GameSeats.CloseGuestRelease(selection, ride.Ride, due.EventId, () => isCurrent() && !OwnsRelease());
            return false;
        }
        if (due.Forced && ride.DispatchedAt.HasValue && ReadSlot(selection)?.Online?.CommandId != due.EventId &&
            ReadVerifiedRideFailure(selection, ride)?.Stopped != true &&
            !await StopRideApplicationAsync(selection, profile, ride, () => isCurrent() &&
                Host.GameSeats.ReadDueGuestRelease(selection, ride.Ride)?.EventId == due.EventId &&
                CoopGameSeatLedger.OwnsReleasedPresenceRide(ReadSlot(selection), ride), ct).ConfigureAwait(false)) return true;
        await rules.CompleteReleasedSeatAsync(new ReleasedSeat(this, selection, profile, ride, due, isCurrent), ct)
            .ConfigureAwait(false);
        return true;
    }

    private sealed class ReleasedSeat(CoopPresenceAccess access, CoopSelection selection, Profile profile,
        CoopPresenceRide ride, CoopGameRelease release, Func<bool> current) : ICoopReleasedSeat
    {
        public Guid RideId => ride.Ride;
        public Guid SeatId => selection.Seat;
        public bool IsCurrent => current() &&
            access.Host.GameSeats.ReadDueGuestRelease(selection, ride.Ride)?.EventId == release.EventId &&
            (CoopGameSeatLedger.OwnsReleasedPresenceRide(access.ReadSlot(selection), ride) ||
             access.ReadSlot(selection)?.Online?.CommandId == release.EventId);
        private bool WindowAllowsGuestRequeue => access.RoleWindow(profile) is { } window &&
            LocalNow is var now && window.RoleAt(now) == LocalRole.Alternate &&
            !access.RoleWindowManuallyStopped(profile, window, now) && access.GuestWindowBlock(profile, now) == null;
        public bool IsMain => profile.Main && !WindowAllowsGuestRequeue;
        public CoopAlternateScheduleSettings Settings
        {
            get
            {
                if (access.ReadAlternatePlan(profile).Failures?.Paused == true)
                    return new(false, default, false, null, 0, false, false);
                if (WindowAllowsGuestRequeue) return new(false, default, true, null, 0, false, false);
                var settings = access.AlternateSettings(selection, profile);
                return release.HostInterrupted ? settings with { Requeue = true } : settings;
            }
        }
        public DateTime LocalNow => access._clock.GetLocalNow().DateTime;

        public async Task<CoopReleasedSeatState> ReconcileAsync(CancellationToken ct)
        {
            var gate = access.WriteGate(selection);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!IsCurrent || access.ReadSlot(selection)?.Online is not { } online)
                    return CoopReleasedSeatState.Waiting;
                if (online.CommandId == release.EventId)
                    return access.Host.ReadOnline(selection, release.EventId) switch
                    {
                        CoopWriteOutcome.Confirmed => CoopReleasedSeatState.Joined,
                        CoopWriteOutcome.Rejected => CoopReleasedSeatState.JoinRejected,
                        CoopWriteOutcome.Denied => CoopReleasedSeatState.Closed,
                        _ => CoopReleasedSeatState.Waiting
                    };

                if (online.Status == CoopWriteOutcome.Rejected) return CoopReleasedSeatState.Ready;
                if (online.Lease != ride.Lease || !access.Host.RequireOnlineReadback(selection, online.CommandId) || !IsCurrent)
                    return CoopReleasedSeatState.Waiting;
                using var reply = await access.SendAsync(profile, "offline", OfflineReleaseCommand(release.EventId), ride.Lease, ct,
                    effectiveRole: selection.Role).ConfigureAwait(false);
                if (!reply.IsSuccessStatusCode && reply.StatusCode is not (System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.Gone))
                    return CoopReleasedSeatState.Waiting;
                return await access.Host.ReconcileOnlineAsync(selection, online.CommandId, () => IsCurrent, ct).ConfigureAwait(false)
                    == CoopWriteOutcome.Rejected ? CoopReleasedSeatState.Ready : CoopReleasedSeatState.Waiting;
            }
            finally { gate.Release(); }
        }

        public async Task<bool> JoinAsync(Func<bool> authorized, CancellationToken ct) =>
            await access.JoinScheduledOnlineAsync(selection, release.EventId, () => IsCurrent && authorized(), ct).ConfigureAwait(false)
                == CoopWriteOutcome.Confirmed && access.Host.ReadVerifiedOnline(selection, release.EventId) != null;

        public Task FinishOfflineAsync(CancellationToken ct) =>
            access.ReadSlot(selection)?.Online is { Status: CoopWriteOutcome.Rejected } offline
                ? access.FinishAlternateOfflineAsync(selection, profile, offline.CommandId, release.EventId, ct, !release.Forced)
                : Task.CompletedTask;

        public void RememberRequeue() => access.RememberAlternateRequeue(selection, profile, release.EventId);
        public void Close() => access.Host.GameSeats.CloseGuestRelease(selection, ride.Ride, release.EventId, () => IsCurrent);
    }

    private void RememberAlternateRequeue(CoopSelection selection, Profile profile, Guid command)
    {
        if (profile.Main) return;
        var plan = ReadAlternatePlan(profile);
        if (plan.Schedule is { Enabled: true } settings)
            ReplaceAlternatePlan(selection, profile, plan, plan with
            {
                StartedDay = settings.ScheduledDay(_clock.GetLocalNow().DateTime) ?? plan.StartedDay,
                ScheduleOnlineCommand = command
            });
    }

    private static Guid OfflineReleaseCommand(Guid eventId) =>
        new(SHA256.HashData(Encoding.ASCII.GetBytes($"release-offline:{eventId:N}")).AsSpan(0, 16));
}
