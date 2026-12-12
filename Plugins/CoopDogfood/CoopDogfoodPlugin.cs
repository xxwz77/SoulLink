using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

public sealed class CoopDogfoodPlugin : ISoulLinkDesktopPlugin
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

    public void Start()
    {
        _rules ??= new CoopRideRules(BetterGiGroupLaunchHost.Instance, _launchSettings, _manualHostTasks);
        _access ??= LobbyPage.StartCoopWaitRoomAccess(_rules);
        CoopMainOnlineRuntime.Start(LobbyPage.ResolveCoopWaitRoomAccess());
        _releaseSchedule ??= new CoopReleaseSchedule(_access, _manualHostTasks, _launchSettings, AppIdentity.DataDir);
        _roomSettings ??= new CoopRoomSettingsApi();
        _routeB ??= new CoopRoomRouteBReporter(_access, _roomSettings);
        LogLifecycle("started");
    }

    public async Task StopAsync()
    {
        var access = _access;
        if (access == null) return;

        var view = _view;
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
            await Task.WhenAll(view?.StopAsync() ?? Task.CompletedTask, CoopMainOnlineRuntime.StopAsync(),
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
