using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SoulLink.Plugins;
using SoulLink.Services;

namespace SoulLink.Views;

public sealed class MessageCenterPage : UserControl
{
    private readonly TabControl _tabs = new()
    {
        Background = Brushes.Transparent,
        BorderThickness = new Thickness(0),
        IsTabStop = false,
    };
    private readonly Button _changelog = new() { Content = "更新日志", Visibility = Visibility.Collapsed };
    private bool _active;
    private bool _refreshing;
    private ISoulLinkDesktopPlugin? _current;
    private ISoulLinkDesktopPlugin? _subscriptions;
    private ISoulLinkDesktopPlugin? _qq;
    private FrameworkElement? _view;
    internal static bool Available => MessageSubscriptions.Enabled || DesktopPlugins.IsModuleRunning(MessageSubscriptions.QqId);

    internal static IEnumerable<(ISoulLinkDesktopPlugin Plugin, string Label)> ModuleTabs()
    {
        if (DesktopPlugins.GetActive(MessageSubscriptions.ModuleId) is { } subscriptions)
            yield return (subscriptions, "消息订阅");
        if (DesktopPlugins.GetActive(MessageSubscriptions.QqId) is { } qq)
            yield return (qq, "QQ 机器人");
    }

    public MessageCenterPage()
    {
        SetResourceReference(FontFamilyProperty, "UiFont");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        var tabHeaders = new Style(typeof(TabPanel));
        tabHeaders.Setters.Add(new Setter(HorizontalAlignmentProperty, HorizontalAlignment.Left));
        _tabs.Resources[typeof(TabPanel)] = tabHeaders;
        AutomationProperties.SetName(_tabs, "消息通知模块");
        var layout = new DockPanel { Margin = new Thickness(22, 12, 22, 0) };
        var heading = new TextBlock { Text = "消息通知", FontSize = 34, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Left, TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(ForegroundProperty, "TextPrimary");
        heading.SetResourceReference(TextBlock.BackgroundProperty, "ModuleSettingsHeaderSurface");
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        _changelog.SetResourceReference(StyleProperty, "GhostButton");
        _changelog.VerticalAlignment = VerticalAlignment.Center;
        _changelog.Margin = new Thickness(8, 0, 0, 0);
        _changelog.Click += (_, _) =>
        {
            if (_active && _tabs.SelectedItem is TabItem { Tag: ISoulLinkDesktopPlugin plugin, Header: string name })
                ModuleChangelogWindow.ShowFor(this, plugin.Id, name);
        };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var back = new Button { Content = "返回模块仓库", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        back.SetResourceReference(StyleProperty, "GhostButton");
        back.Click += (_, _) =>
        {
            if (Window.GetWindow(this) is MainWindow window)
                window.ReturnToModuleRepository((_tabs.SelectedItem as TabItem)?.Tag is ISoulLinkDesktopPlugin selected ? selected.Id : null);
        };
        DockPanel.SetDock(back, Dock.Right);
        header.Children.Add(back);
        DockPanel.SetDock(_changelog, Dock.Right);
        header.Children.Add(_changelog);
        header.Children.Add(Theme.MoonPageArt.Heading(heading, 1, "book"));
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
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
            foreach (var (plugin, label) in ModuleTabs())
            {
                var tab = new TabItem { Header = label, Tag = plugin };
                tab.SetResourceReference(Control.BackgroundProperty, "ModuleSettingsHeaderSurface");
                _tabs.Items.Add(tab);
            }
            _tabs.SelectedIndex = 0;
            if (selected != null) Select(selected);
        }
        finally { _refreshing = false; }
        OpenSelection();
    }

    private void OpenSelection()
    {
        CloseView();
        if (!_active || _tabs.SelectedItem is not TabItem { Tag: ISoulLinkDesktopPlugin plugin } tab) return;
        _changelog.Visibility = Visibility.Visible;
        AutomationProperties.SetName(_changelog, $"{tab.Header}更新日志");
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
            _changelog.Visibility = Visibility.Visible;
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
        _changelog.Visibility = Visibility.Collapsed;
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
