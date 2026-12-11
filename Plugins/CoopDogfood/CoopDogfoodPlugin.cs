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
    private CoopRideRules? _rules;

    public string Id => DesktopPlugins.CoopDogfoodId;

    public void Start()
    {
        _rules ??= new CoopRideRules(BetterGiGroupLaunchHost.Instance, _launchSettings);
        _access ??= LobbyPage.StartCoopWaitRoomAccess(_rules);
        CoopMainOnlineRuntime.Start(LobbyPage.ResolveCoopWaitRoomAccess());
        LogLifecycle("started");
    }

    public async Task StopAsync()
    {
        var access = _access;
        if (access == null) return;

        var view = _view;
        _access = null;
        _view = null;
        _rules = null;

        try
        {
            await Task.WhenAll(view?.StopAsync() ?? Task.CompletedTask, CoopMainOnlineRuntime.StopAsync(), access.StopHeartbeatAsync());
        }
        finally
        {
            LobbyPage.StopCoopWaitRoomAccess(access);
            LogLifecycle("stopped");
        }
    }

    public FrameworkElement CreateLobbyView() => _view ??= new CoopWaitRoomControl(LobbyPage.ResolveCoopWaitRoomAccess, _launchSettings);

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (_view is { } current && ReferenceEquals(current, view)) current.SetActive(active);
    }

    public bool TrySuspendForUpdate() => _view?.IsBusy != true && _rules?.IsCoolingDown != true &&
        (_access?.TrySuspendRideRules() ?? true);

    public void ResumeAfterFailedUpdate() => _access?.ResumeRideRules();

    private static void LogLifecycle(string phase) => ApplicationLog.Write("app",
        $"feature=coop_dogfood module={typeof(CoopDogfoodPlugin).Assembly.GetName().Version!.ToString(3)} lifecycle={phase}");
}
