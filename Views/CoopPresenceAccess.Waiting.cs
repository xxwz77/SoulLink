using System;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    internal async Task<bool> OfflineWaitingAsync(CoopSelection selection, Guid command,
        Func<bool> current, CancellationToken ct)
    {
        var gate = RoleGate(selection);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!current() || Find(selection) is not { } profile) return false;
            bool Current() => !ct.IsCancellationRequested && current() && Find(selection) == profile;
            // A scheduled main role can be waiting under its alternate lease.
            var active = CurrentLeaseRole(selection);
            var slot = ReadSlot(active);
            if (slot?.HasPendingPresenceGuestRelease == true || HasHostedAssignment(active)) return false;
            if (slot?.Online is { } online)
            {
                if (online.RecheckRequired || online.Status is CoopWriteOutcome.Unknown or CoopWriteOutcome.Pending)
                {
                    await Host.ReconcileOnlineAsync(active, online.CommandId, Current, ct).ConfigureAwait(false);
                    if (!Current() || ReadSlot(active)?.Online is not { RecheckRequired: false } verified ||
                        verified.CommandId != online.CommandId) return false;
                    online = verified;
                }
                if (online.Status != CoopWriteOutcome.Rejected &&
                    !await LeaveIdleAsync(active, profile, online.CommandId, online.Lease, command, Current, ct)
                        .ConfigureAwait(false)) return false;
            }
            if (!Current() || Host.Read(active).Online != CoopWriteOutcome.Rejected ||
                ReadSlot(active)?.HasPendingPresenceGuestRelease == true) return false;
            if (profile.Main)
            {
                RecordMainRoleManualStop(profile);
                return true;
            }

            return RecordAlternateWaitingStop(selection, profile);
        }
        finally { gate.Release(); }
    }

    private async Task<bool> LeaveIdleAsync(CoopSelection selection, Profile profile, Guid command, Guid lease,
        Guid offlineCommand, Func<bool> current, CancellationToken ct)
    {
        if (command == Guid.Empty || lease == Guid.Empty || offlineCommand == Guid.Empty) return false;
        var gate = WriteGate(selection);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return false;
        try
        {
            if (!current() || Find(selection) != profile ||
                ReadSlot(selection) is not { Canceled: false, HasPendingPresenceGuestRelease: false,
                    Online: { Status: CoopWriteOutcome.Confirmed, RecheckRequired: false } online } slot ||
                slot.Selection != selection || online.CommandId != command || online.Lease != lease ||
                slot.PresenceRide?.Lease == lease ||
                _pushedAssignments.TryGetValue(selection.Seat, out var assigned) && assigned.LeaseId == lease) return false;
            // The lobby checks idleness again so a dispatch racing this request wins.
            using var reply = await SendAsync(profile, "idle-offline", offlineCommand, lease, ct, effectiveRole: selection.Role)
                .ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode && reply.StatusCode is not (System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.Gone))
                return false;
            return await Host.ReconcileOnlineAsync(selection, command, current, ct).ConfigureAwait(false) == CoopWriteOutcome.Rejected &&
                !ct.IsCancellationRequested && current() &&
                ReadSlot(selection)?.Online is { Status: CoopWriteOutcome.Rejected, RecheckRequired: false } ended &&
                ended.CommandId == command;
        }
        finally { gate.Release(); }
    }
}
