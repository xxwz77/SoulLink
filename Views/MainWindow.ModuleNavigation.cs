using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using SoulLink.Controls;
using SoulLink.ModuleSdk;
using SoulLink.Plugins;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private const string TrustPageKey = "module/" + BgiTrust.ModuleId;
    private const string MoreToolsSlot = "sidebar.more-tools";
    private const string GroupPageKey = "module-group";
    private IDesktopSidebarModule? _trustModule;
    private sealed record ModuleButton(DesktopModuleEntrance Entry, Panel Panel, Button Button);

    private readonly Dictionary<(string Slot, string Id), ModuleButton> _moduleButtons = new();
    private readonly Dictionary<string, string[]> _moduleOrders = new(StringComparer.Ordinal);

    private void RefreshModuleNavigation()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshModuleNavigation);
            return;
        }

        var placed = DesktopPlugins.ModuleEntrances().Where(module => module.Id != DesktopPlugins.RouteUploadId)
            .ToLookup(module => DesktopModuleEntries.IsMoreToolsModule(module.Id) ? MoreToolsSlot : module.Slot, StringComparer.Ordinal);
        var running = DesktopPlugins.Snapshot().Where(module => module.Running).ToDictionary(module => module.Id, StringComparer.Ordinal);
        var overview = ModuleLayoutSettings.PinnedIds()
            .Where(id => id != DesktopPlugins.RouteUploadId && running.ContainsKey(id))
            .Select(id => new DesktopModuleEntrance(id, running[id].Name, ModuleUiSlots.OverviewActions, 0))
            .Concat(placed[ModuleUiSlots.OverviewActions]).DistinctBy(module => module.Id, StringComparer.Ordinal);

        RenderModuleRegion(ModuleUiSlots.SidebarBeforeOverview, RailIcons, NavOverview, placed[ModuleUiSlots.SidebarBeforeOverview]);
        RenderModuleRegion(ModuleUiSlots.SidebarBeforeRemote, RailIcons, NavConsole, placed[ModuleUiSlots.SidebarBeforeRemote]);
        RenderModuleRegion(ModuleUiSlots.SidebarBeforeUpdate, RailIcons, NavUpdate, placed[ModuleUiSlots.SidebarBeforeUpdate]);
        RenderModuleRegion(ModuleUiSlots.SidebarBeforeCommand, RailIcons, NavMoreTools, placed[ModuleUiSlots.SidebarBeforeCommand]);
        RenderModuleRegion(MoreToolsSlot, RailTools, NavProcs, placed[MoreToolsSlot]);
        if (_activePage == "tools") MoreToolsView.Refresh(RailTools);
        RenderModuleRegion(ModuleUiSlots.OverviewActions, OverviewView.ModuleActionPanel, null, overview);
        RenderModuleRegion(ModuleUiSlots.BgiUpdateActions, UpdateView.ModuleActionPanel, null, placed[ModuleUiSlots.BgiUpdateActions]);
        RenderModuleRegion(ModuleUiSlots.SettingsActions, SettingsView.ModuleActionPanel, null, placed[ModuleUiSlots.SettingsActions]);
        OverviewView.ModuleActionCard.Visibility = OverviewView.ModuleActionPanel.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RefreshTrustModulePage();
        if (_activePage == GroupPageKey && GroupPage.GroupId is { } id)
        {
            if (DesktopPlugins.GroupFor(id) is { } group)
            {
                GroupPage.ShowGroup(group);
                UpdateRailHighlight();
            }
            else if (DesktopPlugins.IsReplacingModule(id))
                GroupPage.ShowReplacing();
            else SetActivePage("overview");
        }
    }

    private void RenderModuleRegion(string slot, Panel panel, Button? anchor, IEnumerable<DesktopModuleEntrance> modules)
    {
        string region = "module-placement:" + slot;
        var defaults = modules.ToArray();
        var entries = defaults.ToDictionary(module => module.Id, StringComparer.Ordinal);
        var ids = ModuleLayoutSettings.Order(region, defaults.Select(module => module.Id));
        _moduleOrders[slot] = ids;
        foreach (var key in _moduleButtons.Keys.Where(key => key.Slot == slot).ToArray())
        {
            var old = _moduleButtons[key];
            if (entries.TryGetValue(key.Id, out var entry) && old.Entry.Name == entry.Name) continue;
            old.Panel.Children.Remove(old.Button);
            _moduleButtons.Remove(key);
        }

        Button? next = anchor;
        for (int i = ids.Length - 1; i >= 0; i--)
        {
            var entry = entries[ids[i]];
            var key = (slot, entry.Id);
            if (!_moduleButtons.TryGetValue(key, out var item))
            {
                var control = CreateModuleButton(entry, sidebar: anchor != null);
                ModuleOrderDrag.Attach(control, region, entry.Id, () => _moduleOrders[slot],
                    orientation: anchor == null ? Orientation.Horizontal : Orientation.Vertical);
                var reset = new MenuItem { Header = "恢复此区域默认顺序" };
                reset.Click += (_, _) => ModuleLayoutSettings.Reset(region);
                var menu = new ContextMenu();
                menu.Items.Add(reset);
                menu.Opened += (_, _) => reset.IsEnabled = ModuleLayoutSettings.HasOrder(region);
                control.ContextMenu = menu;
                _moduleButtons.Add(key, item = new(entry, panel, control));
            }
            MoveBefore(panel.Children, item.Button, next);
            next = item.Button;
        }

        if (anchor == null) panel.Visibility = ids.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void MoveBefore(UIElementCollection elements, Button button, Button? next)
    {
        int oldPosition = elements.IndexOf(button);
        int nextPosition = next == null ? elements.Count : elements.IndexOf(next);
        if (oldPosition >= 0 && oldPosition + 1 == nextPosition) return;
        bool focused = button.IsKeyboardFocusWithin;
        if (oldPosition >= 0) elements.RemoveAt(oldPosition);
        elements.Insert(next == null ? elements.Count : elements.IndexOf(next), button);
        if (focused) button.Focus();
    }

    private Button CreateModuleButton(DesktopModuleEntrance module, bool sidebar)
    {
        var button = new Button { Tag = "module/" + module.Id, ToolTip = module.Name };
        AutomationProperties.SetName(button, module.Name);
        if (sidebar) button.Style = (Style)FindResource("DesktopNavButton");
        else button.SetResourceReference(StyleProperty, "GhostButton");
        button.Content = sidebar ? SidebarModuleContent(module) : new TextBlock
        {
            Text = module.Name, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 240,
        };
        if (!sidebar) button.Margin = new Thickness(0, 2, 7, 2);
        button.Click += (_, _) =>
        {
            NavigateToModule(module.Id, module.Name);
            if (sidebar) CloseRdpNavigation();
        };
        return button;
    }

    private Grid SidebarModuleContent(DesktopModuleEntrance module)
    {
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        content.ColumnDefinitions.Add(new ColumnDefinition());
        content.Children.Add(new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("RailIcon"),
            Data = (Geometry)FindResource(module.Id switch
            {
                DesktopPlugins.GameArchiveId => "ArchiveNavIcon",
                "game-automation" => "ExecutorNavIcon",
                "route-studio" => "RouteStudioNavIcon",
                _ => "ShellModuleIcon"
            }),
        });
        var label = new TextBlock
        {
            Text = module.Name, FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        label.SetBinding(VisibilityProperty, new Binding(nameof(Visibility)) { Source = NavTextCli });
        Grid.SetColumn(label, 1);
        content.Children.Add(label);
        return content;
    }

    internal void NavigateToModule(string id, string name) => TryNavigateToModule(id, name);

    internal void ReturnToModuleRepository(string? moduleId)
    {
        if (ShowModulePage("plugins")) PluginRepositoryView.ShowModuleCard(moduleId);
    }

    internal bool TryNavigateToModule(string id, string name)
    {
        if (!DesktopPlugins.IsModuleRunning(id)) return false;
        string previous = _activePage;
        bool opened;
        try
        {
            if (DesktopPlugins.GroupFor(id) is { } group)
            {
                GroupPage.ShowGroup(group, id);
                opened = ShowModulePage(GroupPageKey);
                UpdateRailHighlight();
            }
            else opened = DesktopModuleEntries.Destination(id) switch
            {
                DesktopModuleDestination.BetterGiTrust => NavigateToTrustSettings(),
                DesktopModuleDestination.Messages => ShowModulePage("messages") && MessageCenterView.Select(id),
                DesktopModuleDestination.Miyoushe => ShowModulePage("miyoushe") && MiyousheModuleView.SelectRegion("cn"),
                DesktopModuleDestination.HoYoLab => ShowModulePage("miyoushe") && MiyousheModuleView.SelectRegion("os"),
                DesktopModuleDestination.Lobby => ShowModulePage("sessions") && LobbyView.OpenMojanModule(),
                DesktopModuleDestination.CoopDogfood => ShowModulePage("sessions") && LobbyView.OpenCoopDogfoodModule(),
                DesktopModuleDestination.RouteUpdate or DesktopModuleDestination.RouteUpload => ShowModulePage("routeupdate"),
                DesktopModuleDestination.BgiJsRepository => ShowModulePage(BgiJsPageKey),
                DesktopModuleDestination.RdpFileDrop => NavigateToRdpFileDropSettings(),
                _ => ShowModulePage("plugins") && PluginRepositoryView.OpenModule(id, name),
            };
        }
        catch (Exception ex)
        {
            App.AppendErrorLog("ModuleNavigation.Open", ex);
            opened = false;
        }
        if (!opened && _activePage != previous)
        {
            try { NavigateTo(previous); }
            catch (Exception ex) { App.AppendErrorLog("ModuleNavigation.Restore", ex); }
        }
        return opened;
    }

    private bool ShowModulePage(string page)
    {
        if (_activePage != page) NavigateTo(page);
        return _activePage == page;
    }

    private bool NavigateToRdpFileDropSettings()
    {
        if (!RdpFileDropModule.Current.SettingsAvailable || !ShowModulePage("rdp-settings")) return false;
        return ConsoleView.GeneralSettingsPanel.ShowFileDropOption();
    }

    private bool NavigateToTrustSettings()
    {
        if (GetTrustModule() == null || !ShowModulePage(TrustPageKey) || _trustModule == null) return false;
        BackFromSessionTrust.Focus();
        return true;
    }

    private void BackFromSessionTrust_Click(object sender, RoutedEventArgs e)
        => ReturnToModuleRepository(BgiTrust.ModuleId);

    private static IDesktopSidebarModule? GetTrustModule() => DesktopPlugins.GetActive(BgiTrust.ModuleId) as IDesktopSidebarModule;

    private void RefreshTrustModulePage()
    {
        if (_activePage != TrustPageKey) return;
        var plugin = GetTrustModule();
        if (plugin != null && ReferenceEquals(_trustModule, plugin)) return;
        DetachTrustModule();
        if (plugin == null)
        {
            if (DesktopPlugins.IsReplacingModule(BgiTrust.ModuleId))
                PageSessionTrust.Content = new TextBlock { Text = "正在切换会话授信模块…", Margin = new Thickness(16) };
            else SetActivePage("overview");
            return;
        }
        try
        {
            var view = DesktopPlugins.CreateModuleView(plugin);
            PageSessionTrust.Content = view;
            _trustModule = plugin;
            plugin.SetLobbyViewActive(view, true);
        }
        catch (Exception ex)
        {
            App.AppendErrorLog("BgiTrust.OpenView", ex);
            DetachTrustModule();
            PageSessionTrust.Content = new TextBlock { Text = "暂时无法打开会话授信，请检查模块状态。", Margin = new Thickness(16) };
        }
    }

    private void DetachTrustModule()
    {
        var plugin = _trustModule;
        var view = PageSessionTrust.Content as FrameworkElement;
        _trustModule = null;
        PageSessionTrust.Content = null;
        if (plugin == null || view == null) return;
        try { plugin.SetLobbyViewActive(view, false); }
        catch (Exception ex) { App.AppendErrorLog("BgiTrust.CloseView", ex); }
    }
}
