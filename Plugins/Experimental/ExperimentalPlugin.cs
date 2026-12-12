using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Plugins.Experimental;

public sealed class ExperimentalPlugin : ISoulLinkDesktopPlugin
{
    public string Id => ExperimentalModule.Id;
    public void Start() { }
    public Task StopAsync() => Task.CompletedTask;

    public FrameworkElement CreateLobbyView()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        Add("测试版更新", "启用后可接收测试版推送并下载测试版。正式版下载和标有「实验性」的功能不受此开关影响。");
        return panel;

        void Add(string name, string hint)
        {
            var label = new TextBlock { Text = name, FontWeight = FontWeights.SemiBold };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            panel.Children.Add(label);
            var description = new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 14) };
            description.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            panel.Children.Add(description);
        }
    }

    public void SetLobbyViewActive(FrameworkElement view, bool active) { }
}
