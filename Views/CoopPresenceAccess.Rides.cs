using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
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

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    private sealed record Assignment(Guid RideId, Guid Seat, Guid LeaseId, DateTimeOffset ExpiresAt, CoopRideMember[]? Members);
    private sealed record Release(Guid RideId, Guid EventId, Guid RecipientSeat, string? RecipientUid, int Position, long AdmissionSequence);
    private readonly ConcurrentDictionary<Guid, (Guid Ride, int Position, long Admission)> _boundEntries = new();

    internal async Task<bool> DepartAsync(CoopSelection selection, CancellationToken ct)
    {
        selection = CurrentLeaseRole(selection);
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct, _heartbeatLife.Token);
        var token = life.Token;
        if (selection.Role != LocalRole.Main || Find(selection) is not { } profile || !HasLaunchProfile(profile) ||
            ReadLease(selection) is not { } lease) return false;
        var gate = WriteGate(selection);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Find(selection) != profile || ReadLease(selection)?.LeaseId != lease.LeaseId) return false;
            using var reply = await SendAsync(profile, "depart", Guid.NewGuid(), lease.LeaseId, token).ConfigureAwait(false);
            return reply.IsSuccessStatusCode && await ReadAssignmentAsync(reply, profile, selection.Role, lease.LeaseId, token).ConfigureAwait(false) != null;
        }
        finally { gate.Release(); }
    }

    private async Task<bool> MaintainAssignmentAsync(CoopSelection selection, CancellationToken ct)
    {
        if (Find(selection) is not { } profile || !HasLaunchProfile(profile, selection.Role) || ReadSlot(selection) is not { Canceled: false }) return false;
        bool SameProfile() => !ct.IsCancellationRequested && Find(selection) == profile &&
            ReadSlot(selection) is { Canceled: false } slot && slot.Selection.Role == selection.Role && HasLaunchProfile(profile, selection.Role);

        try
        {
            var ride = Host.GameSeats.ReadPresenceRide(selection);
            if (selection.Role == LocalRole.Alternate && ride is not null && await MaintainGuestReleaseAsync(
                    selection, profile, ride, SameProfile, ct).ConfigureAwait(false)) return false;

            if (ReadLease(selection) is not { } lease || !SameProfile()) return false;
            bool SameLease() => SameProfile() && ReadLease(selection)?.LeaseId == lease.LeaseId;
            using var response = await SendAsync(profile, "assignment", Guid.NewGuid(), lease.LeaseId, ct, effectiveRole: selection.Role).ConfigureAwait(false);
            if (response.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.Gone &&
                SameLease() && ReadSlot(selection)?.Online is { } previous)
            {
                await Host.ReconcileOnlineAsync(selection, previous.CommandId, SameProfile, ct).ConfigureAwait(false);
                return false;
            }
            var assignment = response.IsSuccessStatusCode
                ? await ReadAssignmentAsync(response, profile, selection.Role, lease.LeaseId, ct).ConfigureAwait(false) : null;
            if (selection.Role == LocalRole.Main && ride?.Lease == lease.LeaseId &&
                (response.StatusCode == System.Net.HttpStatusCode.NotFound || assignment is not null && ride.Ride != assignment.RideId) &&
                Host.GameSeats.ReadHost(selection) is { } pending && pending.AttemptId == ride.Ride && pending.Unsent.Length > 0)
                await FlushHostReleasesAsync(selection, profile, ride, pending, SameLease, ct).ConfigureAwait(false);
            if (assignment is not { Members: { } members })
                return response.StatusCode == System.Net.HttpStatusCode.NotFound && SameLease();
            if (!SameLease()) return false;
            if (ride?.Ride != assignment.RideId)
            {
                ride = Host.GameSeats.ReservePresenceRide(selection, assignment.RideId, lease.LeaseId,
                    profile.LocalAccountId!, LaunchGroup(profile, selection.Role), SameLease);
                if (ride is null) return false;
                bool accepted = await CoopRideLaunch.RunAsync(ride.LocalAccountId, ride.GroupName, ride.Ride, ride.Execution, selection.Seat,
                    members, SameLease, ct).ConfigureAwait(false);
                Host.GameSeats.RecordPresenceLaunch(selection, ride, accepted, SameProfile);
                ApplicationLog.Write("app", $"feature=coop_presence ride={ride.Ride:N} launch={(accepted ? "accepted" : "unconfirmed")}");
                CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat, "发车执行", accepted ? "已确认启动 BetterGI" : "未确认启动 BetterGI");
            }
            if (selection.Role == LocalRole.Main && ride.Lease == lease.LeaseId &&
                ride.LocalAccountId == profile.LocalAccountId && ride.GroupName == profile.GroupName)
                await MaintainHostReleaseAsync(selection, profile, ride, members, SameLease, ct).ConfigureAwait(false);
            if (selection.Role == LocalRole.Alternate && ride.Ride == assignment.RideId &&
                ride.Lease == lease.LeaseId && ride.LocalAccountId == profile.LocalAccountId)
                await CloseAdmittedBgiAsync(selection, profile, ride, SameLease, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or CryptographicException or
            OperationCanceledException or InvalidOperationException or UnauthorizedAccessException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence ride_poll=unknown error={ex.GetType().Name}");
        }
        return false;
    }

    private OnlineReceipt? ReadLease(CoopSelection selection) => ReadSlot(selection)?.Online is { } online
        ? Host.ReadVerifiedOnline(selection, online.CommandId) : null;

    private static bool HasLaunchProfile(Profile profile, LocalRole? role = null) => !string.IsNullOrWhiteSpace(profile.LocalAccountId) &&
        !string.IsNullOrWhiteSpace(LaunchGroup(profile, role ?? (profile.Main ? LocalRole.Main : LocalRole.Alternate))) && AccountScope.Accounts().Any(account =>
            account.Id == profile.LocalAccountId && AccountScope.UsesLocalDelivery(account));

    private async Task<Assignment?> ReadAssignmentAsync(HttpResponseMessage response, Profile profile, LocalRole role, Guid lease, CancellationToken ct)
    {
        var value = await response.Content.ReadFromJsonAsync<Assignment>(ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        if (value is not { Members.Length: 4 } || value.RideId == Guid.Empty || value.Seat != profile.Seat ||
            value.LeaseId != lease || value.ExpiresAt <= now || value.ExpiresAt > now + MaxLease ||
            value.Members.Any(member => member is null || member.Seat == Guid.Empty || !ValidUid(member.Uid) ||
                string.IsNullOrWhiteSpace(member.Name) || member.Name.Length > 40 || member.Name.Any(char.IsControl)) ||
            value.Members.Select(member => member.Seat).Distinct().Count() != 4 ||
            value.Members.Select(member => member.Uid).Distinct(StringComparer.Ordinal).Count() != 4 ||
            !value.Members.Select(member => member.Position).Order().SequenceEqual([1, 2, 3, 4])) return null;
        var own = value.Members.SingleOrDefault(member => member.Seat == profile.Seat);
        bool main = role == LocalRole.Main;
        if (main && value.Members.Any(member => member.Position != 1 &&
            CoopRoleImage.Preview(member.NameImageBase64) == null)) return null;
        return own != null && own.Uid == profile.Uid && own.Name == profile.Name && (own.Position == 1) == main
            ? value : null;
    }

    private static bool ValidUid(string? uid) => uid is { Length: >= 9 and <= 10 } && uid[0] != '0' && uid.All(char.IsAsciiDigit);

    private async Task MaintainHostReleaseAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
        CoopRideMember[] members, Func<bool> isCurrent, CancellationToken ct)
    {
        var account = AccountScope.Accounts().FirstOrDefault(value => value.Id == ride.LocalAccountId && AccountScope.UsesLocalDelivery(value));
        var until = ride.StartedAt.AddHours(3);
        if (account is null || _clock.GetUtcNow() >= until || !isCurrent()) return;
        var attempt = new CoopGameRosterBinding(ride.Ride, ride.Ride, members.Select(member =>
            new CoopGameMember(member.Seat, member.Uid, member.Position == 1)).ToImmutableArray());
        var evidence = await CoopGameLogReader.RefreshHostAsync(Host.GameSeats, selection, attempt,
            new(ride.Ride, ride.Execution, ride.StartedAt.AddSeconds(-1), until), LanAgentLogs.RecordAccountFor(account), isCurrent, ct)
            .ConfigureAwait(false);
        if (evidence is null) return;
        await FlushHostReleasesAsync(selection, profile, ride, evidence, isCurrent, ct).ConfigureAwait(false);
        foreach (var guest in evidence.Guests)
            await BindEntryAsync(profile, ride, guest.Seat, guest.Uid, guest.Position, guest.Sequence, evidence.Sequence, isCurrent, ct)
                .ConfigureAwait(false);
    }

    private async Task FlushHostReleasesAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
        CoopHostSeatState evidence, Func<bool> isCurrent, CancellationToken ct)
    {
        foreach (var release in evidence.Unsent)
        {
            if (!isCurrent()) return;
            if (evidence.Guests.Any(guest => guest.Seat == release.GuestSeat && guest.Sequence > release.AdmissionSequence))
            {
                Host.GameSeats.AcknowledgeHostRelease(selection, ride.Ride, release.EventId, isCurrent);
                continue;
            }
            if (release.KickObservation is not { } observed) continue;
            await BindEntryAsync(profile, ride, release.GuestSeat, release.GuestUid,
                release.Position, release.AdmissionSequence, observed, isCurrent, ct).ConfigureAwait(false);
            if (!isCurrent()) return;
            using var result = await SendAsync(profile, "release", release.EventId, ride.Lease, ct, ride.Ride,
                release.GuestSeat, release.GuestUid, release.Position, release.AdmissionSequence).ConfigureAwait(false);
            if (result.IsSuccessStatusCode && await result.Content.ReadFromJsonAsync<Release>(ct).ConfigureAwait(false) is { } receipt &&
                receipt.RideId == ride.Ride && receipt.EventId == release.EventId && receipt.RecipientSeat == release.GuestSeat &&
                receipt.RecipientUid == release.GuestUid && receipt.Position == release.Position &&
                receipt.AdmissionSequence == release.AdmissionSequence)
                Host.GameSeats.AcknowledgeHostRelease(selection, ride.Ride, release.EventId, isCurrent);
        }
    }

    private async Task<bool> BindEntryAsync(Profile profile, CoopPresenceRide ride, Guid guest, string uid, int position,
        long sequence, long observation, Func<bool> isCurrent, CancellationToken ct)
    {
        var admission = (ride.Ride, position, sequence);
        if (_boundEntries.TryGetValue(guest, out var known) && known == admission) return true;
        if (!isCurrent()) return false;
        var material = string.Create(CultureInfo.InvariantCulture, $"entry:{ride.Ride:N}:{guest:N}:{position}:{sequence}:{observation}");
        var command = new Guid(SHA256.HashData(Encoding.ASCII.GetBytes(material)).AsSpan(0, 16));
        using var result = await SendAsync(profile, "bind-entry", command, ride.Lease, ct, ride.Ride, guest, uid, position, sequence, observation)
            .ConfigureAwait(false);
        if (!result.IsSuccessStatusCode || !isCurrent()) return false;
        _boundEntries[guest] = admission;
        return true;
    }

    private async Task<bool> MaintainGuestReleaseAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
        Func<bool> isCurrent, CancellationToken ct)
    {
        if (!isCurrent() || _clock.GetUtcNow() >= ride.StartedAt.AddHours(3) ||
            ride.LocalAccountId != profile.LocalAccountId || ride.GroupName != LaunchGroup(profile, selection.Role)) return false;
        if (ReadSlot(selection)?.GuestRelease?.AttemptId != ride.Ride)
        {
            using var result = await SendAsync(profile, "release-status", Guid.NewGuid(), ride.Lease, ct, ride.Ride,
                effectiveRole: selection.Role).ConfigureAwait(false);
            if (!result.IsSuccessStatusCode) return false;
            var receipt = await result.Content.ReadFromJsonAsync<Release>(ct).ConfigureAwait(false);
            if (receipt == null || receipt.RideId != ride.Ride || receipt.RecipientSeat != selection.Seat || receipt.RecipientUid != profile.Uid)
                return false;
            Host.GameSeats.ReceiveGuestRelease(selection, ride.Ride, profile.Uid, new(receipt.RideId, receipt.EventId,
                receipt.RecipientSeat, receipt.RecipientUid, receipt.Position, receipt.AdmissionSequence), isCurrent);
        }
        if (Host.GameSeats.ReadDueGuestRelease(selection, ride.Ride) is not { } due) return ReadSlot(selection)?.GuestRelease is { Closed: false };
        return await CompleteGuestReleaseAsync(selection, profile, ride, due, isCurrent, ct).ConfigureAwait(false);
    }

    private async Task<bool> CompleteGuestReleaseAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
        CoopGameRelease due, Func<bool> isCurrent, CancellationToken ct)
    {
        bool CurrentRelease() => isCurrent() && Host.GameSeats.ReadDueGuestRelease(selection, ride.Ride)?.EventId == due.EventId;
        bool requeueRejected = false;
        var gate = WriteGate(selection);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!CurrentRelease() || ReadSlot(selection)?.Online is not { } online) return true;
            if (online.CommandId == due.EventId)
            {
                var prior = Host.ReadOnline(selection, due.EventId);
                requeueRejected = prior == CoopWriteOutcome.Rejected;
                if (prior == CoopWriteOutcome.Confirmed)
                    RememberAlternateRequeue(selection, profile, due.EventId);
                if (prior is CoopWriteOutcome.Confirmed or CoopWriteOutcome.Denied)
                    Host.GameSeats.CloseGuestRelease(selection, ride.Ride, due.EventId, CurrentRelease);
                if (!requeueRejected) return true;
            }
            else if (online.Status != CoopWriteOutcome.Rejected)
            {
                if (online.Lease != ride.Lease || !Host.RequireOnlineReadback(selection, online.CommandId) || !CurrentRelease()) return true;
                using var reply = await SendAsync(profile, "offline", OfflineReleaseCommand(due.EventId), ride.Lease, ct,
                    effectiveRole: selection.Role).ConfigureAwait(false);
                if (!reply.IsSuccessStatusCode && reply.StatusCode is not (System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.Gone))
                    return true;
                if (await Host.ReconcileOnlineAsync(selection, online.CommandId, CurrentRelease, ct).ConfigureAwait(false) != CoopWriteOutcome.Rejected)
                    return true;
            }
        }
        finally { gate.Release(); }

        if (!CurrentRelease()) return true;
        bool CanRequeue() => !profile.Main && CurrentRelease() && AlternateSettings(selection, profile).AllowsRequeue(_clock.GetLocalNow().DateTime);
        if (requeueRejected || !CanRequeue())
        {
            if (!profile.Main && ReadSlot(selection)?.Online is { Status: CoopWriteOutcome.Rejected } offline)
                await FinishAlternateOfflineAsync(selection, profile, offline.CommandId, due.EventId, ct).ConfigureAwait(false);
            Host.GameSeats.CloseGuestRelease(selection, ride.Ride, due.EventId, CurrentRelease);
            return true;
        }
        var outcome = await JoinOnlineAsync(selection, due.EventId, CanRequeue, ct).ConfigureAwait(false);
        if (outcome == CoopWriteOutcome.Confirmed && Host.ReadVerifiedOnline(selection, due.EventId) != null)
        {
            RememberAlternateRequeue(selection, profile, due.EventId);
            Host.GameSeats.CloseGuestRelease(selection, ride.Ride, due.EventId, CurrentRelease);
        }
        return true;
    }

    private void RememberAlternateRequeue(CoopSelection selection, Profile profile, Guid command)
    {
        if (profile.Main) return;
        var plan = ReadAlternatePlan(profile);
        if (plan.Schedule is { Enabled: true } settings)
            ReplaceAlternatePlan(selection, profile, plan, plan with
            {
                StartedDay = settings.ScheduledDay(_clock.GetLocalNow().DateTime) ?? plan.StartedDay,
                ScheduleOnlineCommand = command
            });
    }

    private static Guid OfflineReleaseCommand(Guid eventId) =>
        new(SHA256.HashData(Encoding.ASCII.GetBytes($"release-offline:{eventId:N}")).AsSpan(0, 16));
}
