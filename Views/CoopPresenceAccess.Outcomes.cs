using System;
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

    private async Task MaintainRideOutcomesAsync(CoopSelection selection, CancellationToken ct)
    {
        if (Find(selection) is not { } profile || !profile.Main && profile.RoleGeneration == Guid.Empty) return;
        bool Current() => !ct.IsCancellationRequested && IsAuthorized(selection);
        var now = _clock.GetUtcNow();
        var ledgerSelection = ReadSlot(selection)?.Selection ?? selection;
        foreach (var ride in Host.GameSeats.ReadPresenceOutcomeRides(ledgerSelection))
        {
            if (!Current()) return;
            if (ride.StartedAt > now || now - ride.StartedAt > TimeSpan.FromDays(7)) continue;
            var account = AccountScope.Accounts().FirstOrDefault(value => value.Id == ride.LocalAccountId && AccountScope.UsesLocalDelivery(value));
            if (account == null) continue;

            try
            {
                var evidence = await RunRecordStore.ReadCoopOutcomeAsync(LanAgentLogs.RecordAccountFor(account), ride.Ride,
                    ride.Execution, profile.Uid, ride.StartedAt.AddSeconds(-1), ride.StartedAt + CoopGameSeatLedger.OutcomeEvidenceWindow, ct)
                    .ConfigureAwait(false);
                if (evidence is not { } observed || !Current()) continue;

                var outcome = new RideOutcomeReport(observed.Result.Outcome, observed.Result.Reason, observed.Result.Sequence);
                string material = string.Create(CultureInfo.InvariantCulture, $"outcome:{ride.Ride:N}:{ride.Execution:N}:{outcome.Sequence}");
                var command = new Guid(SHA256.HashData(Encoding.ASCII.GetBytes(material)).AsSpan(0, 16));
                using var response = await SendAsync(profile, "report-outcome", command, ride.Lease, ct,
                    ride.Ride, effectiveRole: LocalRole.Main, rideOutcome: outcome).ConfigureAwait(false);
                if (!Current()) return;

                if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<RideOutcomeReceipt>(ct).ConfigureAwait(false) is { Ok: true } receipt &&
                    receipt.RideId == ride.Ride && receipt.Outcome == outcome.Outcome && receipt.OutcomeReason == outcome.Reason &&
                    receipt.ResponsibleSeat == outcome.ResponsibleSeat)
                {
                    Host.GameSeats.AcknowledgePresenceOutcome(ledgerSelection, ride, Current);
                }
                else if (response.StatusCode == HttpStatusCode.Conflict &&
                    (await response.Content.ReadFromJsonAsync<PresenceError>(ct).ConfigureAwait(false))?.Error == "outcome_already_recorded")
                {
                    Host.GameSeats.AcknowledgePresenceOutcome(ledgerSelection, ride, Current);
                    ApplicationLog.Write("app", $"feature=coop_presence ride={ride.Ride:N} phase=outcome result=already_recorded");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or UnauthorizedAccessException or
                CryptographicException or OperationCanceledException)
            {
                ApplicationLog.Write("app", $"feature=coop_presence ride={ride.Ride:N} phase=outcome error={error.GetType().Name}");
            }
        }
    }
}
