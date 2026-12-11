using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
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
        private bool _mayClose;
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
            var receipt = await SendObservationAsync(observation, position, ct).ConfigureAwait(false);
            _mayClose = observation is ("guest-holding" or "guest-positioned") && receipt?.MayClose == true;
            return _mayClose;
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
