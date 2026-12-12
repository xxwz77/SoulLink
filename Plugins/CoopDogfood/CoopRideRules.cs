using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopRideRules(IBetterGiGroupLaunchHost groups, CoopLaunchSettings launchSettings, CoopManualHostTasks manualHostTasks) :
    ICoopRideRules, ICoopScheduledSessionRules, ICoopMainRoleWindowSource
{
    private readonly CoopLaunchQueue _launchQueue = new(launchSettings);
    private readonly CoopMainRoleCycleStore _roleCycles = new(AppIdentity.DataDir);
    internal bool IsCoolingDown => _launchQueue.IsCoolingDown;
    private const string Script = "ArtifactsGroupPurchasing";
    private const string LegacyRideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283";
    private const string PriorRideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283_RosterPng";
    private const string GuestReadyRideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283_GuestReady";
    private const string RideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283_Outcomes";
    private const string RideScriptPrefix = "SoulLinkCoop_ArtifactsGroupPurchasing_";

    public CoopMainRoleWindow? RoleWindow(CoopMainOnlineKey key, string accountId) => launchSettings.RoleWindow(key, accountId);
    public bool HoldRoleWindowAfterRide(CoopPresenceAccess access, CoopSelection selection, CoopPresenceRide ride) =>
        manualHostTasks.HoldRoleWindowAfterRide(access, selection, ride);
    public bool GuestCycleConfirmed(CoopMainOnlineKey key, string accountId, CoopMainRoleWindow window, DateOnly cycle) =>
        _roleCycles.Confirmed(CoopLaunchSettings.RoleWindowKey(key, accountId), window, cycle);
    public void ConfirmGuestCycle(CoopMainOnlineKey key, string accountId, CoopMainRoleWindow window, DateOnly cycle) =>
        _roleCycles.Record(CoopLaunchSettings.RoleWindowKey(key, accountId), window, cycle);

    public async Task<int?> PrepareScheduledSessionAsync(string accountId, Guid seat, Func<bool> current, CancellationToken ct)
    {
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
        byte[]? Match(byte[] bytes) => TryPrepare(bytes, ride.Seat, ride.Members, out var updated) ? updated : null;
        string reference = $"车次标识 {ride.Ride:N}";
        void Log(string result, int? sessionId = null) =>
            CoopModuleActivity.Write(ride.AccountId, ride.Seat, "发车执行", result, reference, sessionId);
        Log("收到发车指令");
        void Progress(string stage, int sessionId)
        {
            switch (stage)
            {
                case "configuration_ready": Log("已有配置组已就绪", sessionId); break;
                case "dispatch_wait" when launchSettings.Current.Enabled: Log("等待本机错峰启动", sessionId); break;
                case "close_game_requested": Log("按当前会话设置关闭原神", sessionId); break;
                case "close_game_confirmed": Log("已确认原神退出", sessionId); break;
                case "launch_requested":
                    ride.MarkDispatched();
                    Log("已请求启动 BetterGI", sessionId);
                    break;
            }
        }

        var result = await groups.LaunchAsync(ride.AccountId, ride.Group, Script, Match, _launchQueue.WaitAsync, Progress,
            current, ct, launchSettings.CloseGameBeforeLaunch(ride.AccountId))
            .ConfigureAwait(false);
        string session = result.SessionId?.ToString(CultureInfo.InvariantCulture) ?? "unresolved";
        string received = ride.AssignmentDelayMs?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        string error = result.Error == null ? "" : $" error={result.Error} hresult=0x{result.HResult:X8}";
        ApplicationLog.Write("app", $"feature=coop_depart session={session} ride={ride.Ride:N} result={(result.Started ? "started" : "unconfirmed")}" +
            $" phase={result.Phase} assignment_ms={received} total_ms={result.TotalMs} stop_ms={result.StopMs} write_ms={result.WriteMs} dispatch_wait_ms={result.DispatchWaitMs} launch_ms={result.LaunchMs}{error}");
        if (!result.Started)
            CoopModuleActivity.Write(ride.AccountId, ride.Seat, "发车准备", "失败",
                $"{result.Reason}（{reference}）", result.SessionId);
        else
            Log("已确认启动 BetterGI", result.SessionId);
        return result.Started;
    }

    public async Task ObserveSeatAsync(ICoopSeatObservation seat, CancellationToken ct)
    {
        var evidence = await seat.ReadAsync(ct).ConfigureAwait(false);
        if (seat.IsHost)
        {
            if (evidence.HostReturned)
                await seat.ReportAsync("host-returned", null, ct).ConfigureAwait(false);
            else if (evidence.GroupEnded || seat.HostRuntimeEnded)
                await seat.ReportAsync("host-stopped", null, ct).ConfigureAwait(false);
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

    public async Task CompleteReleasedSeatAsync(ICoopReleasedSeat seat, CancellationToken ct)
    {
        switch (await seat.ReconcileAsync(ct).ConfigureAwait(false))
        {
            case CoopReleasedSeatState.Waiting:
                return;
            case CoopReleasedSeatState.Joined:
                seat.RememberRequeue();
                seat.Close();
                return;
            case CoopReleasedSeatState.Closed:
                seat.Close();
                return;
            case CoopReleasedSeatState.JoinRejected:
                if (!seat.IsMain) await seat.FinishOfflineAsync(ct).ConfigureAwait(false);
                seat.Close();
                return;
        }

        bool MayRequeue() => !seat.IsMain && seat.IsCurrent &&
            AllowsRequeue(seat.Settings, seat.LocalNow);
        if (!MayRequeue())
        {
            if (!seat.IsMain) await seat.FinishOfflineAsync(ct).ConfigureAwait(false);
            seat.Close();
            return;
        }

        if (await seat.JoinAsync(MayRequeue, ct).ConfigureAwait(false))
        {
            seat.RememberRequeue();
            seat.Close();
        }
    }

    internal static bool AllowsRequeue(CoopAlternateScheduleSettings settings, DateTime localNow)
    {
        if (!settings.Requeue) return false;
        if (!settings.Enabled || settings.Cutoff is not { } end) return true;
        var time = TimeOnly.FromDateTime(localNow);
        return end < settings.Start ? time >= settings.Start || time < end : time >= settings.Start && time < end;
    }

    private static JsonNode? ReadGroup(byte[] bytes)
    {
        var utf8 = bytes.AsSpan();
        if (utf8.StartsWith(System.Text.Encoding.UTF8.Preamble)) utf8 = utf8[3..];
        return JsonNode.Parse(utf8, new JsonNodeOptions { PropertyNameCaseInsensitive = true });
    }

    private static bool Set(JsonObject node, string key, string value)
    {
        if (node[key] is JsonValue current && current.TryGetValue<string>(out var saved) && saved == value) return false;
        node[key] = value;
        return true;
    }

    private static bool IsRideScript(string? folder) => folder is
        Script or LegacyRideScript or PriorRideScript or GuestReadyRideScript or RideScript ||
        folder is not null && folder.Length == RideScriptPrefix.Length + 24 &&
        folder.StartsWith(RideScriptPrefix, StringComparison.Ordinal) &&
        folder.AsSpan(RideScriptPrefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;

    internal static bool TryPrepare(byte[] bytes, Guid ownSeat, IReadOnlyList<CoopRideMember> members, out byte[] updated)
    {
        updated=[];
        if (members.Count!=4 || members.Any(m=>m==null || m.Seat==Guid.Empty || m.Uid.Length is <9 or >10 ||
            !m.Uid.All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(m.Name) || m.Name.Length>40 || m.Name.Any(char.IsControl)) ||
            members.DistinctBy(m=>m.Seat).Count()!=4 || members.DistinctBy(m=>m.Uid).Count()!=4 ||
            !members.Select(m=>m.Position).Order().SequenceEqual(new[]{1,2,3,4}) ||
            members.SingleOrDefault(m=>m.Seat==ownSeat) is not {} mine) return false;
        try
        {
            var group = ReadGroup(bytes);
            if (group?["projects"] is not JsonArray projects) return false;
            var scripts=projects.OfType<JsonObject>().Where(p=>IsRideScript(p["folderName"]?.GetValue<string>())).ToArray();
            if (scripts.Length!=1 || scripts[0]["jsScriptSettingsObject"] is not JsonObject settings) return false;
            bool changed = Set(scripts[0], "folderName", Script);
            changed |= Set(settings, "groupMode", "按照下列配置自动进入并运行");
            changed |= Set(settings, "runningOrder", "1");
            changed |= Set(settings, "yourIndex", mine.Position.ToString(CultureInfo.InvariantCulture));
            foreach (var member in members)
            {
                changed |= Set(settings, $"p{member.Position}UID", member.Uid);
                changed |= Set(settings, $"p{member.Position}Name", member.Name);
            }
            updated = changed ? JsonSerializer.SerializeToUtf8Bytes(group, new JsonSerializerOptions { WriteIndented = true }) : bytes;
            return true;
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or FormatException or ArgumentException) {return false;}
    }
}
