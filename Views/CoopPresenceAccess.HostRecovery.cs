using System;
using System.Net;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    internal bool HasCompletedHostedRide(CoopSelection selection, Guid onlineCommand)
    {
        if (onlineCommand == Guid.Empty || selection.Role != LocalRole.Main || ReadSlot(selection) is not
            {
                Online: { Status: CoopWriteOutcome.Rejected, RecheckRequired: false, Revision: > 0 } online,
                PresenceRide: { } ride
            } slot || online.CommandId != onlineCommand) return false;
        if (!slot.Canceled && ride.CompletedOnlineCommand == onlineCommand) return true;
        return !_rideRulesSuspended && _rideRules != null && ride.OnlineCommand == onlineCommand &&
            (!slot.Canceled || online.TerminalReason == "frozen") &&
            _rideRules.LocalGroupCompleted(selection, ride) &&
            ReadHostedRideRecoverySlot(selection, ride)?.CommandId == onlineCommand && !HasHostedAssignment(selection);
    }

    // The signed assignment blocks competing work even during receipt renewal.
    // Launch itself still requires the full verified lease.
    internal bool HasHostedAssignment(CoopSelection selection) =>
        _pushedAssignments.TryGetValue(selection.Seat, out var assignment) &&
        ReadSlot(selection) is { Canceled: false, Online: { OperatorStopped: false } online } &&
        online.Lease != Guid.Empty && online.Lease == assignment.LeaseId && online.Until > _clock.GetUtcNow();

    internal Guid CurrentOwnedHostedOnlineCommand(CoopSelection selection, Guid originalCommand)
    {
        if (originalCommand == Guid.Empty || ReadSlot(selection) is not { Selection.Role: LocalRole.Main, Online: { } online })
            return Guid.Empty;
        return online.CommandId == originalCommand || online.OriginalOnlineCommand == originalCommand
            ? online.CommandId : Guid.Empty;
    }

    internal bool OwnsHostedOnlineCommand(CoopSelection selection, Guid originalCommand, Guid command) =>
        originalCommand != Guid.Empty && command != Guid.Empty &&
        (command == originalCommand || CurrentOwnedHostedOnlineCommand(selection, originalCommand) == command ||
            Host.GameSeats.ReadPresenceRide(selection) is { } ride && ride.OnlineCommand == command && ride.OriginalOnlineCommand == originalCommand);

    private bool IsHostedRideRecoveryCurrent(CoopSelection selection, CoopPresenceRide ride)
    {
        var now = _clock.GetLocalNow();
        if (!IsAuthorized(selection) || selection.Role != LocalRole.Main || Find(selection) is not { Main: true } profile ||
            profile.LocalAccountId != ride.LocalAccountId || ride.HostUid is { } uid && profile.Uid != uid ||
            !HasUniqueSessionBinding(selection) || ride.StartedAt > now || now - ride.StartedAt > CoopGameSeatLedger.OutcomeEvidenceWindow)
            return false;
        if (RoleWindow(profile) is not { } window) return true;
        return window.RoleAt(now.DateTime) == LocalRole.Main &&
            window.Cycle(now.DateTime) == window.Cycle(TimeZoneInfo.ConvertTime(ride.StartedAt, _clock.LocalTimeZone).DateTime) &&
            !RoleWindowManuallyStopped(profile, window, now.DateTime);
    }

    private OnlineSlot? ReadHostedRideRecoverySlot(CoopSelection selection, CoopPresenceRide ride) =>
        IsHostedRideRecoveryCurrent(selection, ride) && ReadSlot(selection) is { Selection.Role: LocalRole.Main,
            Online: { OperatorStopped: false } online, PresenceRide: { } current } &&
            current.Ride == ride.Ride && current.Execution == ride.Execution && current.Lease == ride.Lease &&
            current.OnlineCommand == ride.OnlineCommand && online.TerminalReason != "admin-offline" ? online : null;

    internal (CoopHostedRideRecovery State, DateTimeOffset? FrozenUntil) ReadHostedRideRecovery(
        CoopSelection selection, CoopPresenceRide ride, Guid command, DateTimeOffset? confirmedFreezeUntil = null)
    {
        if (ReadHostedRideRecoverySlot(selection, ride) is not { } online)
            return (CoopHostedRideRecovery.Stopped, null);
        if (online.CommandId == ride.OnlineCommand)
        {
            if (online.Status == CoopWriteOutcome.Rejected && !online.RecheckRequired && online.Revision > 0 &&
                online.TerminalReason == "frozen" && confirmedFreezeUntil is { } priorUntil && priorUntil > _clock.GetUtcNow() &&
                (online.FrozenByRideId == null || online.FrozenByRideId == ride.Ride))
                return (CoopHostedRideRecovery.Frozen, priorUntil);
            return (CoopHostedRideRecovery.Pending, null);
        }
        if (online.CommandId != command || online.OriginalOnlineCommand == Guid.Empty)
            return (CoopHostedRideRecovery.Stopped, null);
        var exact = Host.ReadOnline(selection, command);
        if (exact is CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown)
            return (CoopHostedRideRecovery.Pending, null);
        if (exact == CoopWriteOutcome.Rejected && online.TerminalReason == "frozen")
            return confirmedFreezeUntil is { } until && until > _clock.GetUtcNow()
                ? (CoopHostedRideRecovery.Frozen, until) : (CoopHostedRideRecovery.Pending, null);
        if (exact != CoopWriteOutcome.Confirmed) return (CoopHostedRideRecovery.Stopped, null);
        if (_pushedAssignments.TryGetValue(selection.Seat, out var assignment) && assignment.LeaseId == online.Lease)
            return (CoopHostedRideRecovery.Assigned, null);
        if (_pushedTerminations.TryGetValue(selection.Seat, out var terminal) && terminal.LeaseId == online.Lease)
            return (CoopHostedRideRecovery.Pending, null);
        return (_assignmentStreamReady ? CoopHostedRideRecovery.Waiting : CoopHostedRideRecovery.Pending, null);
    }

    internal async Task<(CoopHostedRideRecovery State, DateTimeOffset? FrozenUntil)> RecoverHostedRideAsync(
        CoopSelection selection, CoopPresenceRide ride, Guid command, Func<bool> allowed, CancellationToken ct)
    {
        if (command == Guid.Empty || command == ride.OnlineCommand) return (CoopHostedRideRecovery.Stopped, null);
        var gate = RoleGate(selection);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            if (Find(selection) is not { } profile) return (CoopHostedRideRecovery.Stopped, null);
            bool Current() => !deadline.IsCancellationRequested && allowed() && Find(selection) == profile &&
                ReadHostedRideRecoverySlot(selection, ride) is { } current &&
                (current.CommandId == ride.OnlineCommand || current.CommandId == command && current.OriginalOnlineCommand != Guid.Empty);
            if (!Current() || ReadHostedRideRecoverySlot(selection, ride) is not { } online)
                return (CoopHostedRideRecovery.Stopped, null);
            if (online.CommandId == ride.OnlineCommand)
            {
                var settlement = ReadHostedRideSettlement(selection, ride.LocalAccountId, ride.OnlineCommand, refresh: true);
                if (!settlement.HasValue) return (CoopHostedRideRecovery.Pending, null);
                if (settlement == CoopHostedRideFailure.Frozen)
                {
                    // Read the original signed receipt again so a lifted freeze cannot start an offline task.
                    return await ConfirmHostedRideFreezeAsync(selection, ride, Current, deadline.Token).ConfigureAwait(false);
                }
                if (settlement != CoopHostedRideFailure.Failed || online.TerminalReason == "frozen" ||
                    Host.GameSeats.ReadSettledHostedRide(selection, ride.OnlineCommand)?.Execution != ride.Execution)
                    return (CoopHostedRideRecovery.Stopped, null);
                // This compare-and-set is the only path allowed past the original confirmed interruption.
                await Host.SetOnlineAsync(selection, command, Current, deadline.Token, replaceSettledCommand: ride.OnlineCommand)
                    .ConfigureAwait(false);
            }
            else if (Host.ReadOnline(selection, command) is CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown)
            {
                await Host.ReconcileOnlineAsync(selection, command, Current, deadline.Token).ConfigureAwait(false);
            }
            if (!Current()) return (CoopHostedRideRecovery.Pending, null);
            if (ReadHostedRideRecoverySlot(selection, ride) is { TerminalReason: "frozen", CommandId: var refused } && refused == command)
                return await ConfirmHostedRideFreezeAsync(selection, ride, Current, deadline.Token).ConfigureAwait(false);
            return ReadHostedRideRecovery(selection, ride, command);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (CoopHostedRideRecovery.Pending, null); }
        finally { gate.Release(); }
    }

    private async Task<(CoopHostedRideRecovery State, DateTimeOffset? FrozenUntil)> ConfirmHostedRideFreezeAsync(
        CoopSelection selection, CoopPresenceRide ride, Func<bool> current, CancellationToken ct)
    {
        var receipt = await ReadOnlineAsync(selection, new(selection.Room, ride.OnlineCommand), current, ct).ConfigureAwait(false);
        if (receipt == null || !current()) return (CoopHostedRideRecovery.Pending, null);
        return receipt.Verdict == OnlineVerdict.LeaseNoLongerCurrent && receipt.LeaseId == ride.Lease &&
            receipt.TerminalReason == "frozen" && receipt.FrozenByRideId == ride.Ride && receipt.FrozenUntil is { } until &&
            until > _clock.GetUtcNow() ? (CoopHostedRideRecovery.Frozen, until) : (CoopHostedRideRecovery.Stopped, null);
    }

    internal async Task<bool> ConfirmHostedRideWaitingAsync(CoopSelection selection, CoopPresenceRide ride, Guid command,
        CancellationToken ct)
    {
        if (ReadHostedRideRecovery(selection, ride, command).State != CoopHostedRideRecovery.Waiting ||
            ReadLease(selection) is not { } lease || lease.CommandId != command || Find(selection) is not { } profile) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var reply = await SendAsync(profile, "assignment", Guid.NewGuid(), lease.LeaseId, deadline.Token,
                effectiveRole: LocalRole.Main).ConfigureAwait(false);
            return reply.StatusCode == HttpStatusCode.NotFound &&
                (await reply.Content.ReadFromJsonAsync<PresenceError>(deadline.Token).ConfigureAwait(false))?.Error == "assignment_not_found" &&
                ReadHostedRideRecovery(selection, ride, command).State == CoopHostedRideRecovery.Waiting;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }
}
