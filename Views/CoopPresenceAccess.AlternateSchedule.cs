using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed record CoopAlternateScheduleSettings(bool Enabled, TimeOnly Start, bool Requeue, TimeOnly? Cutoff,
    int IdleMinutes, bool CloseGame, bool Logoff, bool CloseBgiOnAdmission = false)
{
    internal bool IsValid => IdleMinutes is >= 0 and <= 1440 && (!Enabled || Cutoff != Start);

    internal DateOnly? ScheduledDay(DateTime localNow)
    {
        if (!Enabled) return null;
        var startDay = DateOnly.FromDateTime(localNow);
        var time = TimeOnly.FromDateTime(localNow);
        if (Cutoff is { } end && end < Start && time < end)
            return startDay == DateOnly.MinValue ? null : startDay.AddDays(-1);
        return time >= Start && (Cutoff == null || Cutoff < Start || time < Cutoff) ? startDay : null;
    }

}

internal sealed partial class CoopPresenceAccess
{
    private sealed record AlternatePlan(string AccountId,
        Guid WaitingLease = default, DateTimeOffset? WaitingSince = null, Guid IdleOnlineCommand = default, Guid LastCleanup = default,
        Guid LastAdmissionStop = default, Guid RoleGeneration = default, CoopAlternateScheduleSettings? Schedule = null,
        DateOnly? StartedDay = null, Guid ScheduleOnlineCommand = default, DateTimeOffset? NextJoinAttemptAt = null,
        DateOnly? ManuallyStoppedDay = null, Guid ManualResumeCommand = default,
        GuestFailures? Failures = null);

    // Forced release may arrive while the guest is still submitting world requests.
    // Keep the release open until the matching script is stopped or has moved on.
    private async Task<bool> StopRideApplicationAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
        Func<bool> authorized, CancellationToken ct, bool prohibition = false, bool guestFailed = false)
    {
        if ((!prohibition && selection.Role != LocalRole.Alternate) ||
            ride.DispatchedAt is not { } dispatch || ride.HostUid is not { } uid)
            return true;
        bool Current() => !ct.IsCancellationRequested && authorized() && Find(selection) == profile &&
            Host.GameSeats.ReadPresenceRide(selection)?.Execution == ride.Execution;
        if (!Current()) return true;
        var config = App.Config;
        var account = AccountScope.Accounts(config).SingleOrDefault(a => a.Id == ride.LocalAccountId && AccountScope.UsesLocalDelivery(a));
        if (account == null) return false;
        var session = SessionService.Find(await SessionService.QueryAsync().ConfigureAwait(false), account.UserName);
        if (session == null) return prohibition;
        if (FlowRunner.BindLocalSession(account.Id, session.Id, config, Current, out var sid) is not { } owns ||
            !SoulLink.Relay.BgiSessionLaunch.TryExecutable(BgiPathResolver.GetPath(account.UserName), out var exe)) return false;
        var gate = CoopRideLaunch.InstallationGate(exe);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!owns()) return false;
            int pid = BgiTaskPreparer.FindBgiPid(session.Id, exe);
            if (pid <= 0) return _clock.GetUtcNow() - dispatch > TimeSpan.FromSeconds(10);
            using var process = BgiProcessProbe.TryOpenLive(pid);
            if (process == null) return false;
            long started = BgiProcessProbe.ReadStartedTicks(process);
            if (started < dispatch.UtcTicks || started > dispatch.AddMinutes(2).UtcTicks) return true;
            var evidence = await RunRecordStore.ReadNativeCoopSeatAsync(LanAgentLogs.RecordAccountFor(account),
                ride.GroupName, uid, dispatch, dispatch.AddHours(3), ct).ConfigureAwait(false);
            if (evidence.GroupEnded || !prohibition && (evidence.GuestPosition != 0 || evidence.GuestReturned)) return true;
            if (!prohibition && !evidence.GuestApplying) return _clock.GetUtcNow() - dispatch > TimeSpan.FromMinutes(2);
            bool Owned() => owns() && BgiTaskPreparer.FindBgiPid(session.Id, exe) == pid &&
                BgiProcessProbe.MatchesLiveSession(process, pid, session.Id, started) && BrokerSecurity.InspectProcess(pid).Sid == sid;
            if (!Owned()) return false;
            var active = BgiDataCenter.ResolvePublicActiveTask(exe, pid, new DateTime(started, DateTimeKind.Utc));
            if (active != null && (active.Kind != BgiActiveTaskKind.Group ||
                !string.Equals(active.Name, ride.GroupName, StringComparison.OrdinalIgnoreCase))) return true;
            var groupStart = DateTimeOffset.FromUnixTimeMilliseconds(evidence.GroupStartedAtMs);
            if (!prohibition && started >= groupStart.UtcTicks) return true;
            if (prohibition)
            {
                var runtime = await BgiRuntimeStatus.ReadAsync(pid, session.Id, started, ct).ConfigureAwait(false);
                if (!Owned()) return false;
                if (runtime is { } status)
                {
                    if (!status.Running && !status.TaskPaused || status.IsOneDragon) return true;
                    if (status.CurrentGroup is { Length: > 0 } runtimeGroup &&
                        !string.Equals(runtimeGroup, ride.GroupName, StringComparison.OrdinalIgnoreCase)) return true;
                }
                if (started >= groupStart.UtcTicks)
                {
                    if (active == null && !string.Equals(runtime?.CurrentGroup, ride.GroupName, StringComparison.OrdinalIgnoreCase))
                        return false;
                    groupStart = _clock.GetUtcNow();
                }
            }
            if (!Owned()) return false;
            string key = BgiTaskPreparer.ReadCancelHotkeyFor(session.Id, exe);
            bool sent = !string.IsNullOrWhiteSpace(key) &&
                (await BgiTaskPreparer.SendStopHotkeyAsync(session.Id, pid, key, ct, Owned).ConfigureAwait(false)).Sent;
            bool closed = !sent && await BgiTaskPreparer.CloseProcessesAsync(session.Id, exe, ct,
                groupStart.UtcDateTime, Owned, pid).ConfigureAwait(false);
            CoopModuleActivity.Write(account.Id, selection.Seat, "本车异常释放",
                sent ? "已发送停止申请指令，等待确认" : closed ? "已关闭本车 BetterGI" : "未确认停止，暂停复排",
                guestFailed ? $"车次 {ride.Ride:N}，小号执行失败" :
                prohibition ? $"车次 {ride.Ride:N}，同车角色禁止联机" : $"车次 {ride.Ride:N}，本车尚未进入房主世界", session.Id);
            return closed;
        }
        catch (Exception error) when (BgiProcessProbe.IsProcessReadError(error) || error is UnauthorizedAccessException)
        {
            ApplicationLog.Write("app", $"本车停止申请失败，稍后重试。车次 {ride.Ride:N}，原因 {error.GetType().Name}", $"session-{session.Id}");
            return false;
        }
        finally { gate.Release(); }
    }

    private async Task ClosePositionedBetterGiAsync(CoopSelection selection, Profile profile, CoopPresenceRide ride,
        DateTimeOffset groupStartedAt, Func<bool> authorized, CancellationToken ct)
    {
        bool Current() => authorized() && Host.GameSeats.ReadPresenceRide(selection)?.Execution == ride.Execution &&
            Find(selection) == profile && AlternateSettings(selection, profile).CloseBgiOnAdmission;
        var plan = ReadAlternatePlan(profile);
        if (plan.LastAdmissionStop == ride.Ride || !Current()) return;
        var config = App.Config;
        var account = AccountScope.Accounts(config).SingleOrDefault(a => a.Id == ride.LocalAccountId && AccountScope.UsesLocalDelivery(a));
        if (account == null || ride.DispatchedAt is not { } dispatch || groupStartedAt < dispatch || !Current()) return;
        var session = SessionService.Find(await SessionService.QueryAsync().ConfigureAwait(false), account.UserName);
        if (session == null || FlowRunner.BindLocalSession(account.Id, session.Id, config, Current, out var sid) is not { } owns || !owns()) return;
        string exe = BgiPathResolver.GetPath(account.UserName);
        if (!SoulLink.Relay.BgiSessionLaunch.TryExecutable(exe, out var fullExe)) return;
        var gate = CoopRideLaunch.InstallationGate(fullExe);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!owns()) return;
            int pid = BgiTaskPreparer.FindBgiPid(session.Id, fullExe);
            if (pid <= 0) return;
            using var process = BgiProcessProbe.TryOpenLive(pid);
            if (process == null) return;
            long started = BgiProcessProbe.ReadStartedTicks(process);
            if (started < dispatch.UtcTicks || started >= groupStartedAt.UtcTicks) return;
            bool OwnsProcess() => owns() && BgiTaskPreparer.FindBgiPid(session.Id, fullExe) == pid &&
                BgiProcessProbe.MatchesLiveSession(process, pid, session.Id, started) &&
                BrokerSecurity.InspectProcess(pid).Sid == sid;
            if (!OwnsProcess() || !ReplaceAlternatePlan(selection, profile, plan, plan with { LastAdmissionStop = ride.Ride })) return;
            var requestedAt = _clock.GetUtcNow();
            var result = await BgiStartGuard.BeforeStartAsync(session.Id, fullExe, ct, authorize: OwnsProcess,
                processStartedBeforeUtc: groupStartedAt.UtcDateTime, expectedPid: pid).ConfigureAwait(false);
            bool closed = result.Ok && result.ProcessExited;
            var closedAt = _clock.GetUtcNow();
            CoopModuleActivity.Write(account.Id, selection.Seat, "占位后关闭 BetterGI", closed ? "已关闭" : "未确认关闭",
                $"车次标识 {ride.Ride:N}", session.Id);
            if (closed)
                await RunRecordStore.CompletePositionedGuestAsync(account.UserName, ride.GroupName,
                    groupStartedAt.ToUnixTimeMilliseconds(), requestedAt, closedAt).ConfigureAwait(false);
        }
        catch (Exception error) when (BgiProcessProbe.IsProcessReadError(error) || error is UnauthorizedAccessException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence phase=close_positioned_bgi session={session.Id} ride={ride.Ride:N} error={error.GetType().Name}");
        }
        finally { gate.Release(); }
    }

    private Dictionary<Guid, AlternatePlan>? _alternatePlans;
    private string AlternatePlansFile => Path.Combine(Path.GetDirectoryName(_file)!, "alternate-state.json");

    internal CoopAlternateScheduleSettings? ReadAlternateSchedule(CoopSelection selection) =>
        Find(selection) is { Main: false } profile ? AlternateSettings(selection, profile) : null;

    internal Task SaveAlternateScheduleAsync(CoopSelection selection, CoopAlternateScheduleSettings settings) => Task.Run(() =>
    {
        if (!settings.IsValid) throw new ArgumentException("请核对小号的上线时间、截止时间和等车超时。");
        if (Find(selection) is not { Main: false } profile || !HasLaunchProfile(profile))
            throw new InvalidOperationException("请先为小号绑定本机会话和发车配置组。");
        lock (_gate)
        {
            if (_heartbeatStopped || Find(selection) != profile) throw new InvalidOperationException("当前小号绑定已变化。");
            var plan = ReadAlternatePlan(profile);
            SaveAlternatePlan(profile.Seat, plan with { Schedule = settings, RoleGeneration = RoleGeneration(profile) });
        }
        QueueHeartbeat();
    });

    internal bool OwnsAlternateSchedule(CoopSelection selection) =>
        Find(selection) is { Main: false } profile && (ReadAlternatePlan(profile).Schedule != null ||
            CoopAlternateOnlinePlan.ReadLegacy(selection, profile.LocalAccountId) != null);

    private CoopAlternateScheduleSettings AlternateSettings(CoopSelection selection, Profile profile) =>
        ReadAlternatePlan(profile).Schedule ?? CoopAlternateOnlinePlan.ReadLegacy(selection, profile.LocalAccountId)?.Settings ??
            new(false, new(4, 0), profile.Requeue, profile.Cutoff, 0, false, false);

    private bool AlternateScheduleManuallyStopped(CoopSelection selection, Profile profile) =>
        ReadAlternatePlan(profile).ManuallyStoppedDay is { } stoppedDay &&
        AlternateSettings(selection, profile).ScheduledDay(_clock.GetLocalNow().DateTime) == stoppedDay;

    private bool RecordAlternateManualStop(CoopSelection selection, Profile profile)
    {
        var now = _clock.GetLocalNow().DateTime;
        if (AlternateSettings(selection, profile).ScheduledDay(now) is not { } stoppedDay) return false;
        lock (_gate)
        {
            if (Find(selection) != profile) return false;
            var plan = ReadAlternatePlan(profile);
            if (plan.Schedule is { } saved && saved.ScheduledDay(now) != stoppedDay) return false;
            if (plan.ManuallyStoppedDay != stoppedDay || plan.ManualResumeCommand != Guid.Empty)
                SaveAlternatePlan(profile.Seat, plan with
                {
                    RoleGeneration = RoleGeneration(profile),
                    ManuallyStoppedDay = stoppedDay, ManualResumeCommand = default,
                });
            return true;
        }
    }

    private AlternatePlan ImportAlternateSchedule(CoopSelection selection, Profile profile)
    {
        var plan = ReadAlternatePlan(profile);
        if (plan.Schedule != null || CoopAlternateOnlinePlan.ReadLegacy(selection, profile.LocalAccountId) is not { } legacy)
            return plan;
        var online = ReadSlot(selection)?.Online;
        bool owned = online != null && legacy.Command != Guid.Empty && online.CommandId == legacy.Command;
        var updated = plan with
        {
            RoleGeneration = RoleGeneration(profile),
            Schedule = legacy.Settings,
            ScheduleOnlineCommand = owned ? legacy.Command : default,
            StartedDay = owned && legacy.AttemptedAt is { } at ? legacy.Settings.ScheduledDay(at) : null
        };
        return ReplaceAlternatePlan(selection, profile, plan, updated) ? ReadAlternatePlan(profile) : plan;
    }

    private AlternatePlan ReadAlternatePlan(Profile profile)
    {
        lock (_gate)
        {
            var plans = LoadAlternatePlans();
            return plans.GetValueOrDefault(profile.Seat) is { } saved && saved.AccountId == profile.LocalAccountId &&
                (saved.RoleGeneration == RoleGeneration(profile) || saved.RoleGeneration == Guid.Empty && profile.RoleGeneration == Guid.Empty)
                ? saved : new(profile.LocalAccountId);
        }
    }

    private Dictionary<Guid, AlternatePlan> LoadAlternatePlans()
    {
        if (_alternatePlans != null) return _alternatePlans;
        try
        {
            using var file = File.OpenRead(AlternatePlansFile);
            var plans = JsonSerializer.Deserialize<Dictionary<Guid, AlternatePlan>>(file);
            if (plans == null || plans.Any(row => row.Key == Guid.Empty || string.IsNullOrWhiteSpace(row.Value?.AccountId)))
                throw new IOException("小号排程配置无效。");
            return _alternatePlans = plans;
        }
        catch (FileNotFoundException) { return _alternatePlans = new(); }
        catch (DirectoryNotFoundException) { return _alternatePlans = new(); }
    }

    private void SaveAlternatePlan(Guid seat, AlternatePlan plan)
    {
        var path = AlternatePlansFile;
        var updated = new Dictionary<Guid, AlternatePlan>(LoadAlternatePlans()) { [seat] = plan };
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, updated);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            _alternatePlans = updated;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private bool ReplaceAlternatePlan(CoopSelection selection, Profile profile, AlternatePlan expected, AlternatePlan updated)
    {
        if (expected == updated) return true;
        lock (_gate)
        {
            if (Find(selection) != profile || ReadAlternatePlan(profile) != expected) return false;
            SaveAlternatePlan(profile.Seat, updated with { RoleGeneration = RoleGeneration(profile) });
            return true;
        }
    }

    private async Task MaintainAlternateScheduleAsync(CoopSelection selection, bool stillWaiting, CancellationToken ct)
    {
        if (Find(selection) is not { Main: false } profile || !HasLaunchProfile(profile)) return;
        try
        {
            var plan = ImportAlternateSchedule(selection, profile);
            var settings = AlternateSettings(selection, profile);
            bool Current() => !ct.IsCancellationRequested && Find(selection) == profile && AlternateSettings(selection, profile) == settings &&
                !AutomaticOnlineStopped(selection, profile);
            if (!Current()) return;
            DateOnly? Day() => settings.ScheduledDay(_clock.GetLocalNow().DateTime);
            bool TimedOut(AlternatePlan candidate) => settings.IdleMinutes > 0 && candidate.WaitingSince is { } since &&
                _clock.GetUtcNow() - since >= TimeSpan.FromMinutes(settings.IdleMinutes);
            bool CutoffDue(AlternatePlan candidate, Guid command) => settings.Enabled && settings.Cutoff.HasValue &&
                candidate.ScheduleOnlineCommand == command && !Day().HasValue;
            var slot = ReadSlot(selection);
            var online = slot?.Online;
            if (online is { Status: CoopWriteOutcome.Confirmed } && slot is { Canceled: false } &&
                Host.ReadVerifiedOnline(selection, online.CommandId) != null)
            {
                var observed = plan;
                if (Day() is { } currentDay)
                {
                    observed = observed with { StartedDay = currentDay, ScheduleOnlineCommand = online.CommandId };
                    // A delayed confirmation is valid only for the exact manual request.
                    if (plan.ManuallyStoppedDay == currentDay && plan.ManualResumeCommand != Guid.Empty &&
                        plan.ManualResumeCommand == online.CommandId)
                        observed = observed with { ManuallyStoppedDay = null, ManualResumeCommand = default };
                }
                if (settings.IdleMinutes > 0 && stillWaiting && online.Lease != observed.WaitingLease)
                    observed = observed with { WaitingLease = online.Lease, WaitingSince = _clock.GetUtcNow() };
                if (stillWaiting && (TimedOut(observed) || CutoffDue(observed, online.CommandId)))
                    observed = observed with { IdleOnlineCommand = online.CommandId };
                if (!ReplaceAlternatePlan(selection, profile, plan, observed)) return;
                plan = ReadAlternatePlan(profile);
            }

            if (plan.IdleOnlineCommand != Guid.Empty)
            {
                if (online?.CommandId != plan.IdleOnlineCommand)
                {
                    ReplaceAlternatePlan(selection, profile, plan, plan with { IdleOnlineCommand = default });
                    return;
                }
                if (online.Status != CoopWriteOutcome.Rejected && !slot!.Canceled &&
                    !TimedOut(plan) && !CutoffDue(plan, online.CommandId))
                {
                    ReplaceAlternatePlan(selection, profile, plan, plan with { IdleOnlineCommand = default });
                    return;
                }
                if (online.Status == CoopWriteOutcome.Rejected || (slot!.Canceled || stillWaiting) &&
                    await OfflineAsync(selection, ct, () => Current() && (ReadSlot(selection)?.Canceled == true ||
                        TimedOut(plan) || CutoffDue(plan, online.CommandId)), online.CommandId,
                        AlternateCommand(selection, $"waiting-offline:{online.CommandId:N}"), onlyIdle: true).ConfigureAwait(false))
                {
                    await FinishAlternateOfflineAsync(selection, profile, online.CommandId,
                        AlternateCommand(selection, $"idle-cleanup:{online.CommandId:N}"), ct, reason: TimedOut(plan)
                            ? $"等车超时 {settings.IdleMinutes} 分钟" : $"到达截止时间 {settings.Cutoff:HH:mm}").ConfigureAwait(false);
                    var latest = ReadAlternatePlan(profile);
                    ReplaceAlternatePlan(selection, profile, latest, latest with { IdleOnlineCommand = default });
                }
                return;
            }

            if (App.IsCoopClient && !App.CoopClientAuthorized ||
                plan.Schedule == null || Day() is not { } scheduledDay || plan.StartedDay == scheduledDay ||
                plan.ManuallyStoppedDay == scheduledDay || !HasUniqueSessionBinding(selection) ||
                slot?.HasPendingPresenceGuestRelease == true || online is { Status: not CoopWriteOutcome.Rejected } ||
                plan.NextJoinAttemptAt is { } retryAt && retryAt > _clock.GetUtcNow() || !HasRoleImage(selection)) return;

            var command = Guid.NewGuid();
            bool MayJoin()
            {
                if (App.IsCoopClient && !App.CoopClientAuthorized || !Current() || Day() != scheduledDay) return false;
                var current = ReadAlternatePlan(profile);
                return current.Failures?.Paused != true && current.StartedDay != scheduledDay && current.ManuallyStoppedDay != scheduledDay;
            }
            if (!MayJoin() || !ReplaceAlternatePlan(selection, profile, plan, plan with
                { ScheduleOnlineCommand = command, NextJoinAttemptAt = _clock.GetUtcNow().AddMinutes(1) })) return;
            bool LoginStillExpected() => MayJoin() && ReadAlternatePlan(profile).ScheduleOnlineCommand == command;
            if (ScheduledSessionRules is { } rules && await rules.PrepareScheduledSessionAsync(
                profile.LocalAccountId, selection.Seat, LoginStillExpected, ct).ConfigureAwait(false) == null) return;
            var outcome = await JoinScheduledOnlineAsync(selection, command, LoginStillExpected, ct).ConfigureAwait(false);
            if (outcome == CoopWriteOutcome.Confirmed && ReadSlot(selection)?.Online is { } confirmed &&
                Host.ReadVerifiedOnline(selection, confirmed.CommandId) != null)
            {
                RememberAlternateOnline(selection, profile, scheduledDay, confirmed.CommandId);
                CoopModuleActivity.Write(profile.LocalAccountId, selection.Seat, "小号定时上线", "大厅已确认上线");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or HttpRequestException or
            CryptographicException or InvalidOperationException or OperationCanceledException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence phase=alternate_schedule error={ex.GetType().Name} account={profile.LocalAccountId}");
        }
    }

    private void RememberAlternateOnline(CoopSelection selection, Profile profile, DateOnly day, Guid command)
    {
        var plan = ReadAlternatePlan(profile);
        if (plan.Schedule is { Enabled: true })
            ReplaceAlternatePlan(selection, profile, plan, plan with { StartedDay = day, ScheduleOnlineCommand = command });
    }

    internal async Task<bool> OfflineAlternateWaitingAsync(CoopSelection selection, Guid command,
        Func<bool> current, CancellationToken ct)
    {
        var gate = RoleGate(selection);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!current() || Find(selection) is not { Main: false } profile) return false;
            bool offline = ReadSlot(selection)?.Online is { Status: not CoopWriteOutcome.Rejected } online
                ? await OfflineAsync(selection, ct, current, online.CommandId, command, onlyIdle: true).ConfigureAwait(false)
                : Host.Read(selection).Online == CoopWriteOutcome.Rejected;
            if (!offline || !current()) return false;

            ImportAlternateSchedule(selection, profile);
            lock (_gate)
            {
                if (Find(selection) != profile) return false;
                var plan = ReadAlternatePlan(profile);
                if (plan.Schedule?.ScheduledDay(_clock.GetLocalNow().DateTime) is { } day)
                    return ReplaceAlternatePlan(selection, profile, plan, plan with { StartedDay = day, ScheduleOnlineCommand = default });
                return true;
            }
        }
        finally { gate.Release(); }
    }

    private async Task FinishAlternateOfflineAsync(CoopSelection selection, Profile profile, Guid onlineCommand, Guid eventId,
        CancellationToken ct, bool runCleanup = true, string? reason = null)
    {
        var plan = ReadAlternatePlan(profile);
        var settings = AlternateSettings(selection, profile);
        bool Offline() => !ct.IsCancellationRequested && Find(selection) == profile && AlternateSettings(selection, profile) == settings &&
            ReadSlot(selection)?.Online is { Status: CoopWriteOutcome.Rejected } current && current.CommandId == onlineCommand;
        if (plan.LastCleanup == eventId || !Offline() ||
            !ReplaceAlternatePlan(selection, profile, plan, plan with
            {
                LastCleanup = eventId,
                WaitingLease = default,
                WaitingSince = null
            })) return;
        CoopModuleActivity.Write(profile.LocalAccountId, selection.Seat, "小号下线", "已确认下线", reason);
        if (!runCleanup) return;
        bool logoff = !App.IsCoopClient && settings.Logoff;
        if (!settings.CloseGame && !logoff) return;

        var config = App.Config;
        var account = AccountScope.Accounts(config).SingleOrDefault(account => account.Id == profile.LocalAccountId && AccountScope.UsesLocalDelivery(account));
        if (account == null || !Offline()) return;
        bool SafeToClose() => ReferenceEquals(config, App.Config) && account.Id == profile.LocalAccountId && Offline() &&
            !AuthorizedSeats().Any(seat => seat.Selection != selection && ReadRoleSettings(seat.Selection)?.LocalAccountId == account.Id &&
                Host.Read(seat.Selection).Online is CoopWriteOutcome.Confirmed or CoopWriteOutcome.Unknown or CoopWriteOutcome.Pending);
        var session = SessionService.Find(await SessionService.QueryAsync().ConfigureAwait(false), account.UserName);
        if (session == null || FlowRunner.BindLocalSession(account.Id, session.Id, config, SafeToClose, out _) is not { } ownsSession || !ownsSession()) return;
        if (settings.CloseGame)
        {
            var result = await BgiTaskPreparer.PrepareAsync(session.Id, "", false, true, 1, ct, ownsSession).ConfigureAwait(false);
            CoopModuleActivity.Write(profile.LocalAccountId, selection.Seat, "关闭原神", result.Ok ? "已关闭" : "未确认关闭");
        }
        if (logoff && ownsSession() && ModuleMessaging.SessionOperation is { } operate)
        {
            var target = ModuleMessaging.RdpTarget.From(account);
            var local = RdpSessionOperation.FindLocal(target.User, target.Login, target.SessionId);
            if (local.error != null || local.session is not { } login || login.Id != session.Id || !ownsSession()) return;
            var result = await operate(target.Id, target.User, false, ownsSession, ModuleMessaging.RdpLogoffStamp(target, login)).ConfigureAwait(false);
            CoopModuleActivity.Write(profile.LocalAccountId, selection.Seat, "注销会话", result.ok ? "已确认注销" : "未确认注销");
        }
    }

    private static Guid AlternateCommand(CoopSelection selection, string eventKey) => new(SHA256.HashData(Encoding.ASCII.GetBytes(
        $"alternate-schedule:{selection.Seat:N}:{eventKey}")).AsSpan(0, 16));
}
