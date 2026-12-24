using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class FlowEditorWindow
{
    private void OnDesktopModulesChanged()
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!IsLoaded) return;
            if (KindMenuCard.IsKeyboardFocusWithin) _libraryAnchor?.Focus();
            CloseLibraryMenu();
            if (!StandalonePlanEditor) RebuildCategories();
            if (Canvas.SelectedNode is { Type: FlowNodeType.ActSendThirdPartyNotification or FlowNodeType.ActModuleAction } node)
                ShowPropPanel(node);
        });
    }

    private FrameworkElement BuildNotificationChannelsEditor(FlowNode node, string key)
    {
        var selected = FlowNodeCatalog.ReadNotificationChannels(node.Get(key)).ToList();
        var channels = FlowNotificationDispatcher.Channels();
        var panel = new StackPanel();
        foreach (var channel in channels)
            AddChoice(channel.Id, channel.SupportsScreenshot ? channel.Name : channel.Name + "（仅支持日志）", available: true);
        foreach (string id in selected.Where(id => !channels.Any(channel => channel.Id == id)))
            AddChoice(id, id + "（不可用）", available: false);
        if (panel.Children.Count == 0)
            panel.Children.Add(new TextBlock { Text = "暂无可用通知渠道", Foreground = UiBrush.Get("TextSecondary") });
        RegisterField(key, (FrameworkElement)panel.Children[0]);
        return panel;

        void AddChoice(string id, string label, bool available)
        {
            var toggle = new CheckBox
            {
                Content = label, IsChecked = selected.Contains(id), Style = (Style)FindResource("GlassCheckBox"),
                Margin = new Thickness(0, 4, 0, 0)
            };
            toggle.Checked += (_, _) => Save();
            toggle.Unchecked += (_, _) => Save();
            panel.Children.Add(toggle);
            _propUi.Add(toggle);

            void Save()
            {
                if (toggle.IsChecked == true) selected.Add(id);
                else selected.Remove(id);
                if (!available) toggle.IsEnabled = toggle.IsChecked == true;
                node.Set(key, string.Join(',', selected));
                MarkDirty();
            }
        }
    }
}
