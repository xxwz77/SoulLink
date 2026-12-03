using System;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Plugins;
using SoulLink.Services;

namespace SoulLink.Views;

public sealed class MessageCenterPage : UserControl
{
    private readonly TabControl _tabs = new() { IsTabStop = false };
    private bool _active;
    private bool _refreshing;
    private ISoulLinkDesktopPlugin? _current;
    private ISoulLinkDesktopPlugin? _subscriptions;
    private ISoulLinkDesktopPlugin? _qq;
    private FrameworkElement? _view;
    internal static bool Available => MessageSubscriptions.Enabled || DesktopPlugins.IsModuleRunning(MessageSubscriptions.QqId);

    public MessageCenterPage()
    {
        SetResourceReference(FontFamilyProperty, "UiFont");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        System.Windows.Automation.AutomationProperties.SetName(_tabs, "消息通知模块");
        var layout = new DockPanel { Margin = new Thickness(22, 12, 22, 0) };
        var heading = new TextBlock { Text = "消息通知", FontSize = 34, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12) };
        heading.SetResourceReference(ForegroundProperty, "TextPrimary");
        DockPanel.SetDock(heading, Dock.Top);
        layout.Children.Add(heading);
        layout.Children.Add(_tabs);
        Content = layout;
        _tabs.SelectionChanged += (_, e) =>
        {
            if (!_refreshing && e.OriginalSource == _tabs) OpenSelection();
        };
    }

    internal void SetActive(bool active)
    {
        _active = active;
        Refresh();
    }

    internal bool Select(string id)
    {
        foreach (TabItem tab in _tabs.Items)
        {
            if (tab.Tag is not ISoulLinkDesktopPlugin plugin || plugin.Id != id) continue;
            _tabs.SelectedItem = tab;
            return ReferenceEquals(_current, plugin) && _view != null;
        }
        return false;
    }

    internal void Refresh()
    {
        var subscriptions = _active ? DesktopPlugins.GetActive(MessageSubscriptions.ModuleId) : null;
        var qq = _active ? DesktopPlugins.GetActive(MessageSubscriptions.QqId) : null;
        if (ReferenceEquals(subscriptions, _subscriptions) && ReferenceEquals(qq, _qq))
        {
            if (_view is MessageSubscriptionsView editor) editor.RefreshTopics();
            return;
        }
        _subscriptions = subscriptions;
        _qq = qq;
        string? selected = _current?.Id;
        CloseView();
        _refreshing = true;
        try
        {
            _tabs.Items.Clear();
            if (!_active) return;
            Add(MessageSubscriptions.ModuleId, "消息订阅");
            Add(MessageSubscriptions.QqId, "QQ 机器人");
            _tabs.SelectedIndex = 0;
            if (selected != null) Select(selected);
        }
        finally { _refreshing = false; }
        OpenSelection();
    }

    private void Add(string id, string label)
    {
        if (DesktopPlugins.GetActive(id) is { } plugin)
            _tabs.Items.Add(new TabItem { Header = label, Tag = plugin });
    }

    private void OpenSelection()
    {
        CloseView();
        if (!_active || _tabs.SelectedItem is not TabItem { Tag: ISoulLinkDesktopPlugin plugin } tab) return;
        try
        {
            _view = DesktopPlugins.CreateModuleView(plugin);
            _current = plugin;
            tab.Content = _view;
            plugin.SetLobbyViewActive(_view, true);
        }
        catch (Exception ex)
        {
            App.AppendErrorLog("MessageCenter.Open", ex);
            CloseView();
            tab.Content = new TextBlock
            {
                Text = "暂时无法打开，请在模块仓库检查运行状态。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16),
            };
        }
    }

    private void CloseView()
    {
        if (_view != null && _current != null)
        {
            try { _current.SetLobbyViewActive(_view, false); }
            catch (Exception ex) { App.AppendErrorLog("MessageCenter.Close", ex); }
        }
        foreach (TabItem tab in _tabs.Items) tab.Content = null;
        _view = null;
        _current = null;
    }
}
