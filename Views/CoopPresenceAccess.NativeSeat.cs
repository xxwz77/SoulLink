using System;
using System.Linq;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    private sealed record NativeSeatReceipt(Guid RideId, Guid Seat, string Observation, bool MayClose);

    private sealed class NativeSeatObservation(CoopPresenceAccess access, CoopSelection selection, Profile profile,
        CoopPresenceRide ride, Func<bool> current) : ICoopSeatObservation
    {
        private bool _mayClose;
        public bool IsHost => selection.Role == LocalRole.Main;
        public bool CloseAfterPositioned => !IsHost && access.AlternateSettings(selection, profile).CloseBgiOnAdmission;

        private bool IsCurrent() => current() && access.Host.GameSeats.ReadPresenceRide(selection)?.Execution == ride.Execution &&
            access.ReadSlot(selection)?.GuestRelease?.AttemptId != ride.Ride;

        public async Task<BgiCoopSeatEvidence> ReadAsync(CancellationToken ct)
        {
            if (!IsCurrent() || ride.DispatchedAt is not { } dispatched || ride.HostUid is not { } hostUid ||
                access._clock.GetUtcNow() - dispatched >= TimeSpan.FromHours(3)) return default;
            var account = AccountScope.Accounts().SingleOrDefault(a => a.Id == ride.LocalAccountId && AccountScope.UsesLocalDelivery(a));
            return account == null ? default : await RunRecordStore.ReadNativeCoopSeatAsync(LanAgentLogs.RecordAccountFor(account),
                ride.GroupName, hostUid, dispatched, dispatched.AddHours(3), ct).ConfigureAwait(false);
        }

        public async Task<bool> ReportAsync(string observation, int? position, CancellationToken ct)
        {
            if (!IsCurrent()) return false;
            _mayClose = false;
            string identity = $"native-seat:{ride.Ride:N}:{selection.Seat:N}:{observation}";
            var command = new Guid(SHA256.HashData(Encoding.ASCII.GetBytes(identity)).AsSpan(0, 16));
            using var reply = await access.SendAsync(profile, "observe-seat", command, ride.Lease, ct,
                ride.Ride, position: position, effectiveRole: selection.Role, seatObservation: observation).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode || !IsCurrent() ||
                await reply.Content.ReadFromJsonAsync<NativeSeatReceipt>(ct).ConfigureAwait(false) is not { } receipt ||
                receipt.RideId != ride.Ride || receipt.Seat != selection.Seat || receipt.Observation != observation)
                return false;
            _mayClose = observation is ("guest-holding" or "guest-positioned") && receipt.MayClose;
            return _mayClose;
        }

        public Task CloseBetterGiAsync(long groupStartedAtMs, CancellationToken ct) => _mayClose && IsCurrent()
            ? access.ClosePositionedBetterGiAsync(selection, profile, ride,
                DateTimeOffset.FromUnixTimeMilliseconds(groupStartedAtMs), IsCurrent, ct) : Task.CompletedTask;
    }
}
