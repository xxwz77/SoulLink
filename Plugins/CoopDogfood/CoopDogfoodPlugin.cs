using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

public sealed class CoopDogfoodPlugin : ISoulLinkDesktopPlugin
{
    private CoopPresenceAccess? _access;
    private CoopWaitRoomControl? _view;

    public string Id => DesktopPlugins.CoopDogfoodId;

    public void Start()
    {
        _access ??= LobbyPage.StartCoopWaitRoomAccess();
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

    public FrameworkElement CreateLobbyView() => _view ??= new CoopWaitRoomControl(LobbyPage.ResolveCoopWaitRoomAccess);

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (_view is { } current && ReferenceEquals(current, view)) current.SetActive(active);
    }

    public bool TrySuspendForUpdate() => _view?.IsBusy != true;

    public void ResumeAfterFailedUpdate() { }

    private static void LogLifecycle(string phase) => ApplicationLog.Write("app",
        $"feature=coop_dogfood module={typeof(CoopDogfoodPlugin).Assembly.GetName().Version!.ToString(3)} lifecycle={phase}");
}
