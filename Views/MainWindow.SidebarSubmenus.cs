using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace SoulLink.Views;

public partial class MainWindow
{
    private sealed record SidebarTab(string Label, Action Open);

    private readonly Popup _sidebarSubmenu = new()
    {
        Placement = PlacementMode.Right, HorizontalOffset = 5, AllowsTransparency = true, StaysOpen = false,
    };
    private readonly StackPanel _sidebarSubmenuItems = new() { MinWidth = 156 };
    private readonly List<SidebarTab> _sidebarTabs = new();
    private Button? _sidebarSubmenuAnchor;
    private string? _sidebarSuppressedTooltip;

    private void InitializeSidebarSubmenus()
    {
        var frame = new Border
        {
            Padding = new Thickness(5),
            BorderThickness = new Thickness(1),
            Child = _sidebarSubmenuItems,
        };
        frame.SetResourceReference(Border.CornerRadiusProperty, "DesktopMenuRadius");
        frame.SetResourceReference(Border.BackgroundProperty, "PopupBackground");
        frame.SetResourceReference(Border.BorderBrushProperty, "DesktopGlassEdge");
        _sidebarSubmenu.Child = frame;
        _sidebarSubmenu.Closed += (_, _) => CloseSidebarSubmenu();
        _sidebarSubmenuItems.PreviewKeyDown += SidebarItems_KeyDown;
        KeyboardNavigation.SetTabNavigation(_sidebarSubmenuItems, KeyboardNavigationMode.Cycle);

        foreach (var anchor in new[] { NavConsole, NavUpdate, NavSessions, NavMiyoushe, NavMessages, NavSettings, NavPluginRepository })
        {
            anchor.PreviewMouseRightButtonUp += SidebarAnchor_RightClick;
            anchor.PreviewKeyDown += SidebarAnchor_KeyDown;
            AutomationProperties.SetHelpText(anchor, "按向右键或右键打开子菜单");
            anchor.IsVisibleChanged += (_, e) =>
            {
                if (e.NewValue is false && ReferenceEquals(_sidebarSubmenuAnchor, anchor))
                    CloseSidebarSubmenu();
            };
        }
    }

    private void SidebarAnchor_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button anchor && OpenSidebarSubmenu(anchor))
        {
            (_sidebarSubmenuItems.Children[0] as Button)?.Focus();
            e.Handled = true;
        }
    }

    private void SidebarAnchor_KeyDown(object sender, KeyEventArgs e)
    {
        if ((e.Key == Key.Right || e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)
            && OpenSidebarSubmenu((Button)sender))
        {
            (_sidebarSubmenuItems.Children[0] as Button)?.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _sidebarSubmenu.IsOpen)
        {
            var anchor = _sidebarSubmenuAnchor;
            CloseSidebarSubmenu();
            anchor?.Focus();
            e.Handled = true;
        }
    }

    private void SidebarItems_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
            case Key.Left:
                var anchor = _sidebarSubmenuAnchor;
                CloseSidebarSubmenu();
                anchor?.Focus();
                break;
            case Key.Down:
            case Key.Up:
                if (Keyboard.FocusedElement is not Button current) return;
                var items = _sidebarSubmenuItems.Children;
                int next = items.IndexOf(current) + (e.Key == Key.Down ? 1 : -1);
                ((Button)items[(next + items.Count) % items.Count]).Focus();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private bool OpenSidebarSubmenu(Button anchor)
    {
        if (ReferenceEquals(_sidebarSubmenuAnchor, anchor) && _sidebarSubmenu.IsOpen) return true;
        CloseSidebarSubmenu();
        if (!PopulateSidebarSubmenu(anchor)) return false;
        _sidebarSubmenuAnchor = anchor;
        _sidebarSuppressedTooltip = anchor.ToolTip as string;
        anchor.ToolTip = null;
        _sidebarSubmenu.PlacementTarget = anchor;
        _sidebarSubmenu.IsOpen = true;
        return true;
    }

    private void CloseSidebarSubmenu()
    {
        if (_sidebarSubmenuAnchor is not { } anchor) return;
        _sidebarSubmenuAnchor = null;
        _sidebarSubmenu.IsOpen = false;
        _sidebarSubmenu.PlacementTarget = null;
        _sidebarSubmenuItems.Children.Clear();
        _sidebarTabs.Clear();
        anchor.ToolTip = _sidebarSuppressedTooltip;
        _sidebarSuppressedTooltip = null;
    }

    private void RefreshOpenSidebarSubmenu()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshOpenSidebarSubmenu);
            return;
        }
        if (_sidebarSubmenuAnchor is { } anchor && !PopulateSidebarSubmenu(anchor))
        {
            bool hadFocus = _sidebarSubmenuItems.IsKeyboardFocusWithin;
            CloseSidebarSubmenu();
            if (hadFocus && anchor.IsVisible) anchor.Focus();
        }
    }

    private bool PopulateSidebarSubmenu(Button anchor)
    {
        var tabs = GetSidebarTabs((string)anchor.Tag).ToArray();
        if (tabs.Length == 0) return false;
        var focused = Keyboard.FocusedElement as Button;
        int focusedIndex = focused == null ? -1 : _sidebarSubmenuItems.Children.IndexOf(focused);
        bool rebuild = !_sidebarTabs.Select(tab => tab.Label).SequenceEqual(tabs.Select(tab => tab.Label));
        _sidebarTabs.Clear();
        _sidebarTabs.AddRange(tabs);
        if (!rebuild) return true;

        _sidebarSubmenuItems.Children.Clear();
        for (int i = 0; i < tabs.Length; i++)
        {
            var item = new Button
            {
                Content = tabs[i].Label,
                Tag = i,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(1),
            };
            item.SetResourceReference(StyleProperty, "GhostButton");
            item.Click += (_, _) =>
            {
                var open = _sidebarTabs[(int)item.Tag].Open;
                bool keyboard = SoulLink.Controls.KeyboardFocusPresentation.Current.FromKeyboard;
                CloseSidebarSubmenu();
                open();
                CloseRdpNavigation();
                if (keyboard && anchor.IsVisible) anchor.Focus();
            };
            _sidebarSubmenuItems.Children.Add(item);
        }
        if (focusedIndex >= 0)
            ((Button)_sidebarSubmenuItems.Children[Math.Min(focusedIndex, tabs.Length - 1)]).Focus();
        return true;
    }

    private IEnumerable<SidebarTab> GetSidebarTabs(string page)
    {
        return page switch
        {
            "console" => new[]
            {
                new SidebarTab("用户配置", NavigateToRdpUserConfiguration),
                new SidebarTab("RDP 设置", () => NavigateTo("rdp-settings"))
            },
            "update" => FromTabStrip<Button>(UpdateTabs, OpenUpdateTab),
            "sessions" => FromTabStrip<ToggleButton>(LobbyView.LobbyTabs, tab =>
            {
                NavigateTo("sessions");
                LobbyView.SelectLobbySection(tab);
            }),
            "settings" => FromTabStrip<RadioButton>(SettingsView.SettingsTabs, tab =>
            {
                NavigateTo("settings");
                SettingsView.ShowSettingsSection(tab);
            }),
            "plugins" => FromTabStrip<Button>(PluginRepositoryView.CategoryTabs, tab =>
            {
                NavigateTo("plugins");
                PluginRepositoryView.SelectCategory((string)tab.Tag);
            }),
            "miyoushe" => MiyousheModulePage.AvailableTabs()
                .Select(tab => new SidebarTab(tab.Label, () => NavigateToMiyoushe(tab.Region))),
            "messages" => MessageCenterPage.ModuleTabs()
                .Select(tab => new SidebarTab(tab.Label, () => NavigateToMessages(tab.Plugin.Id))),
            _ => Array.Empty<SidebarTab>(),
        };
    }

    private static IEnumerable<SidebarTab> FromTabStrip<T>(Panel strip, Action<T> open) where T : ButtonBase
    {
        // Visibility here is the tab's own setting. Its page can be hidden while browsing the sidebar.
        foreach (var tab in strip.Children.OfType<T>())
            if (tab.Visibility == Visibility.Visible && tab.IsEnabled && tab.Content is string label)
                yield return new SidebarTab(label, () => open(tab));
    }
}
