using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    private async Task<bool> MaintainVerifiedRideFailureAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
        CancellationToken ct)
    {
        bool OwnsRide() => !ct.IsCancellationRequested && IsAuthorized(selection) && Find(selection) == profile &&
            HasUniqueSessionBinding(selection) && ride.LocalAccountId == profile.LocalAccountId && ride.OnlineCommand != Guid.Empty &&
            ReadSlot(selection) is { Online: { OperatorStopped: false } online, PresenceRide: { } current } slot &&
            slot.Selection.Role == selection.Role && online.CommandId == ride.OnlineCommand &&
            (online.Lease == ride.Lease || online.Status == CoopWriteOutcome.Rejected && online.Revision > 0) &&
            current.Ride == ride.Ride && current.Execution == ride.Execution && current.Lease == ride.Lease;
        if (!OwnsRide()) return false;
        var failure = ReadVerifiedRideFailure(selection, ride);
        if (failure == null && _pushedRideFailures.TryGetValue(ride.Ride, out var pushed) && pushed.Scope == CurrentOwnerHistoryScope())
        {
            var members = ReadRideMembers(selection, ride);
            string? responsible = members.Any(member => member.Seat == selection.Seat && member.Uid == profile.Uid &&
                member.Host == (selection.Role == LocalRole.Main))
                ? members.FirstOrDefault(member => member.Seat == pushed.Notice.ResponsibleSeat)?.Uid : null;
            // Old journals lack a roster. Match the signed history against the currently leased role.
            if (members.IsDefaultOrEmpty)
            {
                string? cursor = null;
                do
                {
                    var page = await ReadOwnerRideHistoryAsync(pushed.Scope, "", "", cursor, allRecords: false, ct).ConfigureAwait(false);
                    if (page == null || !OwnsRide()) return false;
                    var record = page.Rides.SingleOrDefault(item => item.RideId == ride.Ride);
                    if (record != null)
                    {
                        if (record.Outcome == "failed" && record.OutcomeReason == RoleProhibition &&
                            record.ResponsibleSeat == pushed.Notice.ResponsibleSeat && record.Members.Any(member =>
                                member.IsMine && member.Seat == selection.Seat && member.Uid == profile.Uid &&
                                (member.Position == 1) == (selection.Role == LocalRole.Main)))
                            responsible = record.Members.SingleOrDefault(member => member.Seat == record.ResponsibleSeat)?.Uid;
                        break;
                    }
                    if (page.Rides.Any(item => item.DepartedAt < ride.StartedAt - CoopGameSeatLedger.OutcomeEvidenceWindow)) break;
                    cursor = page.NextBefore;
                } while (cursor != null);
            }
            if (responsible == null || !OwnsRide() || pushed.Scope != CurrentOwnerHistoryScope()) return false;
            failure = RememberVerifiedRideFailure(new(selection, ride.Ride, ride.Execution, ride.Lease,
                pushed.Notice.ResponsibleSeat, responsible, pushed.Scope));
        }
        if (failure == null || !OwnsRide()) return false;

        bool Current() => OwnsRide() && failure.Scope == CurrentOwnerHistoryScope();
        if (!failure.Stopped)
        {
            bool preserve = selection.Role == LocalRole.Main && ride.DispatchedAt.HasValue &&
                _rideRules?.PreserveHostGroupOnFailure == true;
            if (!preserve && !await StopRideApplicationAsync(selection, profile, ride, Current, ct, prohibition: true).ConfigureAwait(false))
                return true;
            if (!Current()) return true;
            if (_verifiedRideFailures.TryUpdate(selection.Seat, failure with { Stopped = true }, failure))
            {
                ForgetHostRuntime(selection, ride);
                CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat, "本车因角色禁止联机结束",
                    preserve ? "保留大号配置组继续运行" : "已停止本车",
                    $"责任角色 UID {failure.ResponsibleUid}，车次 {ride.Ride:N}");
            }
        }
        if (selection.Role == LocalRole.Alternate && failure.ResponsibleSeat != selection.Seat) return false;
        var gate = WriteGate(selection);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return true;
        try
        {
            if (Current() && ReadSlot(selection)?.Online?.Status != CoopWriteOutcome.Rejected)
                await Host.ReconcileOnlineAsync(selection, ride.OnlineCommand, Current, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
        return true;
    }

    internal string? ReadModerationReason(CoopSelection selection)
    {
        var reason = ReadSlot(selection)?.Online?.TerminalReason;
        return reason is "admin-offline" or "frozen" ? reason : null;
    }

    private bool AutomaticOnlineStopped(CoopSelection selection, Profile profile)
    {
        if (ReadSlot(selection)?.Online is not { TerminalAt: { } ended } online ||
            online.TerminalReason is not ("admin-offline" or "frozen" or "host-interrupted")) return false;
        var now = _clock.GetLocalNow();
        var localEnd = TimeZoneInfo.ConvertTime(ended, _clock.LocalTimeZone).DateTime;
        if (RoleWindow(profile) is { } window)
            return window.Cycle(localEnd) == window.Cycle(now.DateTime);
        if (!profile.Main && AlternateSettings(selection, profile) is { Enabled: true } settings)
            return settings.ScheduledDay(now.DateTime) is { } day && settings.ScheduledDay(localEnd) == day;
        return DogfoodRecordReader.CurrentBusinessDay(localEnd) == DogfoodRecordReader.CurrentBusinessDay(now.DateTime);
    }

    private async Task<bool> ReconcilePushedTerminationAsync(CoopSelection selection, CancellationToken ct)
    {
        if (!_pushedTerminations.TryGetValue(selection.Seat, out var notice) ||
            ReadSlot(selection)?.Online is not { } online || online.Lease != notice.LeaseId) return false;
        var gate = WriteGate(selection);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return true;
        try
        {
            bool Current() => !ct.IsCancellationRequested && IsAuthorized(selection) &&
                _pushedTerminations.TryGetValue(selection.Seat, out var latest) && latest == notice &&
                ReadSlot(selection)?.Online is { } pending && pending.CommandId == online.CommandId && pending.Lease == notice.LeaseId;
            if (!Current()) return false;
            await Host.ReconcileOnlineAsync(selection, online.CommandId, Current, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return true; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or
            CryptographicException or UnauthorizedAccessException or OperationCanceledException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence seat={selection.Seat:N} phase=termination_readback error={error.GetType().Name}");
            return true;
        }
        finally { gate.Release(); }
    }
}
