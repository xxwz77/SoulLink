using System;
using System.Collections.Concurrent;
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
    private readonly ConcurrentDictionary<string, CoopPresenceRide> _localHosts = new(StringComparer.Ordinal);

    private void OnHostRuntimeChanged(LocalAccountState state)
    {
        if (!_localHosts.TryGetValue(state.AccountId, out var ride) || ride.DispatchedAt is not { } dispatched) return;
        if (HostRuntimeEnded(state, ride, dispatched, _clock) ||
            state.StoppedAt.ToUniversalTime() > dispatched.UtcDateTime &&
            string.Equals(state.LastGroup, ride.GroupName, StringComparison.OrdinalIgnoreCase))
            QueueHeartbeat();
    }

    private static bool HostRuntimeEnded(LocalAccountState state, CoopPresenceRide ride, DateTimeOffset dispatched, TimeProvider clock)
    {
        if (!state.LocalRuntimeSource || state.UpdatedAt.ToUniversalTime() < dispatched.UtcDateTime ||
            clock.GetLocalNow().DateTime - state.UpdatedAt > TimeSpan.FromSeconds(5)) return false;
        if (state.GroupRunning && !string.Equals(state.CurrentGroup, ride.GroupName, StringComparison.OrdinalIgnoreCase) &&
            state.CurrentGroupAt.ToUniversalTime() > dispatched.UtcDateTime) return true;
        return !state.HasSession || state.SessionState.StartsWith("Disc", StringComparison.OrdinalIgnoreCase) ||
            !state.BgiRunning && clock.GetUtcNow() - dispatched >= TimeSpan.FromSeconds(45);
    }

    private sealed record NativeSeatReceipt(Guid RideId, Guid Seat, string Observation, bool MayClose, bool TimeoutDue);

    private sealed class NativeSeatObservation(CoopPresenceAccess access, CoopSelection selection, Profile profile,
        CoopPresenceRide ride, Func<bool> current) : ICoopSeatObservation
    {
        private bool _mayClose, _rosterCanceled;
        private BgiCoopHostFailure _hostFailure;
        public bool IsHost => selection.Role == LocalRole.Main;
        public bool HostInterrupted => access.IsHostInterrupted(selection, ride.Ride);
        public bool CloseAfterPositioned => !IsHost && access.AlternateSettings(selection, profile).CloseBgiOnAdmission;
        public bool HostRuntimeEnded
        {
            get
            {
                return IsHost && ride.DispatchedAt is { } dispatched && IsCurrent() &&
                    AccountStateCenter.Get(ride.LocalAccountId) is { } state &&
                    CoopPresenceAccess.HostRuntimeEnded(state, ride, dispatched, access._clock);
            }
        }

        private bool IsCurrent() => current() && access.Host.GameSeats.ReadPresenceRide(selection)?.Execution == ride.Execution &&
            access.ReadSlot(selection)?.GuestRelease?.AttemptId != ride.Ride;

        public async Task<BgiCoopSeatEvidence> ReadAsync(CancellationToken ct)
        {
            if (!IsCurrent() || ride.DispatchedAt is not { } dispatched || ride.HostUid is not { } hostUid ||
                access._clock.GetUtcNow() - dispatched >= TimeSpan.FromHours(3)) return default;
            var account = AccountScope.Accounts().SingleOrDefault(a => a.Id == ride.LocalAccountId && AccountScope.UsesLocalDelivery(a));
            if (account == null) return default;
            var evidence = await RunRecordStore.ReadNativeCoopSeatAsync(LanAgentLogs.RecordAccountFor(account),
                ride.GroupName, hostUid, dispatched, dispatched.AddHours(3), ct).ConfigureAwait(false);
            _rosterCanceled = IsHost && evidence.RosterCanceled;
            _hostFailure = IsHost ? evidence.HostFailure : BgiCoopHostFailure.None;
            if (IsHost && evidence.ConfirmedHostKicks != 0 &&
                await SendObservationAsync("host-positioned", null, ct).ConfigureAwait(false) != null)
            {
                for (int position = 2; position <= 4; position++)
                    if ((evidence.ConfirmedHostKicks & (1 << position)) != 0)
                        await SendObservationAsync($"host-kicked-{position}", null, ct).ConfigureAwait(false);
            }
            return evidence;
        }

        public async Task<bool> ReportAsync(string observation, int? position, CancellationToken ct)
        {
            if (_rosterCanceled && observation == "host-stopped")
            {
                await CancelRosterAsync(ct).ConfigureAwait(false);
                return false;
            }
            if (_hostFailure != BgiCoopHostFailure.None && observation == "host-stopped" && IsCurrent() && !HostInterrupted &&
                access.ReadSlot(selection) is { Canceled: false } &&
                access._clock.GetUtcNow() - ride.StartedAt < CoopGameSeatLedger.OutcomeEvidenceWindow)
            {
                string reason = _hostFailure == BgiCoopHostFailure.Group ? "group-failed" : "script-failed";
                if (!access.QueueHostFailure(selection, profile, ride, reason, () =>
                    !ct.IsCancellationRequested && IsCurrent() && !HostInterrupted))
                    return false;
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
            var receipt = await SendObservationAsync(observation, position, ct).ConfigureAwait(false);
            if (receipt != null && _hostFailure != BgiCoopHostFailure.None && observation == "host-stopped" &&
                access.ReadSlot(selection) is { Canceled: false, Online: { } online } && online.Lease == ride.Lease)
                await access.Host.ReconcileOnlineAsync(selection, online.CommandId, () =>
                    !ct.IsCancellationRequested && access.IsAuthorized(selection) && access.Find(selection) == profile &&
                    access.ReadSlot(selection) is { Canceled: false, Online: { } latest, PresenceRide: { } currentRide } &&
                    currentRide.Execution == ride.Execution && latest.CommandId == online.CommandId && latest.Lease == ride.Lease, ct)
                    .ConfigureAwait(false);
            _mayClose = observation is ("guest-holding" or "guest-positioned") && receipt?.MayClose == true;
            return _mayClose;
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
                if (!Authorized() || !IsCurrent() ||
                    !await access.OfflineAsync(selection, ct, Authorized, online.CommandId, Command("release")).ConfigureAwait(false)) return;
                if (!Authorized() || access.ReadSlot(selection)?.Online?.CommandId != online.CommandId) return;
                var result = await access.JoinWithConfiguredRoleAsync(selection, Command("renew"), Authorized, ct).ConfigureAwait(false);
                CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat, "队友未齐，取消发车",
                    result == CoopWriteOutcome.Confirmed ? "已重新等车" : "重新上线待核实", $"车次 {ride.Ride:N}");
            }
            finally { gate.Release(); }
        }

        // Legacy modules can still load, but the service now settles occupied seats directly.
        public Task<bool> IsHoldingTimeoutDueAsync(TimeSpan minimumRideAge, CancellationToken ct) => Task.FromResult(false);

        private async Task<NativeSeatReceipt?> SendObservationAsync(string observation, int? position, CancellationToken ct)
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
            if (observation is "host-stopped" or "host-returned")
                access._localHosts.TryRemove(ride.LocalAccountId, out _);
            return receipt;
        }

        public Task CloseBetterGiAsync(long groupStartedAtMs, CancellationToken ct) => _mayClose && IsCurrent()
            ? access.ClosePositionedBetterGiAsync(selection, profile, ride,
                DateTimeOffset.FromUnixTimeMilliseconds(groupStartedAtMs), IsCurrent, ct) : Task.CompletedTask;

        public Task<bool> CloseGameAsync(CancellationToken ct) => Task.FromResult(false);
    }
}
