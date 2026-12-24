using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoulLink.Theme;

// Shared by WPF dialogs and code-built utility windows. The scene is part of the
// window surface, never a hit-testable element above a form, browser or QR code.
internal static class MoonDialogArt
{
    private const string SurfaceKey = "MoonDialogSurface";
    private const string WindowKey = "MoonDialogWindow";

    internal static void Apply(ResourceDictionary resources, DesktopPalette palette)
    {
        resources[SurfaceKey] = resources["DialogSurface"];
        resources[WindowKey] = resources["WindowBackground"];
        if (!MoonArt.Decorated) return;
        var baseTone = palette.Dark ? Color.FromRgb(34,31,56) : Color.FromRgb(251,249,255);
        var cloud = palette.Dark ? Color.FromRgb(64,48,82) : Color.FromRgb(235,224,255);
        var canvas = new DrawingGroup();
        using (var dc = canvas.Open())
        {
            var rect = new Rect(0,0,640,420);
            dc.DrawRectangle(new LinearGradientBrush(cloud, baseTone, 73), null, rect);
            if (MoonArt.Get("scene1") is { } scene)
            {
                dc.PushOpacity(palette.Dark ? .17 : .24);
                dc.DrawImage(scene, rect);
                dc.Pop();
            }
            var wash = new LinearGradientBrush(baseTone, DesktopPalette.WithAlpha(baseTone, 0), 0);
            wash.GradientStops[0].Offset = .32;
            dc.DrawRectangle(wash, null, rect);
            var veil = new LinearGradientBrush(DesktopPalette.WithAlpha(baseTone, 0), baseTone, 90);
            veil.GradientStops[1].Offset = .48;
            dc.DrawRectangle(veil, null, rect);
        }
        var surface = new DrawingBrush(canvas) { Stretch = Stretch.Fill };
        surface.Freeze();
        resources[WindowKey] = resources[SurfaceKey] = resources["DialogUnderlay"] = surface;
    }

    internal static void Attach(Window window)
    {
        if (window.Content is not FrameworkElement root || window is Views.MainWindow ||
            window.GetType().Name == "CoopClientWindow" ||
            (window.GetType() != typeof(Window) && window.GetType().Namespace is not ("SoulLink.Views" or "SoulLink.Plugins.CoopDogfood"))) return;

        // The actual frame can be the root or the outer border inside a shadow grid.
        FrameworkElement shell = root;
        if (root is Grid grid && grid.Children.Count > 0 && grid.Children[0] is Border outer &&
            outer.HorizontalAlignment == HorizontalAlignment.Stretch &&
            outer.VerticalAlignment == VerticalAlignment.Stretch &&
            (grid.RowDefinitions.Count <= 1 || Grid.GetRowSpan(outer) == grid.RowDefinitions.Count) &&
            (grid.ColumnDefinitions.Count <= 1 || Grid.GetColumnSpan(outer) == grid.ColumnDefinitions.Count))
            shell = outer;
        shell.SetResourceReference(MoonFrame.EnabledProperty, "MoonFrameEnabled");
        BindExistingSurface(window, Control.BackgroundProperty);
        if (shell is Border) BindExistingSurface(shell, Border.BackgroundProperty);
        else if (shell is Panel) BindExistingSurface(shell, Panel.BackgroundProperty);
    }

    private static void BindExistingSurface(FrameworkElement element, DependencyProperty property)
    {
        if (element.GetValue(property) is not Brush brush ||
            System.Windows.Data.BindingOperations.IsDataBound(element, property)) return;
        if (ReferenceEquals(brush, element.TryFindResource("DialogSurface")))
            element.SetResourceReference(property, SurfaceKey);
        else if (ReferenceEquals(brush, element.TryFindResource("WindowBackground")))
            element.SetResourceReference(property, WindowKey);
    }
}
