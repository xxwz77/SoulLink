using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Plugins.Experimental;

public sealed partial class ExperimentalPlugin : ISoulLinkDesktopPlugin, IExperimentalBgi
{
    public string Id => ExperimentalModule.Id;
    public void Start() { }
    public Task StopAsync() => Task.CompletedTask;

    public FrameworkElement CreateLobbyView()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        Add("RDP 通用设置", "可分别启用主会话光标保护和文件拖放。光标保护在重新连接 RDP 后生效。");
        Add("BGI 更新", "在对应账号的「更新后操作」中选择「恢复原任务」。");
        Add("SoulLink 更新", "同时接收高于当前版本的补丁测试版和正式版。");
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
