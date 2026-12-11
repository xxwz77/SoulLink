using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;

namespace SoulLink.Services;

internal static class CoopGameLogReader
{
    internal static async Task<CoopHostSeatState?> RefreshHostAsync(CoopGameSeatLedger ledger, CoopSelection selection,
        CoopGameRosterBinding attempt, MojangObservationWindow window, string recordAccount, Func<bool> isCurrent,
        CancellationToken ct)
    {
        if (window.AttemptId != attempt.AttemptId || window.NativeInstance == Guid.Empty || !isCurrent()) return null;
        var records = await RunRecordStore.ReadCoopRosterAsync(recordAccount, attempt.RideNonce, window.From,
            window.Until, ct).ConfigureAwait(false);
        var ordered = records.GroupBy(record => record.Roster.Sequence).OrderBy(group => group.Key);
        foreach (var sameSequence in ordered)
        {
            if (ct.IsCancellationRequested || !isCurrent()) return null;
            var first = sameSequence.First();
            if (sameSequence.Any(record => record.Roster != first.Roster)) return null;
            var roster = first.Roster;
            var phase = roster.Phase switch
            {
                BgiCoopRosterPhase.KickRequested => CoopGameRosterPhase.KickRequested,
                BgiCoopRosterPhase.KickConfirmed => CoopGameRosterPhase.KickConfirmed,
                _ => CoopGameRosterPhase.Observed
            };
            ledger.ObserveHost(selection, attempt, window.NativeInstance,
                new(roster.Ride, roster.Sequence, phase, roster.Target,
                    ImmutableArray.Create<string?>(roster.Host, roster.Player2, roster.Player3, roster.Player4), first.RawId), isCurrent);
        }
        return isCurrent() && ledger.ReadHost(selection) is { } state && state.AttemptId == attempt.AttemptId ? state : null;
    }
}
