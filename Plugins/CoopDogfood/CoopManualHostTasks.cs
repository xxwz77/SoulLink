using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Relay;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopManualHostTasks
{
    private sealed record SeatPlan(CoopMainOnlineAction? Action, Guid Ride, bool Claimed);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SeatPlan> _plans;
    private readonly string _path;

    internal CoopManualHostTasks(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "coop-wait-room", "manual-host-tasks.json");
        try
        {
            using var file = File.OpenRead(_path);
            _plans = JsonSerializer.Deserialize<Dictionary<string, SeatPlan>>(file) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (ex is not (FileNotFoundException or DirectoryNotFoundException))
                ApplicationLog.Write("app", $"feature=coop_manual_host_task phase=read error={ex.GetType().Name}");
            _plans = [];
        }
    }

    internal CoopMainOnlineAction? Override(CoopMainOnlineKey key, string accountId)
    {
        lock (_gate) return _plans.GetValueOrDefault(PlanId(key, accountId))?.Action;
    }

    internal void Save(CoopMainOnlineKey key, string accountId, CoopMainOnlineAction? action)
    {
        var id = PlanId(key, accountId);
        lock (_gate)
        {
            var current = _plans.GetValueOrDefault(id) ?? new SeatPlan(null, Guid.Empty, false);
            if (current.Action != action) Write(id, current with { Action = action });
        }
    }

    private static string PlanId(CoopMainOnlineKey key, string accountId) => key.FlowId + "/" + accountId;

    private void Write(string id, SeatPlan plan)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var updated = new Dictionary<string, SeatPlan>(_plans) { [id] = plan };
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, updated);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            _plans[id] = plan;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private CoopMainOnlineAction ActionFor(CoopMainOnlineKey key, string accountId) =>
        Override(key, accountId) ?? (CoopMainOnlineRuntime.FindFlow(key) is { } flow && flow.AccountId == accountId
            ? CoopMainOnlinePlan.ReadSettings(flow).AfterHostedRide : CoopMainOnlineAction.None);

    private static bool OwnedByDailyPlan(CoopMainOnlineKey key, string accountId, Guid command) =>
        CoopMainOnlineRuntime.FindFlow(key) is { } flow && flow.AccountId == accountId && flow.CoopOwnedOnlineCommand == command;

    private void Arm(string id, Guid ride)
    {
        lock (_gate)
        {
            var current = _plans.GetValueOrDefault(id) ?? new SeatPlan(null, Guid.Empty, false);
            if (current.Ride != ride) Write(id, current with { Ride = ride, Claimed = false });
        }
    }

    private bool Pending(string id, Guid ride)
    {
        lock (_gate) return _plans.GetValueOrDefault(id) is { Claimed: false } plan && plan.Ride == ride;
    }

    private bool TryClaim(string id, Guid ride)
    {
        lock (_gate)
        {
            if (_plans.GetValueOrDefault(id) is not { Claimed: false } plan || plan.Ride != ride) return false;
            Write(id, plan with { Claimed = true });
            return true;
        }
    }

    internal async Task CheckAsync(CoopPresenceAccess access, CancellationToken ct)
    {
        if (!CoopMainOnlineRuntime.Available || App.IsCoopClient && !App.CoopClientAuthorized) return;
        foreach (var seat in access.AuthorizedSeats())
        {
            ct.ThrowIfCancellationRequested();
            var selection = seat.Selection;
            if (!CoopMainOnlineKey.TryFrom(selection, out var key) ||
                access.ReadRoleStatus(selection) is not { Settings.Main: true, Ride: { DispatchedAt: not null } ride } status ||
                status.Settings.LocalAccountId != ride.LocalAccountId || !access.HasUniqueSessionBinding(selection)) continue;
            string accountId = ride.LocalAccountId;
            string id = PlanId(key, accountId);
            try
            {
                var action = ActionFor(key, accountId);
                if (!action.IsValid || action.Kind == CoopMainOnlineActionKind.None) continue;
                if (status.RideIsCurrent)
                {
                    var flow = CoopMainOnlineRuntime.FindFlow(key);
                    if (flow?.AccountId != accountId || flow.CoopOwnedOnlineCommand is not { } owned ||
                        access.Host.ReadOnline(selection, owned) != CoopWriteOutcome.Confirmed)
                        Arm(id, ride.Ride);
                    continue;
                }
                Guid command = ride.CompletedOnlineCommand;
                bool StillEligible() => !ct.IsCancellationRequested && CoopMainOnlineRuntime.Available &&
                    (!App.IsCoopClient || App.CoopClientAuthorized) && access.IsAuthorized(selection) &&
                    access.HasUniqueSessionBinding(selection) && access.ReadRoleSettings(selection)?.LocalAccountId == accountId &&
                    access.HasCompletedHostedRide(selection, command) && !OwnedByDailyPlan(key, accountId, command) &&
                    ActionFor(key, accountId) == action;
                if (Pending(id, ride.Ride) && StillEligible())
                    await LaunchAsync(selection, ride, action, () => TryClaim(id, ride.Ride), StillEligible, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                CoopModuleActivity.Write(accountId, selection.Seat, "大号手动联机后续任务", "失败",
                    $"车次标识 {ride.Ride:N} · {ex.GetType().Name}");
            }
        }
    }

    private static async Task LaunchAsync(CoopSelection selection, CoopPresenceRide ride, CoopMainOnlineAction action,
        Func<bool> claim, Func<bool> eligible, CancellationToken ct)
    {
        int? sessionId = null;
        void Log(string result, string reason) => CoopModuleActivity.Write(ride.LocalAccountId, selection.Seat,
            "大号手动联机后续任务", result, $"车次标识 {ride.Ride:N} · {reason}", sessionId);
        void Skip(string reason)
        {
            if (eligible() && claim()) Log("跳过", reason);
        }
        var config = App.Config;
        var account = CoopRideLaunch.LocalAccounts().SingleOrDefault(candidate => candidate.Id == ride.LocalAccountId);
        if (account == null)
        {
            Skip("当前角色未绑定本机 Windows 会话。");
            return;
        }
        string exe = BgiPathResolver.GetPath(account.UserName);
        if (!BgiSessionLaunch.TryExecutable(exe, out var fullExe) || !File.Exists(fullExe) ||
            BgiPathResolver.HasSharedBoundDirectory(account.UserName, fullExe))
        {
            Skip("找不到本会话专用的 BetterGI。");
            return;
        }
        var session = SessionService.Find(await SessionService.QueryAsync().ConfigureAwait(false), account.UserName);
        if (session == null || App.IsCoopClient && session.Id != SessionService.CurrentSessionId)
        {
            Skip("无法确认目标 Windows 登录会话。");
            return;
        }
        sessionId = session.Id;
        bool Current() => eligible() && ReferenceEquals(App.Config, config) &&
            string.Equals(BgiPathResolver.GetPath(account.UserName), exe, StringComparison.OrdinalIgnoreCase);
        var owns = FlowRunner.BindLocalSession(account.Id, session.Id, config, Current, out string ownerSid);
        var gate = CoopRideLaunch.InstallationGate(fullExe);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (owns == null || !owns()) { Skip("无法核实目标会话的 Windows 用户或当前控制权。"); return; }
            bool dragon = action.Kind == CoopMainOnlineActionKind.OneDragon;
            if (!BgiDataCenter.ListConfigs(account.UserName, dragon ? "OneDragon" : "ScriptGroup").Contains(action.Name, StringComparer.Ordinal))
            {
                Skip("该会话已找不到选定的配置组或一条龙。");
                return;
            }
            if (!owns() || !claim()) return;
            Log("已确认联机完成并下线", $"请求启动「{action.Name}」");
            string args = (dragon ? "--startOneDragon " : "--startGroups ") + BgiTaskArguments.QuoteName(action.Name);
            var launched = await SystemLauncher.LaunchRoleBgiAsync(session.Id, ownerSid, fullExe, args,
                Path.GetDirectoryName(fullExe)!, closeGame: false, waitSeconds: 0, owns, ct).ConfigureAwait(false);
            Log(launched.Ok ? "已启动 BetterGI" : "未确认启动 BetterGI", launched.Message);
        }
        finally { gate.Release(); }
    }
}
