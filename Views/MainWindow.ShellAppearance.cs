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

    internal void UpdateNavSurfaceShape(bool collapsed)
    {
        // NavRail owns the original layout slot and HWND bounds. The inset surface only paints the rail.
        NavRail.Background = Brushes.Transparent;
        NavRail.ClearValue(Border.BorderBrushProperty);
        NavRailSurface.CornerRadius = new CornerRadius(collapsed ? 14 : 17);
        if (HamburgerGlyph != null)
            HamburgerGlyph.Data = (Geometry)FindResource(collapsed ? "ShellMenuIcon" : "ShellMenuCollapseIcon");

        var palette = ThemeManager.Palette;
        if (_shellPalette == palette) return;
        _shellPalette = palette;
        var glass = DesktopPalette.Mix(palette.Base, palette.Surface, .48);
        var sheen = DesktopPalette.Mix(glass, Colors.White, palette.Dark ? .10 : .44);
        var accent = DesktopPalette.Mix(glass, palette.Motif, .18);
        Color Alpha(Color color, byte opacity) => DesktopPalette.WithAlpha(color, opacity);

        NavRailSurface.Background = palette.IsPlain
            ? new SolidColorBrush(glass)
            : ShellGradient(new Point(0, 0), new Point(.8, 1),
                (Alpha(sheen, 206), 0), (Alpha(glass, palette.Dark ? (byte)193 : (byte)219), .38),
                (Alpha(accent, palette.Dark ? (byte)172 : (byte)208), 1));
        NavRailSurface.BorderBrush = ShellGradient(new Point(0, 0), new Point(1, 1),
            (Alpha(palette.Highlight, palette.Dark ? (byte)97 : (byte)176), 0),
            (Alpha(palette.Accent, 35), .68), (Alpha(palette.Highlight, 79), 1));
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
