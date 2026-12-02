using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SoulLink.Plugins.RdpFileDrop;

public sealed class RdpFileDropPlugin : ISoulLinkDesktopPlugin
{
    public string Id => "rdp-file-drop";

    public void Start() { }

    public Task StopAsync() => Task.CompletedTask;

    public FrameworkElement CreateLobbyView()
    {
        var details = new TextBlock
        {
            Text = "启用 Experimental 和此模块后，打开「远程控制 → 通用设置」，勾选「拖入文件到 RDP（实验性）」。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12),
        };
        details.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        return details;
    }

    public void SetLobbyViewActive(FrameworkElement view, bool active) { }
}
