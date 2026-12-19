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
    private sealed record GuestFailures(Guid Ride, int Count, Guid Manual = default)
    {
        internal bool Paused => Count >= 2;
    }

    internal bool GuestRequeuePaused(CoopSelection selection) =>
        Find(selection) is { } profile && ReadAlternatePlan(profile).Failures?.Paused == true;

    private void RecordGuestResult(CoopSelection selection, Profile profile, Guid ride, bool success)
    {
        lock (_gate)
        {
            if (Find(selection) != profile || selection.Role != LocalRole.Alternate) return;
            var plan = ReadAlternatePlan(profile);
            if (success && plan.Failures == null || !success && plan.Failures?.Ride == ride) return;
            GuestFailures? next = success ? null : new(ride, Math.Min(2, (plan.Failures?.Count ?? 0) + 1));
            if (!ReplaceAlternatePlan(selection, profile, plan, plan with { Failures = next })) return;
            if (next?.Paused == true)
                CoopModuleActivity.Write(profile.LocalAccountId, selection.Seat, "小号暂停复排",
                    "已连续两车执行失败，请检查启动和占位设置后手动上线", $"车次 {ride:N}");
        }
    }

    private void ConfirmGuestResume(CoopSelection selection, Profile profile, Guid command)
    {
        lock (_gate)
        {
            if (command == Guid.Empty || Find(selection) != profile) return;
            var plan = ReadAlternatePlan(profile);
            if (plan.Failures is { Paused: true } failures && failures.Manual == command &&
                Host.ReadVerifiedOnline(selection, command) != null)
                ReplaceAlternatePlan(selection, profile, plan, plan with { Failures = null });
        }
    }

    private sealed record NextRoleReceipt(Guid Room, Guid Seat, string Role);
    private readonly ConcurrentDictionary<Guid, (CoopMainRoleWindow Window, LocalRole Role, DateTimeOffset RetryAt)> _roleWindowRetries = new();
    private readonly CoopMainRoleManualStops _mainRoleManualStops;

    internal CoopSelection ConfiguredRole(CoopSelection selection) => Find(selection) is { } profile ? Seat(profile).Selection : selection;

    internal CoopSelection CurrentLeaseRole(CoopSelection selection) =>
        Find(selection) is { } profile ? Seat(profile, FrozenLeaseRole(profile)).Selection : selection;

    internal CoopMainRoleWindow? RoleWindow(CoopSelection selection) =>
        Find(selection) is { } profile ? RoleWindow(profile) : null;

    internal TimeOnly? StoppedUntilNextStart(CoopSelection selection) =>
        Find(selection) is { } profile && RoleWindow(profile) is { } window &&
        RoleWindowManuallyStopped(profile, window, _clock.GetLocalNow().DateTime) ? window.Start : null;

    private CoopMainRoleWindow? RoleWindow(Profile profile) =>
        UsesStandby(profile) && _rideRules is ICoopMainRoleWindowSource source &&
        CoopMainOnlineKey.TryFrom(Seat(profile).Selection, out var key) && !string.IsNullOrEmpty(profile.LocalAccountId)
            ? source.RoleWindow(key, profile.LocalAccountId) : null;

    // Optional rule supplied by the active module. Older modules have time-only windows.
    private string? GuestWindowBlock(Profile profile, DateTime now) =>
        _rideRules is IServiceProvider services &&
        services.GetService(typeof(Func<string, DateTime, string>)) is Func<string, DateTime, string?> check
            ? check(profile.LocalAccountId, now) : null;

    private bool RoleWindowGuestConfirmed(Profile profile, CoopMainRoleWindow window, DateTime localTime) =>
        _rideRules is ICoopMainRoleWindowSource source && CoopMainOnlineKey.TryFrom(Seat(profile).Selection, out var key) &&
        source.GuestCycleConfirmed(key, profile.LocalAccountId, window, window.Cycle(localTime));

    private void RememberRoleWindowGuest(Profile profile, CoopMainRoleWindow window, DateTime localTime)
    {
        if (_rideRules is ICoopMainRoleWindowSource source && CoopMainOnlineKey.TryFrom(Seat(profile).Selection, out var key))
            source.ConfirmGuestCycle(key, profile.LocalAccountId, window, window.Cycle(localTime));
    }

    private string? RoleWindowStopBinding(Profile profile) =>
        CoopMainOnlineKey.TryFrom(Seat(profile).Selection, out var key) && !string.IsNullOrEmpty(profile.LocalAccountId)
            ? key.FlowId + "/" + profile.LocalAccountId : null;

    private bool RoleWindowManuallyStopped(Profile profile, CoopMainRoleWindow window, DateTime localTime)
        => RoleWindowStopBinding(profile) is { } binding && _mainRoleManualStops.Contains(binding, window, localTime);

    // Called with the role gate held, before dropping the lease. Reconnect and lease-specific
    // cancellation keep their existing behavior and do not record operator intent.
    private bool RecordMainRoleManualStop(Profile profile)
    {
        if (RoleWindow(profile) is not { } window || RoleWindowStopBinding(profile) is not { } binding) return false;
        _mainRoleManualStops.Record(binding, window, _clock.GetLocalNow().DateTime);
        return true;
    }

    private LocalRole FrozenLeaseRole(Profile profile) =>
        ReadSlot(Seat(profile).Selection) is { } room &&
        (room.Online is { Status: CoopWriteOutcome.Confirmed or CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown } ||
            room.HasPendingPresenceGuestRelease)
            ? room.Selection.Role : profile.Main ? LocalRole.Main : LocalRole.Alternate;

    private static bool UsesStandby(Profile profile) => profile.Main && !string.IsNullOrWhiteSpace(profile.StandbyGroupName);

    private static string LaunchGroup(Profile profile, LocalRole role) =>
        profile.Main && role == LocalRole.Alternate ? profile.StandbyGroupName : profile.GroupName;

    internal Task<CoopWriteOutcome> JoinOnlineAsync(CoopSelection requested, Guid command, Func<bool> authorize, CancellationToken ct)
        => JoinWithRoleGateAsync(requested, command, authorize, ct, manual: true);

    internal Task<CoopWriteOutcome> JoinScheduledOnlineAsync(CoopSelection requested, Guid command, Func<bool> authorize, CancellationToken ct)
        => JoinWithRoleGateAsync(requested, command, authorize, ct, manual: false);

    private async Task<CoopWriteOutcome> JoinWithRoleGateAsync(CoopSelection requested, Guid command, Func<bool> authorize,
        CancellationToken ct, bool manual)
    {
        var gate = RoleGate(requested);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var outcome = await JoinWithConfiguredRoleAsync(requested, command, authorize, ct, manual).ConfigureAwait(false);
            if (manual)
            {
                if (command != Guid.Empty && !ct.IsCancellationRequested && authorize() &&
                    Find(requested) is { } binding &&
                    ReadSlot(requested) is { Canceled: false, Selection.Role: LocalRole.Alternate, Online: { } receipt })
                {
                    lock (_gate)
                    {
                        var plan = ReadAlternatePlan(binding);
                        if (plan.Failures is { Paused: true } failures && receipt.CommandId == command &&
                            outcome is CoopWriteOutcome.Confirmed or CoopWriteOutcome.Unknown or CoopWriteOutcome.Pending)
                            ReplaceAlternatePlan(requested, binding, plan, plan with { Failures = failures with { Manual = command } });
                        if (outcome == CoopWriteOutcome.Confirmed)
                            ConfirmGuestResume(CurrentLeaseRole(requested), binding, receipt.CommandId);
                    }
                }
                if (command != Guid.Empty && !ct.IsCancellationRequested && authorize() &&
                    Find(requested) is { Main: false } profile &&
                    ReadSlot(requested) is { Canceled: false, Online: { } online })
                {
                    bool confirmed = outcome == CoopWriteOutcome.Confirmed &&
                        Host.ReadVerifiedOnline(requested, online.CommandId) != null;
                    lock (_gate)
                    {
                        // A schedule tick may also update waiting times while the request is in flight.
                        if (Find(requested) == profile && AlternateScheduleManuallyStopped(requested, profile))
                        {
                            var plan = ReadAlternatePlan(profile);
                            if (confirmed && (online.CommandId == command ||
                                plan.ManualResumeCommand != Guid.Empty && online.CommandId == plan.ManualResumeCommand))
                                ReplaceAlternatePlan(requested, profile, plan, plan with
                                {
                                    ManuallyStoppedDay = null, ManualResumeCommand = default,
                                    StartedDay = plan.ManuallyStoppedDay, ScheduleOnlineCommand = online.CommandId
                                });
                            else if (online.CommandId == command && outcome is CoopWriteOutcome.Unknown or CoopWriteOutcome.Pending)
                                ReplaceAlternatePlan(requested, profile, plan, plan with { ManualResumeCommand = command });
                        }
                    }
                }
                ApplicationLog.Write("app", $"feature=coop_presence phase=manual_join seat={requested.Seat:N} attempt={command:N} result={outcome}");
            }
            return outcome;
        }
        finally { gate.Release(); }
    }

    private async Task<CoopWriteOutcome> JoinWithConfiguredRoleAsync(CoopSelection requested, Guid command, Func<bool> authorize,
        CancellationToken ct, bool manual = false, Guid resumeRoster = default)
    {
        Task<CoopWriteOutcome> Join(CoopSelection target, Func<bool> allowed) =>
            resumeRoster != Guid.Empty && target.Role == LocalRole.Main
                ? Host.ResumeRosterAsync(target, command, allowed, ct, resumeRoster)
                : Host.SetOnlineAsync(target, command, allowed, ct);
        if (!authorize() || Find(requested) is not { } profile) return CoopWriteOutcome.Rejected;
        var configured = Seat(profile).Selection;
        var window = RoleWindow(profile);
        var now = _clock.GetLocalNow().DateTime;
        bool Paused(LocalRole role) => !manual && role == LocalRole.Alternate && ReadAlternatePlan(profile).Failures?.Paused == true;
        if (Paused(window?.RoleAt(now) ?? configured.Role)) return CoopWriteOutcome.Rejected;
        if (!manual && (AutomaticOnlineStopped(configured, profile) || window != null && RoleWindowManuallyStopped(profile, window, now) ||
            !profile.Main && AlternateScheduleManuallyStopped(configured, profile)))
            return CoopWriteOutcome.Rejected;
        var current = CurrentLeaseRole(configured);
        var status = Host.Read(current);
        if (status.Online is CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown)
        {
            var reconciled = await Host.ReconcileOnlineAsync(current, authorize, ct).ConfigureAwait(false);
            if (manual)
                ApplicationLog.Write("app", $"feature=coop_presence phase=manual_reconcile seat={current.Seat:N} attempt={command:N} previous={status.Online} result={reconciled}");
            if (reconciled == CoopWriteOutcome.Confirmed && ReadLease(current) == null)
                return CoopWriteOutcome.Unknown;
            if (reconciled != CoopWriteOutcome.Rejected) return reconciled;
        }
        if (!manual && AutomaticOnlineStopped(configured, profile)) return CoopWriteOutcome.Rejected;
        if (ReadLease(current) is not null) return CoopWriteOutcome.Confirmed;
        if (!HasUniqueSessionBinding(configured)) return CoopWriteOutcome.Rejected;
        if (!UsesStandby(profile))
            return await Join(configured, authorize).ConfigureAwait(false);

        if (!RemoteLink.State.SignedIn) return CoopWriteOutcome.Denied;
        if (window != null)
        {
            var scheduledRole = window.RoleAt(now);
            if (scheduledRole == LocalRole.Alternate && GuestWindowBlock(profile, now) != null)
                return CoopWriteOutcome.Rejected;
            if (!window.AllowsJoin(now, RoleWindowGuestConfirmed(profile, window, now),
                RoleWindowManuallyStopped(profile, window, now), manual))
                return CoopWriteOutcome.Rejected;
            var result = await Join(Seat(profile, scheduledRole).Selection,
                () => authorize() && Find(requested) == profile && RoleWindow(profile) == window &&
                    _clock.GetLocalNow().DateTime is var currentTime && window.RoleAt(currentTime) == scheduledRole &&
                    window.Cycle(currentTime) == window.Cycle(now) &&
                    (scheduledRole != LocalRole.Alternate || GuestWindowBlock(profile, currentTime) == null) &&
                    (manual || !RoleWindowManuallyStopped(profile, window, currentTime))).ConfigureAwait(false);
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
                {
                    ApplicationLog.Write("app", $"feature=coop_presence phase=next_role seat={profile.Seat:N} result=not_sent http={(int)response.StatusCode}");
                    return response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                        ? CoopWriteOutcome.Denied : CoopWriteOutcome.Rejected;
                }

                LocalRole role = decision.Role == "alternate" ? LocalRole.Alternate : LocalRole.Main;
                if (Paused(role)) return CoopWriteOutcome.Rejected;
            if (role == attempted) return CoopWriteOutcome.RoleMismatch;
                attempted = role;
                var effective = Seat(profile, role).Selection;
                var outcome = await Join(effective, () => authorize() && Find(requested) == profile).ConfigureAwait(false);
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

    internal string ExplainRejectedManualJoin(CoopSelection selection)
    {
        if (Find(selection) is not { } profile || !HasUniqueSessionBinding(selection))
            return "上线未提交，请核对角色是否绑定唯一的 Windows 会话。";
        var now = _clock.GetLocalNow().DateTime;
        if (RoleWindow(profile)?.RoleAt(now) == LocalRole.Alternate && GuestWindowBlock(profile, now) is { } reason)
            return reason;
        if (RoleWindow(profile) is { } window &&
            !window.AllowsJoin(now, RoleWindowGuestConfirmed(profile, window, now), stopped: false, manual: true))
            return "当前已进入房主时段，本轮还没有确认占位角色上线。";
        return "上线请求未获准，请检查远程账号、角色设置或联机日志后重试。";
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
            window.Cycle(currentTime) == window.Cycle(start) && !RoleWindowManuallyStopped(profile, window, currentTime) &&
            (role != LocalRole.Alternate || ReadAlternatePlan(profile).Failures?.Paused != true && GuestWindowBlock(profile, currentTime) == null) &&
            !AutomaticOnlineStopped(configured, profile);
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
                    slot.HasPendingPresenceGuestRelease || slot.PresenceRide?.Lease == online.Lease ||
                    _pushedAssignments.TryGetValue(configured.Seat, out var assigned) && assigned.LeaseId == online.Lease)
                    return;
                if (!await LeaveIdleForRoleWindowAsync(slot.Selection, profile, online.CommandId, online.Lease, Current, ct)
                    .ConfigureAwait(false)) return;
            }
            else if (slot?.HasPendingPresenceGuestRelease == true) return;

            if (!Current() || !HasRoleImage(configured)) return;
            var now = _clock.GetLocalNow();
            if (role == LocalRole.Main && ReadSlot(configured)?.PresenceRide is { } hosted &&
                hosted.StartedAt.ToOffset(now.Offset).DateTime >= window.CurrentHostPhaseStart(now.DateTime) &&
                (HasCompletedHostedRide(configured, hosted.CompletedOnlineCommand) ||
                 _rideRules is ICoopMainRoleWindowSource source && source.HoldRoleWindowAfterRide(this, configured, hosted))) return;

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
