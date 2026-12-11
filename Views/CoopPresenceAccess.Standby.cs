using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    private sealed record NextRoleReceipt(Guid Room, Guid Seat, string Role);
    private readonly ConcurrentDictionary<Guid, (CoopMainRoleWindow Window, LocalRole Role, DateTimeOffset RetryAt)> _roleWindowRetries = new();

    internal CoopSelection ConfiguredRole(CoopSelection selection) => Find(selection) is { } profile ? Seat(profile).Selection : selection;

    internal CoopSelection CurrentLeaseRole(CoopSelection selection) =>
        Find(selection) is { } profile ? Seat(profile, FrozenLeaseRole(profile)).Selection : selection;

    internal CoopMainRoleWindow? RoleWindow(CoopSelection selection) =>
        Find(selection) is { } profile ? RoleWindow(profile) : null;

    private CoopMainRoleWindow? RoleWindow(Profile profile) =>
        UsesStandby(profile) && _rideRules is ICoopMainRoleWindowSource source &&
        CoopMainOnlineKey.TryFrom(Seat(profile).Selection, out var key) && !string.IsNullOrEmpty(profile.LocalAccountId)
            ? source.RoleWindow(key, profile.LocalAccountId) : null;

    private bool RoleWindowGuestConfirmed(Profile profile, CoopMainRoleWindow window, DateTime localTime) =>
        _rideRules is ICoopMainRoleWindowSource source && CoopMainOnlineKey.TryFrom(Seat(profile).Selection, out var key) &&
        source.GuestCycleConfirmed(key, profile.LocalAccountId, window, window.Cycle(localTime));

    private void RememberRoleWindowGuest(Profile profile, CoopMainRoleWindow window, DateTime localTime)
    {
        if (_rideRules is ICoopMainRoleWindowSource source && CoopMainOnlineKey.TryFrom(Seat(profile).Selection, out var key))
            source.ConfirmGuestCycle(key, profile.LocalAccountId, window, window.Cycle(localTime));
    }

    private LocalRole FrozenLeaseRole(Profile profile) =>
        ReadSlot(Seat(profile).Selection) is { Online: { Status: CoopWriteOutcome.Confirmed or CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown } } room
            ? room.Selection.Role : profile.Main ? LocalRole.Main : LocalRole.Alternate;

    private static bool UsesStandby(Profile profile) => profile.Main && !string.IsNullOrWhiteSpace(profile.StandbyGroupName);

    private static string LaunchGroup(Profile profile, LocalRole role) =>
        profile.Main && role == LocalRole.Alternate ? profile.StandbyGroupName : profile.GroupName;

    internal async Task<CoopWriteOutcome> JoinOnlineAsync(CoopSelection requested, Guid command, Func<bool> authorize, CancellationToken ct)
    {
        var gate = RoleGate(requested);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await JoinWithConfiguredRoleAsync(requested, command, authorize, ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private async Task<CoopWriteOutcome> JoinWithConfiguredRoleAsync(CoopSelection requested, Guid command, Func<bool> authorize, CancellationToken ct)
    {
        if (!authorize() || Find(requested) is not { } profile) return CoopWriteOutcome.Rejected;
        var configured = Seat(profile).Selection;
        var current = CurrentLeaseRole(configured);
        var status = Host.Read(current);
        if (status.Online is CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown)
        {
            var reconciled = await Host.ReconcileOnlineAsync(current, authorize, ct).ConfigureAwait(false);
            if (reconciled != CoopWriteOutcome.Rejected) return reconciled;
        }
        if (ReadLease(current) is not null) return CoopWriteOutcome.Confirmed;
        if (!HasUniqueSessionBinding(configured)) return CoopWriteOutcome.Rejected;
        if (!UsesStandby(profile))
            return await Host.SetOnlineAsync(configured, command, authorize, ct).ConfigureAwait(false);

        if (!RemoteLink.State.SignedIn) return CoopWriteOutcome.Denied;
        if (RoleWindow(profile) is { } window)
        {
            var now = _clock.GetLocalNow().DateTime;
            var scheduledRole = window.RoleAt(now);
            if (scheduledRole == LocalRole.Main && !RoleWindowGuestConfirmed(profile, window, now))
                return CoopWriteOutcome.Rejected;
            var result = await Host.SetOnlineAsync(Seat(profile, scheduledRole).Selection, command,
                () => authorize() && Find(requested) == profile && RoleWindow(profile) == window &&
                    window.RoleAt(_clock.GetLocalNow().DateTime) == scheduledRole, ct).ConfigureAwait(false);
            if (result == CoopWriteOutcome.Confirmed && scheduledRole == LocalRole.Alternate)
                RememberRoleWindowGuest(profile, window, now);
            return result;
        }

        try
        {
            LocalRole? attempted = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (ct.IsCancellationRequested || !authorize() || Find(requested) != profile) return CoopWriteOutcome.Rejected;
                using var response = await SendAsync(profile, "next-role", Guid.NewGuid(), null, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || await response.Content.ReadFromJsonAsync<NextRoleReceipt>(ct).ConfigureAwait(false) is not { } decision ||
                    decision.Room != RoomId || decision.Seat != profile.Seat || decision.Role is not ("main" or "alternate"))
                    return CoopWriteOutcome.Unknown;

                LocalRole role = decision.Role == "alternate" ? LocalRole.Alternate : LocalRole.Main;
                if (role == attempted) return CoopWriteOutcome.RoleMismatch;
                attempted = role;
                var effective = Seat(profile, role).Selection;
                var outcome = await Host.SetOnlineAsync(effective, command,
                    () => authorize() && Find(requested) == profile, ct).ConfigureAwait(false);
                if (outcome != CoopWriteOutcome.RoleMismatch) return outcome;
            }
            return CoopWriteOutcome.RoleMismatch;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence seat={profile.Seat:N} phase=next_role error={error.GetType().Name}");
            return CoopWriteOutcome.Unknown;
        }
    }

    private async Task MaintainMainRoleWindowAsync(CoopSelection selection, CancellationToken ct)
    {
        if (App.IsCoopClient && !App.CoopClientAuthorized ||
            Find(selection) is not { } profile || RoleWindow(profile) is not { } window ||
            !RemoteLink.State.SignedIn || !HasLaunchProfile(profile, LocalRole.Main) ||
            !HasLaunchProfile(profile, LocalRole.Alternate)) return;

        var configured = Seat(profile).Selection;
        var start = _clock.GetLocalNow().DateTime;
        var role = window.RoleAt(start);
        if (role == LocalRole.Main && !RoleWindowGuestConfirmed(profile, window, start)) return;
        bool Current() => !ct.IsCancellationRequested && (!App.IsCoopClient || App.CoopClientAuthorized) &&
            Find(configured) == profile && HasUniqueSessionBinding(configured) && RoleWindow(profile) == window &&
            _clock.GetLocalNow().DateTime is var currentTime && window.RoleAt(currentTime) == role &&
            window.Cycle(currentTime) == window.Cycle(start);
        var roleGate = RoleGate(configured);
        if (!await roleGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            if (!Current()) return;
            var slot = ReadSlot(configured);
            if (slot?.Online is { Status: not CoopWriteOutcome.Rejected } online)
            {
                if (slot.Selection.Role == role)
                {
                    if (role == LocalRole.Alternate && ReadLease(slot.Selection) != null)
                        RememberRoleWindowGuest(profile, window, start);
                    return;
                }
                if (slot.Canceled || online.Status != CoopWriteOutcome.Confirmed ||
                    slot.GuestRelease is { Closed: false } || slot.PresenceRide?.Lease == online.Lease ||
                    _pushedAssignments.TryGetValue(configured.Seat, out var assigned) && assigned.LeaseId == online.Lease)
                    return;
                if (!await LeaveIdleForRoleWindowAsync(slot.Selection, profile, online.CommandId, online.Lease, Current, ct)
                    .ConfigureAwait(false)) return;
            }
            else if (slot?.GuestRelease is { Closed: false }) return;

            if (!Current() || !HasRoleImage(configured)) return;
            var now = _clock.GetLocalNow();
            if (role == LocalRole.Main && ReadSlot(configured)?.PresenceRide is { } hosted &&
                hosted.StartedAt.ToOffset(now.Offset).DateTime >= window.CurrentHostPhaseStart(now.DateTime) &&
                HasCompletedHostedRide(configured, hosted.CompletedOnlineCommand)) return;

            if (_roleWindowRetries.TryGetValue(configured.Seat, out var retry) &&
                retry.Window == window && retry.Role == role && retry.RetryAt > now) return;
            _roleWindowRetries[configured.Seat] = (window, role, now.AddMinutes(1));
            if (ScheduledSessionRules is { } sessionRules &&
                await sessionRules.PrepareScheduledSessionAsync(profile.LocalAccountId, configured.Seat, Current, ct)
                    .ConfigureAwait(false) == null) return;
            if (!Current()) return;
            var result = await JoinWithConfiguredRoleAsync(configured, Guid.NewGuid(), Current, ct).ConfigureAwait(false);
            if (result == CoopWriteOutcome.Confirmed)
            {
                _roleWindowRetries.TryRemove(configured.Seat, out _);
                CoopModuleActivity.Write(profile.LocalAccountId, configured.Seat, "大号分时排程",
                    role == LocalRole.Alternate ? "已作为占位号上线" : "已作为房主上线");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            ApplicationLog.Write("app", $"feature=coop_main_role_window seat={configured.Seat:N} result=unconfirmed error={ex.GetType().Name}");
        }
        finally { roleGate.Release(); }
    }

    private async Task<bool> LeaveIdleForRoleWindowAsync(CoopSelection selection, Profile profile, Guid command, Guid lease,
        Func<bool> current, CancellationToken ct)
    {
        if (lease == Guid.Empty) return false;
        var gate = WriteGate(selection);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return false;
        try
        {
            if (!current() || ReadSlot(selection) is not { Canceled: false, Online: { Status: CoopWriteOutcome.Confirmed } online } ||
                online.CommandId != command || online.Lease != lease) return false;
            using var reply = await SendAsync(profile, "idle-offline", Guid.NewGuid(), lease, ct, effectiveRole: selection.Role)
                .ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode && reply.StatusCode is not (System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.Gone))
                return false;
            return await Host.ReconcileOnlineAsync(selection, command, current, ct).ConfigureAwait(false) == CoopWriteOutcome.Rejected;
        }
        finally { gate.Release(); }
    }
}
