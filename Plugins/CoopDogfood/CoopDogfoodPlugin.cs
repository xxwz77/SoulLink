using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ReadActions = System.Func<(string Id, string Title, string Description)[]>;
using RunAction = System.Func<string, string, System.Func<bool>, System.Threading.CancellationToken,
    System.Threading.Tasks.Task<(bool Ok, string Message)>>;
using System.Windows;
using SoulLink.CoopSeat;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

public sealed class CoopDogfoodPlugin : IDesktopLobbyTabs, IDesktopDataSource, IDesktopModuleUpdateGuard, IServiceProvider
{
    private CoopPresenceAccess? _access;
    private CoopWaitRoomControl? _view;
    private readonly CoopLaunchSettings _launchSettings = new(AppIdentity.DataDir);
    private readonly CoopManualHostTasks _manualHostTasks = new(AppIdentity.DataDir);
    private CoopRideRules? _rules;
    private CoopReleaseSchedule? _releaseSchedule;
    private CoopRoomSettingsApi? _roomSettings;
    private CoopRoomRouteBReporter? _routeB;

    public string Id => DesktopPlugins.CoopDogfoodId;

    public System.Collections.Generic.IReadOnlyDictionary<string, string> LobbyTabs { get; } =
        new System.Collections.Generic.Dictionary<string, string> { ["pots"] = "联机盗罐" };

    public void SelectLobbyTab(FrameworkElement view, string? key)
    {
        if (_view is { } current && ReferenceEquals(current, view)) current.SelectPots(key == "pots");
    }

    private const string Online = "coop-pots-online";
    public object? GetService(Type type) =>
        type == typeof(ReadActions) ? (ReadActions)(() => _access != null && CoopRideRules.EngineAvailable
            ? [(Online, "联机罐子上线", "按此会话在联机盗罐保存的设置匹配，完成全部轮次后继续。")] : []) :
        type == typeof(RunAction) ? (RunAction)RunOnlineAsync : null;

    private Task<(bool, string)> RunOnlineAsync(string action, string account, Func<bool> authorized, CancellationToken ct) =>
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (action != Online || !authorized() || _access == null || !CoopRideRules.EngineAvailable)
                return Task.FromResult((false, "联机盗罐不可用。"));
            return ((CoopWaitRoomControl)CreateLobbyView()).OnlineAsync(account, authorized, ct);
        }).Task.Unwrap();

    private static string RoutesFolder() => SoulLink.CoopSeat.ExecutorFiles.Folder(AppIdentity.DataDir, "联机狗粮", "路线文件");

    internal static byte[]? ReadPotNickname(CoopPresenceAccess access, string uid, string? account = null)
    {
        if (!PotRoutes.ValidUid(uid)) return null;
        var seats = access.AuthorizedSeats().Where(s => access.ReadRoleSettings(s.Selection)?.Uid == uid).Take(2).ToArray();
        if (seats is not [var seat] || access.ReadRoleSettings(seat.Selection) is not { } role ||
            role.Uid != uid || account != null && role.LocalAccountId != account ||
            !CoopRideLaunch.LocalAccounts().Any(a => a.Id == role.LocalAccountId)) return null;
        var image = access.ReadRoleImage(seat.Selection);
        return access.IsAuthorized(seat.Selection) && access.ReadRoleSettings(seat.Selection) == role ? image : null;
    }

    public byte[] Snapshot(string operation, string accountId)
    {
        if (operation.StartsWith(PotRoleImages.SharedOperation, StringComparison.Ordinal))
        {
            if (_access is not { } access || string.IsNullOrWhiteSpace(accountId)) throw new OperationCanceledException();
            return ReadPotNickname(access, operation[PotRoleImages.SharedOperation.Length..], accountId) ?? [];
        }
        if (operation == SoulLink.CoopSeat.GuestDispatch.Script)
        {
            // Only the resource inside this active, signed module is executable.
            using var script = typeof(CoopDogfoodPlugin).Assembly.GetManifestResourceStream("GuestTask.js")
                ?? throw new System.IO.InvalidDataException();
            var bytes = new byte[checked((int)script.Length)];
            script.ReadExactly(bytes);
            return bytes;
        }
        if (operation != "guest-routes-v1") throw new NotSupportedException();
        return SoulLink.CoopSeat.ExecutorFiles.RouteSnapshot(typeof(CoopDogfoodPlugin).Assembly, RoutesFolder());
    }

    public void Start()
    {
        SoulLink.CoopSeat.ExecutorFiles.SeedRoutes(typeof(CoopDogfoodPlugin).Assembly, RoutesFolder());
        _rules ??= new CoopRideRules(_launchSettings, _manualHostTasks);
        _access ??= LobbyPage.StartCoopWaitRoomAccess(_rules);
        CoopMainOnlineRuntime.Start(LobbyPage.ResolveCoopWaitRoomAccess());
        _roomSettings ??= new CoopRoomSettingsApi();
        _releaseSchedule ??= new CoopReleaseSchedule(_access, _manualHostTasks, _launchSettings, _roomSettings, AppIdentity.DataDir);
        _rules.RoomApi = _roomSettings;
        _rules.Presence = _access;
        _routeB ??= new CoopRoomRouteBReporter(_access, _roomSettings);
        LogLifecycle("started");
    }

    public async Task StopAsync()
    {
        var access = _access;
        if (access == null) return;

        var view = _view;
        var guests = _rules?.StopGuestsAsync() ?? Task.CompletedTask;
        var releaseSchedule = _releaseSchedule;
        var roomSettings = _roomSettings;
        var routeB = _routeB;
        _access = null;
        _view = null;
        _rules = null;
        _releaseSchedule = null;
        _routeB = null;
        _roomSettings = null;

        try
        {
            await Task.WhenAll(guests, view?.StopAsync() ?? Task.CompletedTask, CoopMainOnlineRuntime.StopAsync(),
                access.StopHeartbeatAsync(), releaseSchedule?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                routeB?.DisposeAsync().AsTask() ?? Task.CompletedTask);
        }
        finally
        {
            roomSettings?.Dispose();
            LobbyPage.StopCoopWaitRoomAccess(access);
            LogLifecycle("stopped");
        }
    }

    public FrameworkElement CreateLobbyView() =>
        _view ??= new CoopWaitRoomControl(LobbyPage.ResolveCoopWaitRoomAccess, _launchSettings, _manualHostTasks,
            _roomSettings ??= new CoopRoomSettingsApi());

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (_view is { } current && ReferenceEquals(current, view)) current.SetActive(active);
    }

    public bool TrySuspendForUpdate()
    {
        if (_view?.IsBusy == true || _rules?.IsCoolingDown == true || _releaseSchedule?.TrySuspend() == false) return false;
        if (_access?.TrySuspendRideRules() != false) return true;
        _releaseSchedule?.Resume();
        return false;
    }

    public void ResumeAfterFailedUpdate()
    {
        _access?.ResumeRideRules();
        _releaseSchedule?.Resume();
    }

    private static void LogLifecycle(string phase) => ApplicationLog.Write("app",
        $"feature=coop_dogfood module={typeof(CoopDogfoodPlugin).Assembly.GetName().Version!.ToString(3)} lifecycle={phase}");
}
