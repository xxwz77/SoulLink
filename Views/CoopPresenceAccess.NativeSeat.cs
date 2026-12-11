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
    private sealed record NativeSeatReceipt(Guid RideId, Guid Seat, string Observation, bool MayClose, bool TimeoutDue);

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
            var receipt = await SendObservationAsync(observation, position, ct).ConfigureAwait(false);
            _mayClose = observation is ("guest-holding" or "guest-positioned") && receipt?.MayClose == true;
            return _mayClose;
        }

        public async Task<bool> IsHoldingTimeoutDueAsync(TimeSpan minimumRideAge, CancellationToken ct) =>
            !IsHost && access._clock.GetUtcNow() - ride.StartedAt >= minimumRideAge &&
            (await SendObservationAsync("guest-timeout-status", null, ct).ConfigureAwait(false))?.TimeoutDue == true;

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
            return receipt;
        }

        public Task CloseBetterGiAsync(long groupStartedAtMs, CancellationToken ct) => _mayClose && IsCurrent()
            ? access.ClosePositionedBetterGiAsync(selection, profile, ride,
                DateTimeOffset.FromUnixTimeMilliseconds(groupStartedAtMs), IsCurrent, ct) : Task.CompletedTask;

        public async Task<bool> CloseGameAsync(CancellationToken ct)
        {
            if (IsHost || !IsCurrent()) return false;
            var config = App.Config;
            var account = AccountScope.Accounts(config).SingleOrDefault(a => a.Id == ride.LocalAccountId && AccountScope.UsesLocalDelivery(a));
            if (account == null) return false;
            bool Authorized() => ReferenceEquals(config, App.Config) && IsCurrent() &&
                !access.AuthorizedSeats().Any(seat => seat.Selection.Seat != selection.Seat &&
                    access.Find(seat.Selection)?.LocalAccountId == account.Id &&
                    access.Host.Read(seat.Selection).Online is CoopWriteOutcome.Confirmed or CoopWriteOutcome.Unknown or CoopWriteOutcome.Pending);
            var session = SessionService.Find(await SessionService.QueryAsync().ConfigureAwait(false), account.UserName);
            if (session == null || FlowRunner.BindLocalSession(account.Id, session.Id, config, Authorized, out _) is not { } owns || !owns())
                return false;
            bool closed = await BgiTaskPreparer.CloseSessionGameAsync(session.Id, owns, ct).ConfigureAwait(false);
            CoopModuleActivity.Write(account.Id, selection.Seat, "占位超时", closed ? "已确认原神退出" : "未确认原神退出",
                $"车次标识 {ride.Ride:N}", session.Id);
            return closed && owns();
        }
    }
}
