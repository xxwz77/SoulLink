using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using SoulLink.Services;
using SoulLink.Theme;

namespace SoulLink.Views;

public partial class MainWindow
{
    private DesktopPalette? _shellPalette;

    private void RefreshSceneBanner()
    {
        if (_chromeFullscreen) return;
        bool viewport = IsRdpViewportVisible;
        bool banner = !viewport && ThemeManager.Palette is { IsBanner: true, IsPlain: false };
        SceneBanner.Visibility = banner ? Visibility.Visible : Visibility.Collapsed;
        SceneBanner.Height = ThemeManager.Palette.IsDefault ? 165 : _activePage == "overview" ? 135 : 138;
        PageHost.Margin = viewport ? new Thickness(0) : new Thickness(17, 0, 17, 16);
        ScenePattern.Visibility = viewport ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateSidebarFoot()
    {
        // The menu keeps all available space when the module list grows or the window shrinks.
        double available = SidebarViewport.ActualHeight - RailIcons.ActualHeight;
        SidebarFoot.MaxHeight = ThemeManager.Palette.IsMoon ? System.Math.Clamp(available - 12, 0, 134) : 84;
        SidebarFoot.Visibility = !_navCollapsed && available >= 94
            ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void UpdateNavSurfaceShape(bool collapsed)
    {
        // NavRail owns the original layout slot and HWND bounds. The inset surface only paints the rail.
        UpdateSidebarFoot();
        NavRail.Background = Brushes.Transparent;
        NavRail.ClearValue(Border.BorderBrushProperty);
        if (HamburgerGlyph != null)
            HamburgerGlyph.Data = (Geometry)FindResource(collapsed ? "ShellMenuIcon" : "ShellMenuCollapseIcon");

        var palette = ThemeManager.Palette;
        if (_shellPalette == palette) return;
        _shellPalette = palette;
        var glass = DesktopPalette.Mix(palette.Base, palette.Surface, .48);
        var sheen = DesktopPalette.Mix(glass, Colors.White, palette.Dark ? .10 : .44);
        Color Alpha(Color color, byte opacity) => DesktopPalette.WithAlpha(color, opacity);

        ShellTitleWash.Background = ShellGradient(new Point(0, 0), new Point(1, 1),
            (Alpha(sheen, palette.Dark ? (byte)111 : (byte)128), 0),
            (Alpha(glass, 34), .52), (Alpha(glass, 65), 1));
    }

    private static Brush ShellGradient(Point from, Point to, params (Color Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = from, EndPoint = to };
        foreach (var stop in stops) brush.GradientStops.Add(new GradientStop(stop.Color, stop.Offset));
        brush.Freeze();
        return brush;
    }

    private void UpdateMaxGlyph()
    {
        bool maximized = WindowState == WindowState.Maximized;
        WindowMaxGlyph.Data = (Geometry)FindResource(maximized ? "ShellRestoreIcon" : "ShellMaximizeIcon");
        string label = maximized ? "还原大小" : "最大化";
        BtnMax.ToolTip = label;
        AutomationProperties.SetName(BtnMax, label);
    }
}
