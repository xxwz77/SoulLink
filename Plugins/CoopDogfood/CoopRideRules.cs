using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRideRules(IBetterGiGroupLaunchHost groups, CoopLaunchSettings launchSettings, CoopManualHostTasks manualHostTasks) :
    ICoopRideRules, ICoopScheduledSessionRules, ICoopMainRoleWindowSource, IServiceProvider
{
    private static readonly Func<CoopPresenceAccess, CoopSelection, bool>? ReadGuestPause =
        typeof(CoopPresenceAccess).GetMethod("GuestRequeuePaused",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null, [typeof(CoopSelection)], null)?.CreateDelegate<Func<CoopPresenceAccess, CoopSelection, bool>>();

    internal static bool GuestPaused(CoopPresenceAccess access, CoopSelection selection) =>
        ReadGuestPause?.Invoke(access, selection) == true;

    private readonly CoopLaunchQueue _launchQueue = launchSettings.Queue;
    private readonly CoopMainRoleCycleStore _roleCycles = new(AppIdentity.DataDir);
    public bool ProvidesAlternateLaunch(string group) => group == IndependentGuestGroup;
    public bool PreserveHostGroupOnFailure => false;
    public bool LocalGroupCompleted(CoopSelection selection, CoopPresenceRide ride) =>
        manualHostTasks.LocalGroupCompleted(selection, ride);
    internal bool IsCoolingDown => _launchQueue.IsCoolingDown || GuestsBusy;

    object? IServiceProvider.GetService(Type type) => type == typeof(Func<string, DateTime, string>)
        ? (Func<string, DateTime, string?>)CoopSoloPrerequisite.WaitingReason : null;

    // Keep the module-side guard for desktops without the optional pre-join hook.
    private string? StandbyBlock(Guid seat, string accountId, DateTime now, bool assignedGuest = false)
    {
        if (Presence is not { } access) return null;
        var candidate = access.ConfiguredSeats().FirstOrDefault(item => item.Selection.Seat == seat);
        if (candidate == null || !CoopMainOnlineKey.TryFrom(candidate.Selection, out var key) ||
            RoleWindow(key, accountId) is not { } window || !assignedGuest && window.RoleAt(now) != LocalRole.Alternate)
            return null;
        return CoopSoloPrerequisite.WaitingReason(accountId, now);
    }

    public CoopMainRoleWindow? RoleWindow(CoopMainOnlineKey key, string accountId) => launchSettings.RoleWindow(key, accountId);
    public bool HoldRoleWindowAfterRide(CoopPresenceAccess access, CoopSelection selection, CoopPresenceRide ride) =>
        manualHostTasks.HoldRoleWindowAfterRide(access, selection, ride);
    public bool GuestCycleConfirmed(CoopMainOnlineKey key, string accountId, CoopMainRoleWindow window, DateOnly cycle) =>
        _roleCycles.Confirmed(CoopLaunchSettings.RoleWindowKey(key, accountId), window, cycle);
    public void ConfirmGuestCycle(CoopMainOnlineKey key, string accountId, CoopMainRoleWindow window, DateOnly cycle) =>
        _roleCycles.Record(CoopLaunchSettings.RoleWindowKey(key, accountId), window, cycle);

    public async Task<int?> PrepareScheduledSessionAsync(string accountId, Guid seat, Func<bool> current, CancellationToken ct)
    {
        if (StandbyBlock(seat, accountId, DateTime.Now) != null) return null;
        var config = App.Config;
        var account = CoopRideLaunch.LocalAccounts().SingleOrDefault(candidate => candidate.Id == accountId);
        if (account == null) return null;
        bool Allowed() => !ct.IsCancellationRequested && ReferenceEquals(App.Config, config) &&
            AccountScope.UsesLocalDelivery(account) && current();
        async Task<int?> ReadLoginAsync()
        {
            if (!Allowed()) return null;
            string user = SessionService.BareName(account.UserName);
            int expected = App.IsCoopClient || AccountScope.IsPrimaryUser(account, config)
                ? SessionService.CurrentSessionId : account.SessionId;
            var matches = (await SessionService.QueryAsync().ConfigureAwait(false)).Where(session =>
                (session.IsActive || session.IsDisconnected) && (expected <= 0 || session.Id == expected) &&
                string.Equals(SessionService.BareName(session.UserName), user, StringComparison.OrdinalIgnoreCase) &&
                FlowRunner.BindLocalSession(accountId, session.Id, config, Allowed, out _) is { } owns && owns())
                .Take(2).ToArray();
            return matches.Length == 1 ? matches[0].Id : null;
        }
        void Log(string result, string? reason = null, int? sessionId = null) =>
            CoopModuleActivity.Write(accountId, seat, "狗粮排程会话准备", result, reason, sessionId);

        if (await ReadLoginAsync().ConfigureAwait(false) is { } existing) return existing;
        if (!Allowed()) return null;
        if (App.IsCoopClient || ModuleMessaging.ScheduledSessionLogin is not { } request)
        {
            Log("等待 Windows 登录", "此运行方式无法请求登录其他 Windows 会话。");
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        bool CanRequest() => !deadline.IsCancellationRequested && Allowed();
        try
        {
            Log("目标会话未登录，正在请求自动登录");
            var response = await request(accountId, CanRequest, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            if (!response.ok)
            {
                Log("未确认登录", response.msg);
                return null;
            }
            while (CanRequest())
            {
                if (await ReadLoginAsync().ConfigureAwait(false) is { } confirmed && CanRequest())
                {
                    Log("已确认 Windows 登录，继续排程", sessionId: confirmed);
                    return confirmed;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token).ConfigureAwait(false);
            }
            return null;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (Allowed()) Log("等待 Windows 登录超时");
            return null;
        }
        finally { deadline.Cancel(); }
    }

    public async Task<bool> LaunchAsync(CoopRideRequest ride, Func<bool> current, CancellationToken ct)
    {
        CoopModuleActivity.Write(ride.AccountId, ride.Seat, "发车执行", "收到发车指令", $"车次标识 {ride.Ride:N}");
        if (FindOwnMember(ride.Seat, ride.Members) is { Position: > 1 } &&
            StandbyBlock(ride.Seat, ride.AccountId, DateTime.Now, assignedGuest: true) is { } reason)
        {
            CoopModuleActivity.Write(ride.AccountId, ride.Seat, "发车执行", "暂缓占位", reason);
            return false;
        }
        departures.TryRemove(ride.Seat, out _);
        using var dispatch = await launchSettings.Standby.For(ride.AccountId).DispatchAsync(ct).ConfigureAwait(false);
        if (!current() || ct.IsCancellationRequested) return false;
        switch (SelectRideExecutor(ride.Group, launchSettings.IndependentGuest(ride.AccountId), ride.Seat, ride.Members))
        {
            case null:
                CoopModuleActivity.Write(ride.AccountId, ride.Seat, "发车执行",
                    "发车名单、席位或执行方式与当前配置不一致，取消发车", $"车次标识 {ride.Ride:N}");
                return false;
            case RideExecutor.IndependentGuest:
                return await LaunchGuestAsync(ride, current, ct).ConfigureAwait(false);
        }
        return await LaunchGroupAsync(ride, current, ct, null).ConfigureAwait(false);
    }

    private async Task<bool> LaunchGroupAsync(CoopRideRequest ride, Func<bool> current, CancellationToken ct, Departure? retry)
    {
        byte[]? Match(byte[] bytes) => TryPrepare(bytes, ride.Seat, ride.Members, out var updated) ? updated : null;
        string reference = $"车次标识 {ride.Ride:N}";
        void Log(string result, int? sessionId = null) =>
            CoopModuleActivity.Write(ride.AccountId, ride.Seat, "发车执行", result, reference, sessionId);
        bool host = FindOwnMember(ride.Seat, ride.Members) is { Position: 1 };
        var attempt = new Departure(ride, current, launchSettings, launchSettings.RecoveryFor(ride.AccountId), retry != null);
        bool closeGame = launchSettings.CloseGameBeforeLaunch(ride.AccountId);
        bool Authorized() => !stopping && current() && launchSettings.RecoveryFor(ride.AccountId) == attempt.Policy &&
            launchSettings.CloseGameBeforeLaunch(ride.AccountId) == closeGame;
        launchSettings.Report(ride.AccountId, ride.Ride, "正在准备发车");
        bool marked = retry != null;
        void Progress(string stage, int sessionId)
        {
            switch (stage)
            {
                case "agent_preflight": Log("正在核验本地会话和命令通道", sessionId); break;
                case "configuration_ready": Log("已有配置组已就绪", sessionId); break;
                case "dispatch_wait" when launchSettings.Current.Enabled: Log("等待本机错峰启动", sessionId); break;
                case "close_game_requested": Log("按当前会话设置关闭原神", sessionId); break;
                case "close_game_confirmed": Log("已确认原神退出", sessionId); break;
                case "launch_requested":
                    if (!marked) ride.MarkDispatched();
                    marked = true;
                    launchSettings.Report(ride.AccountId, ride.Ride, "正在启动 BetterGI");
                    Log("已请求启动 BetterGI", sessionId);
                    break;
            }
        }

        bool Track(int sessionId, string sid, DateTimeOffset requested, SoulLink.Models.FlowBgiRunReceipt receipt)
        {
            if (host && !manualHostTasks.RecordDispatch(Presence, ride, sessionId, sid, requested, receipt, retry?.Receipt))
                return false;
            attempt.Bind(sessionId, sid, requested, receipt);
            return true;
        }
        var result = host || attempt.Policy != null
            ? await new TrackedGroupLaunch(Track, attempt.Policy == null ? null : attempt.PrepareAsync,
                    retry == null ? null : retry.StopFailedAsync)
                .LaunchAsync(ride.AccountId, ride.Group, Script, Match, _launchQueue.WaitAsync, Progress, Authorized, ct, closeGame)
                .ConfigureAwait(false)
            : await groups.LaunchAsync(ride.AccountId, ride.Group, Script, Match, _launchQueue.WaitAsync, Progress,
                current, ct, closeGame).ConfigureAwait(false);
        if (attempt.Receipt != null || attempt.Policy != null && !result.Started && current() && !ct.IsCancellationRequested)
        {
            // Make a failed preparation observable through the existing host-stopped path.
            if (!marked && host) ride.MarkDispatched();
            if (!result.Started) attempt.Failed = true;
            departures[ride.Seat] = attempt;
        }
        launchSettings.Report(ride.AccountId, ride.Ride, !result.Started ? attempt.PreflightFailure ?? "发车未完成，请查看本车日志" :
            attempt.Receipt != null ? "已核实 BetterGI 进程，等待配置组任务启动" : "发车时已确认 BetterGI 启动");
        string session = result.SessionId?.ToString(CultureInfo.InvariantCulture) ?? "unresolved";
        string received = ride.AssignmentDelayMs?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        string error = result.Error == null ? "" : $" error={result.Error} hresult=0x{result.HResult:X8}";
        ApplicationLog.Write("app", $"feature=coop_depart session={session} ride={ride.Ride:N} result={(result.Started ? "process_confirmed" : "unconfirmed")}" +
            $" phase={result.Phase} assignment_ms={received} total_ms={result.TotalMs} stop_ms={result.StopMs} write_ms={result.WriteMs} dispatch_wait_ms={result.DispatchWaitMs} launch_ms={result.LaunchMs}{error}");
        if (!result.Started)
            CoopModuleActivity.Write(ride.AccountId, ride.Seat, "发车准备", "失败",
                $"{attempt.PreflightFailure ?? result.Reason}（{reference}）", result.SessionId);
        else if (result.Phase == "foreground_unconfirmed")
            Log("已核实 BetterGI 进程，前台未确认，继续跟踪本车配置组", result.SessionId);
        else
            Log(attempt.Receipt == null ? "已确认启动 BetterGI" : "已核实 BetterGI 进程，等待配置组任务启动", result.SessionId);
        if (!host && !result.Started && !marked && Authorized() && !ct.IsCancellationRequested)
            GuestFailure(ride, "guest-start-failed");
        return result.Started;
    }

    public async Task ObserveSeatAsync(ICoopSeatObservation seat, CancellationToken ct)
    {
        if (!seat.IsHost && await ObserveGuestAsync(seat, ct).ConfigureAwait(false)) return;
        var evidence = await seat.ReadAsync(ct).ConfigureAwait(false);
        if (await ObserveDepartureAsync(seat, ct).ConfigureAwait(false)) return;
        if (seat.IsHost)
        {
            if (evidence.HostReturned || evidence.GroupEnded || seat.HostRuntimeEnded)
            {
                var terminal = manualHostTasks.HostTerminalObservation(Presence, seat.SeatId, seat.RideId, evidence, seat.HostRuntimeEnded);
                if (terminal != null) await seat.ReportAsync(terminal, null, ct).ConfigureAwait(false);
            }
            else if (evidence.HostAllPositioned)
                await seat.ReportAsync("host-positioned", null, ct).ConfigureAwait(false);
        }
        else if (seat.HostInterrupted) return;
        else if (evidence.GuestReturned && evidence.GuestPosition is >= 2 and <= 4)
        {
            await seat.ReportAsync("guest-returned", evidence.GuestPosition, ct).ConfigureAwait(false);
        }
        else if (evidence.GuestRouteFinished && evidence.GuestPosition is >= 2 and <= 4)
        {
            string stage = evidence.GuestHolding ? "guest-holding" : "guest-positioned";
            if (await seat.ReportAsync(stage, evidence.GuestPosition, ct).ConfigureAwait(false) && seat.CloseAfterPositioned)
                await seat.CloseBetterGiAsync(evidence.GroupStartedAtMs, ct).ConfigureAwait(false);
        }
    }

    internal CoopPresenceAccess? Presence { get; set; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (Guid Ride, string State)> _releaseLog = new();

    private void LogRelease(ICoopReleasedSeat seat, string result)
    {
        if (Presence is not { } access || seat.SeatId == Guid.Empty || seat.RideId == Guid.Empty ||
            _releaseLog.TryGetValue(seat.SeatId, out var last) && last == (seat.RideId, result)) return;
        var local = access.AuthorizedSeats().FirstOrDefault(s => s.Selection.Seat == seat.SeatId);
        if (local == null || access.ReadRoleSettings(local.Selection) is not { } role) return;
        _releaseLog[seat.SeatId] = (seat.RideId, result);
        CoopModuleActivity.Write(role.LocalAccountId, seat.SeatId, "席位释放后复排", result, $"上一车 {seat.RideId:N}");
    }

    public async Task CompleteReleasedSeatAsync(ICoopReleasedSeat seat, CancellationToken ct)
    {
        if (departures.TryGetValue(seat.SeatId, out var attempt) && attempt.Ride.Ride == seat.RideId)
            departures.TryRemove(new(seat.SeatId, attempt));
        await ReleaseGuestAsync(seat.RideId, seat.SeatId).ConfigureAwait(false);
        switch (await seat.ReconcileAsync(ct).ConfigureAwait(false))
        {
            case CoopReleasedSeatState.Waiting:
                LogRelease(seat, "等待下线或复排回执");
                return;
            case CoopReleasedSeatState.Joined:
                LogRelease(seat, "已确认上线，正在候车");
                seat.RememberRequeue();
                seat.Close();
                return;
            case CoopReleasedSeatState.Closed:
                LogRelease(seat, "上线授权被拒绝");
                seat.Close();
                return;
            case CoopReleasedSeatState.JoinRejected:
                LogRelease(seat, "复排未获确认，按下线设置处理");
                if (!seat.IsMain) await seat.FinishOfflineAsync(ct).ConfigureAwait(false);
                seat.Close();
                return;
        }

        if (!await LeaveForcedGuestAsync(seat, ct).ConfigureAwait(false)) return;
        // Older desktops decide IsMain from the clock alone, including across the daily reset.
        string? RequeueBlock()
        {
            if (seat.IsMain || Presence is not { } access) return null;
            var candidate = access.ConfiguredSeats().FirstOrDefault(s => s.Selection.Seat == seat.SeatId);
            if (candidate == null) return null;
            if (GuestPaused(access, candidate.Selection)) return "连续两车执行失败，暂停复排，手动上线成功后恢复";
            if (access.ReadRoleSettings(candidate.Selection) is not { Main: true } role) return null;
            return StandbyBlock(seat.SeatId, role.LocalAccountId, seat.LocalNow, assignedGuest: true);
        }
        bool MayRequeue() => !seat.IsMain && seat.IsCurrent &&
            AllowsRequeue(seat.Settings, seat.LocalNow) && RequeueBlock() == null;
        if (!seat.IsCurrent) return;
        if (RequeueBlock() is { } reason)
        {
            LogRelease(seat, reason);
            seat.Close();
            return;
        }
        if (!MayRequeue())
        {
            LogRelease(seat, seat.IsMain ? "大号结束本车" : seat.Settings.Requeue ? "已到停止候车时间" : "未启用继续上线");
            if (!seat.IsMain) await seat.FinishOfflineAsync(ct).ConfigureAwait(false);
            seat.Close();
            return;
        }

        if (await seat.JoinAsync(MayRequeue, ct).ConfigureAwait(false))
        {
            LogRelease(seat, "已确认上线，正在候车");
            seat.RememberRequeue();
            seat.Close();
        }
        else if (seat.IsCurrent) LogRelease(seat, "尚未确认上线，等待核对");
    }

    internal static bool AllowsRequeue(CoopAlternateScheduleSettings settings, DateTime localNow)
    {
        if (!settings.Requeue) return false;
        if (!settings.Enabled || settings.Cutoff is not { } end) return true;
        var time = TimeOnly.FromDateTime(localNow);
        return end < settings.Start ? time >= settings.Start || time < end : time >= settings.Start && time < end;
    }
}
