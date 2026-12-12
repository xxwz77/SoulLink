using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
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
    private sealed record RideOutcomeReport(string Outcome, string Reason, long Sequence, Guid? ResponsibleSeat = null);
    private sealed record RideOutcomeReceipt(bool Ok, Guid RideId, string Outcome, string OutcomeReason, Guid? ResponsibleSeat);
    private const string NativeFailureOutcomeSource = "host_execution_failure";
    private sealed record HostedRideCheck(CoopSelection Selection, Guid Ride, Guid Execution, string HostUid, CoopOwnerHistoryScope Scope,
        DateTimeOffset RetryAt, Task<bool?> Result);
    private readonly Dictionary<Guid, HostedRideCheck> _hostedRideChecks = [];
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _rideOutcomeWrites = new();
    private readonly CoopHostFailureQueue _hostFailureQueue;

    internal bool HasFailedHostedRide(CoopSelection selection, string account, Guid command, bool refresh) =>
        ReadHostedRideFailure(selection, account, command, refresh) == true;

    internal bool? ReadHostedRideFailure(CoopSelection selection, string account, Guid command, bool refresh)
    {
        var now = _clock.GetUtcNow();
        if (Host.GameSeats.ReadSettledHostedRide(selection, command) is not { } ride ||
            ride.LocalAccountId != account || ride.CompletedOnlineCommand == command || ride.StartedAt > now ||
            now - ride.StartedAt > CoopGameSeatLedger.OutcomeEvidenceWindow || Find(selection) is not { } profile) return false;
        if (!TryReadQueuedHostFailures(profile, out var queued) || queued.Any(item => item.Matches(ride))) return null;
        if (CurrentOwnerHistoryScope() is not { } scope) return null;
        lock (_gate)
        {
            if (_heartbeatStopped || _rideRulesSuspended) return null;
            if (_hostedRideChecks.TryGetValue(selection.Seat, out var check))
            {
                if (!check.Result.IsCompleted) return null;
                if (check.Selection == selection && check.Ride == ride.Ride && check.Execution == ride.Execution &&
                    check.HostUid == profile.Uid && check.Scope == scope)
                {
                    if (check.Result.IsCompletedSuccessfully && check.Result.Result is { } failed) return failed;
                    if (now < check.RetryAt) return null;
                }
            }
            if (refresh)
                _hostedRideChecks[selection.Seat] = new(selection, ride.Ride, ride.Execution, profile.Uid, scope, now.AddSeconds(15),
                    Task.Run(() => ReadHostedRideFailureAsync(scope, selection, profile.Uid, ride, _heartbeatLife.Token)));
            return null;
        }
    }

    private async Task<bool?> ReadHostedRideFailureAsync(CoopOwnerHistoryScope scope, CoopSelection selection,
        string uid, CoopPresenceRide ride, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            string? cursor = null;
            do
            {
                var page = await ReadOwnerRideHistoryAsync(scope, "", "", cursor, allRecords: false, deadline.Token)
                    .ConfigureAwait(false);
                if (page == null || !IsAuthorized(selection)) return null;
                var record = page.Rides.SingleOrDefault(item => item.RideId == ride.Ride);
                if (record != null)
                {
                    if (!record.Members.Any(member => member.IsMine && member.Position == 1 &&
                        member.Seat == selection.Seat && member.Uid == uid)) return false;
                    return CoopMainOnlinePlan.HostedRideFailedOutcome(record.Outcome, record.OutcomeReason);
                }
                // The history is newest first. A server departure may precede local reservation.
                if (page.Rides.Any(item => item.DepartedAt < ride.StartedAt - CoopGameSeatLedger.OutcomeEvidenceWindow)) return null;
                cursor = page.NextBefore;
            } while (cursor != null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or UnauthorizedAccessException or
            CryptographicException or OperationCanceledException or InvalidOperationException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence ride={ride.Ride:N} phase=hosted_failure result=unknown error={error.GetType().Name}");
        }
        return null;
    }

    private async Task MaintainRideOutcomesAsync(CoopSelection selection, CancellationToken ct)
    {
        if (Find(selection) is not { } profile || !profile.Main && profile.RoleGeneration == Guid.Empty) return;
        bool Current() => !ct.IsCancellationRequested && Find(selection) == profile;
        var now = _clock.GetUtcNow();
        TryReadQueuedHostFailures(profile, out var queued);
        foreach (var failure in queued)
        {
            if (!Current()) return;
            try
            {
                await ReportPendingRideOutcomeAsync(selection, profile, failure.Ride, failure.Execution, failure.Lease,
                    structuredOutcome: null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or UnauthorizedAccessException or
                CryptographicException or OperationCanceledException or InvalidOperationException)
            {
                ApplicationLog.Write("app", $"feature=coop_presence ride={failure.Ride:N} phase=host_execution_failure_retry error={error.GetType().Name}");
            }
        }
        var ledgerSelection = ReadSlot(selection)?.Selection ?? selection;
        foreach (var ride in Host.GameSeats.ReadPresenceOutcomeRides(ledgerSelection))
        {
            if (!Current()) return;
            if (ride.StartedAt > now || now - ride.StartedAt > TimeSpan.FromDays(7) ||
                ride.LocalAccountId != profile.LocalAccountId || queued.Any(item => item.Matches(ride))) continue;
            var account = AccountScope.Accounts().FirstOrDefault(value => value.Id == ride.LocalAccountId && AccountScope.UsesLocalDelivery(value));
            if (account == null) continue;

            try
            {
                var evidence = await RunRecordStore.ReadCoopOutcomeAsync(LanAgentLogs.RecordAccountFor(account), ride.Ride,
                    ride.Execution, profile.Uid, ride.StartedAt.AddSeconds(-1), ride.StartedAt + CoopGameSeatLedger.OutcomeEvidenceWindow, ct)
                    .ConfigureAwait(false);
                if (evidence is not { } observed) continue;
                var outcome = new RideOutcomeReport(observed.Result.Outcome, observed.Result.Reason, observed.Result.Sequence);
                await ReportPendingRideOutcomeAsync(selection, profile, ride.Ride, ride.Execution, ride.Lease, outcome, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or UnauthorizedAccessException or
                CryptographicException or OperationCanceledException)
            {
                ApplicationLog.Write("app", $"feature=coop_presence ride={ride.Ride:N} phase=outcome error={error.GetType().Name}");
            }
        }
    }

    private bool TryReadQueuedHostFailures(Profile profile, out CoopHostFailureQueue.Evidence[] queued)
    {
        queued = [];
        if (!CoopMainOnlineKey.TryFrom(Seat(profile).Selection, out var key)) return true;
        try
        {
            queued = _hostFailureQueue.Pending(key, profile.LocalAccountId, profile.Uid);
            return true;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence phase=host_execution_failure_read error={error.GetType().Name}");
            return false;
        }
    }

    private bool QueueHostFailure(CoopSelection selection, Profile profile, CoopPresenceRide ride, string reason,
        Func<bool> authorized)
    {
        if (!CoopMainOnlineKey.TryFrom(selection, out var key) || ride.HostUid != profile.Uid ||
            ride.LocalAccountId != profile.LocalAccountId || !ride.DispatchedAt.HasValue) return false;
        bool Current() => authorized() && Find(selection) == profile &&
            ReadSlot(selection) is { Canceled: false, Online: { Status: CoopWriteOutcome.Confirmed } online, PresenceRide: { } active } &&
            active.Ride == ride.Ride && active.Execution == ride.Execution && active.Lease == ride.Lease && online.Lease == ride.Lease &&
            active.HostUid == ride.HostUid && active.StartedAt == ride.StartedAt &&
            active.CompletedOnlineCommand == Guid.Empty;
        bool AlreadyReported() => Current() && ReadSlot(selection)?.PresenceRide?.OutcomeReported == true;
        if (AlreadyReported()) return true;
        return _hostFailureQueue.Record(new(key, profile.LocalAccountId, profile.Uid,
            ride.Ride, ride.Execution, ride.Lease, ride.StartedAt, reason),
            () => Current() && !AlreadyReported()) || AlreadyReported();
    }

    private async Task ReportPendingRideOutcomeAsync(CoopSelection selection, Profile profile, Guid ride, Guid execution, Guid lease,
        RideOutcomeReport? structuredOutcome, CancellationToken ct)
    {
        var gate = _rideOutcomeWrites.GetOrAdd(selection.Seat, static _ => new(1, 1));
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            bool Current() => !ct.IsCancellationRequested && Find(selection) == profile;
            if (!Current()) return;
            var ledgerSelection = ReadSlot(selection)?.Selection ?? selection;
            var pending = Host.GameSeats.ReadPresenceOutcomeRides(ledgerSelection)
                .SingleOrDefault(candidate => candidate.Ride == ride && candidate.Execution == execution && candidate.Lease == lease &&
                    candidate.LocalAccountId == profile.LocalAccountId);
            TryReadQueuedHostFailures(profile, out var queued);
            var failure = queued
                .FirstOrDefault(item => item.Ride == ride && item.Execution == execution && item.Lease == lease);
            string source = failure == null ? "outcome" : NativeFailureOutcomeSource;
            var outcome = failure != null ? new RideOutcomeReport("failed", failure.Reason, 1) :
                pending != null ? structuredOutcome : null;
            if (outcome == null || !Current() ||
                !await ReportRideOutcomeAsync(profile, ride, execution, lease, outcome, source, ct).ConfigureAwait(false) || !Current()) return;

            ledgerSelection = ReadSlot(selection)?.Selection ?? selection;
            if (pending != null) Host.GameSeats.AcknowledgePresenceOutcome(ledgerSelection, pending, Current);
            if (failure == null) return;
            lock (_gate)
                if (_hostedRideChecks.TryGetValue(selection.Seat, out var check) && check.Ride == ride && check.Execution == execution)
                    _hostedRideChecks.Remove(selection.Seat);
            _hostFailureQueue.Acknowledge(failure);
        }
        finally { gate.Release(); }
    }

    private async Task<bool> ReportRideOutcomeAsync(Profile profile, Guid ride, Guid execution, Guid lease, RideOutcomeReport outcome,
        string source, CancellationToken ct)
    {
        string material = string.Create(CultureInfo.InvariantCulture,
            $"{source}:{ride:N}:{execution:N}:{outcome.Sequence}");
        var command = new Guid(SHA256.HashData(Encoding.ASCII.GetBytes(material)).AsSpan(0, 16));
        using var response = await SendAsync(profile, "report-outcome", command, lease, ct,
            ride, effectiveRole: LocalRole.Main, rideOutcome: outcome).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadFromJsonAsync<RideOutcomeReceipt>(ct).ConfigureAwait(false) is { Ok: true } receipt &&
                receipt.RideId == ride && receipt.Outcome == outcome.Outcome && receipt.OutcomeReason == outcome.Reason &&
                receipt.ResponsibleSeat == outcome.ResponsibleSeat;
        if (response.StatusCode != HttpStatusCode.Conflict ||
            (await response.Content.ReadFromJsonAsync<PresenceError>(ct).ConfigureAwait(false))?.Error != "outcome_already_recorded") return false;
        ApplicationLog.Write("app", $"feature=coop_presence ride={ride:N} phase={source} result=already_recorded");
        // This conflict does not identify the stored reason. A generic offline result
        // can precede the explicit failure, so retain that evidence for the retry window.
        return source != NativeFailureOutcomeSource;
    }
}
