using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

/// <summary>只在当前页签激活视图。切换页签保留输入，模块更新时仅释放对应视图。</summary>
public sealed class ModuleGroupPage : DockPanel
{
    private readonly TextBlock title = new() { FontSize = 25, FontWeight = FontWeights.SemiBold };
    private readonly TabControl tabs = new() { IsTabStop = false };
    private readonly TextBlock empty = new()
    {
        Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap
    };
    private TabItem? active;
    private bool refreshing;
    private string? preferred;
    internal string? GroupId { get; private set; }

    public ModuleGroupPage()
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var manage = new Button { Content = "管理模块", VerticalAlignment = VerticalAlignment.Center };
        manage.SetResourceReference(StyleProperty, "GhostButton");
        manage.Click += (_, _) => (Window.GetWindow(this) as MainWindow)?.ReturnToModuleRepository(GroupId);
        SetDock(manage, Dock.Right);
        header.Children.Add(manage);
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        empty.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        header.Children.Add(Theme.MoonPageArt.Heading(title, 2, "luna"));
        SetDock(header, Dock.Top);
        Children.Add(header);
        SetDock(empty, Dock.Top);
        Children.Add(empty);
        Children.Add(tabs);
        tabs.SelectionChanged += (_, e) =>
        {
            if (refreshing || e.OriginalSource != tabs) return;
            preferred = (tabs.SelectedItem as TabItem)?.Tag is DesktopGroupPage page ? page.Id : null;
            ActivateSelection();
        };
        IsVisibleChanged += (_, _) => ActivateSelection();
    }

    internal void ShowGroup(DesktopModuleGroup group, string? requested = null)
    {
        if (GroupId != group.Id) ClearGroup();
        GroupId = group.Id;
        title.Text = group.Name;
        empty.Text = "暂无已启用的子模块。请打开模块仓库，安装并启用需要的功能。";
        AutomationProperties.SetName(tabs, group.Name);
        if (requested != null && requested != group.Id) preferred = requested;
        refreshing = true;
        try
        {
            foreach (var tab in tabs.Items.Cast<TabItem>().ToArray())
            {
                var old = (DesktopGroupPage)tab.Tag;
                if (group.Pages.Any(page => page.Id == old.Id && ReferenceEquals(page.Plugin, old.Plugin))) continue;
                if (tab == active) Deactivate();
                tabs.Items.Remove(tab);
            }
            for (int i = 0; i < group.Pages.Length; i++)
            {
                var page = group.Pages[i];
                var tab = tabs.Items.Cast<TabItem>().FirstOrDefault(t => ((DesktopGroupPage)t.Tag).Id == page.Id);
                if (tab == null)
                {
                    tabs.Items.Insert(i, new TabItem { Header = page.Name, Tag = page });
                    continue;
                }
                tab.Header = page.Name;
                if (tabs.Items.IndexOf(tab) == i) continue;
                tabs.Items.Remove(tab);
                tabs.Items.Insert(i, tab);
            }
            var selected = tabs.Items.Cast<TabItem>().FirstOrDefault(t => ((DesktopGroupPage)t.Tag).Id == preferred)
                ?? tabs.Items.Cast<TabItem>().FirstOrDefault();
            tabs.SelectedItem = selected;
            preferred ??= (selected?.Tag as DesktopGroupPage)?.Id;
            empty.Visibility = selected == null ? Visibility.Visible : Visibility.Collapsed;
            tabs.Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { refreshing = false; }
        ActivateSelection();
    }

    internal void ShowReplacing()
    {
        Deactivate();
        tabs.Visibility = Visibility.Collapsed;
        empty.Text = "正在切换模块版本…";
        empty.Visibility = Visibility.Visible;
    }

    private void ActivateSelection()
    {
        var selected = IsVisible && tabs.Visibility == Visibility.Visible ? tabs.SelectedItem as TabItem : null;
        if (active == selected) return;
        Deactivate();
        if (selected?.Tag is not DesktopGroupPage page) return;
        try
        {
            if (selected.Content is not FrameworkElement view)
                selected.Content = view = DesktopPlugins.CreateModuleView(page.Plugin);
            active = selected;
            page.Plugin.SetLobbyViewActive(view, true);
        }
        catch (Exception ex)
        {
            App.AppendErrorLog("ModuleGroup.Open", ex);
            Deactivate();
            selected.Content = "暂时无法打开，请在模块仓库检查运行状态。";
        }
    }

    private void Deactivate()
    {
        var tab = active;
        active = null;
        if (tab?.Tag is not DesktopGroupPage page || tab.Content is not FrameworkElement view) return;
        try { page.Plugin.SetLobbyViewActive(view, false); }
        catch (Exception ex) { App.AppendErrorLog("ModuleGroup.Close", ex); }
    }

    internal void ClearGroup()
    {
        Deactivate();
        GroupId = preferred = null;
        refreshing = true;
        try { tabs.Items.Clear(); }
        finally { refreshing = false; }
    }
}
