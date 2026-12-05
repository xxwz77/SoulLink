using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.BgiJsRepository;

public sealed class BgiJsRepositoryPlugin : ISoulLinkDesktopPlugin
{
    public string Id => DesktopPlugins.BgiJsRepositoryId;

    public void Start() => Services.BgiJsRepository.Start();

    public Task StopAsync() => Services.BgiJsRepository.StopAsync();

    public FrameworkElement CreateLobbyView() => new BgiJsRepositoryPage();

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is BgiJsRepositoryPage page) page.SetActive(active);
    }
}
