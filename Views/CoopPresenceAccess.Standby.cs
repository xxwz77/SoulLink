using System;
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

    internal CoopSelection ConfiguredRole(CoopSelection selection) => Find(selection) is { } profile ? Seat(profile).Selection : selection;

    internal CoopSelection CurrentLeaseRole(CoopSelection selection) =>
        Find(selection) is { } profile ? Seat(profile, FrozenLeaseRole(profile)).Selection : selection;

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
}
