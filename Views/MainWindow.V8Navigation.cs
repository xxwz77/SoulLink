using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    internal void ImportAccounts(Button sender)
    {
        NavigateTo("rdp-settings");
        ImportRdpUsers_Click(sender, new RoutedEventArgs());
    }

    private void MoreTools_Click(object sender, RoutedEventArgs e)
    {
        CloseSidebarSubmenu();
        if (_activePage != "tools")
        {
            NavigateTo("tools");
            return;
        }
        bool expand = RailTools.Visibility != Visibility.Visible;
        RailTools.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        ToolsChevron.RenderTransformOrigin = new Point(.5, .5);
        ToolsChevron.RenderTransform = expand ? new RotateTransform(90) : Transform.Identity;
        AutomationProperties.SetHelpText(NavMoreTools, expand ? "收起工具列表" : "展开工具列表");
        if (expand) RailTools.BringIntoView();
        UpdateRailHighlight();
    }

    private void Lightweight_Click(object sender, RoutedEventArgs e)
    {
        var settings = App.Config.Settings;
        settings.DesktopLightweight = !settings.DesktopLightweight;
        SaveWorkbenchAppearance();
        ThemeManager.RefreshEffects();
    }

    private void ToneShortcut_Click(object sender, RoutedEventArgs e)
    {
        var settings = App.Config.Settings;
        bool dark = !ThemeManager.IsDark;
        if (ThemeManager.Palette.Partner is { } partner)
        {
            if (dark) settings.DarkThemeId = partner.Id;
            else settings.LightThemeId = partner.Id;
        }
        settings.ThemeMode = dark ? 2 : 1;
        SaveWorkbenchAppearance();
    }

    private void CompactShortcut_Click(object sender, RoutedEventArgs e)
    {
        var settings = App.Config.Settings;
        settings.DesktopCompact = !settings.DesktopCompact;
        SaveWorkbenchAppearance();
    }

    private static void SaveWorkbenchAppearance()
    {
        ConfigStore.Save(App.Config);
        ThemeManager.Apply();
    }

    private void RefreshWorkbenchAppearance()
    {
        var settings = App.Config.Settings;
        Selector.SetIsSelected(NavLite, settings.DesktopLightweight);
        NavTextLite.Text = settings.DesktopLightweight ? "轻量模式已开" : "轻量模式";
        NavLite.ToolTip = settings.DesktopLightweight ? "关闭轻量模式，恢复主题效果" : "开启轻量模式";
        AutomationProperties.SetName(NavLite, NavTextLite.Text);
        ToneGlyph.Data = (Geometry)FindResource(ThemeManager.IsDark ? "NavSunIcon" : "NavMoonIcon");
        ToneShortcut.ToolTip = ThemeManager.IsDark ? "切换至浅色" : "切换至深色";
        CompactGlyph.Data = (Geometry)FindResource(settings.DesktopCompact ? "NavSpaciousIcon" : "NavCompactIcon");
        CompactShortcut.ToolTip = settings.DesktopCompact ? "恢复宽松布局" : "切换至紧凑布局";
        RefreshThemeDrawer();
    }
}
