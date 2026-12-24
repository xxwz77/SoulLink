using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace SoulLink.Theme;

internal sealed class MainPageCards : DependencyObject
{
    private static readonly DependencyProperty BackgroundOpacityProperty = DependencyProperty.Register(
        "BackgroundOpacity", typeof(double), typeof(MainPageCards), new PropertyMetadata(1.0));

    private static readonly string[] BackgroundKeys =
    [
        "DesktopPanel", "GlassFill", "GlassFillStrong", "PanelBackground",
        "OverviewAccountsCard", "OverviewActionsCard", "OverviewAutomationCard", "OverviewLogCard",
    ];

    internal void ApplyTheme(ResourceDictionary resources)
    {
        foreach (string key in BackgroundKeys)
        {
            if (Application.Current.TryFindResource(key) is not Brush themeBrush) continue;
            Brush background = themeBrush.CloneCurrentValue();

            var palette = Services.ThemeManager.Palette;
            if (!palette.IsPlain)
            {
                // The opacity binding is the sole transparency control. Preserve the theme's
                // pigments without multiplying its alpha into the user's slider a second time.
                var tint = palette.Dark ? Color.FromRgb(12,15,34) : Colors.White;
                Color Opaque(Color color) => palette.IsDefault || palette.IsEdition || palette.IsMoon || palette.CornerArt != null
                    ? Color.FromRgb(color.R, color.G, color.B)
                    : DesktopPalette.Mix(tint, color, .12);
                if (background is SolidColorBrush solid) solid.Color = palette.IsDefault || palette.IsEdition || palette.IsMoon || palette.CornerArt != null ? Opaque(solid.Color) : tint;
                else if (background is GradientBrush gradient)
                    foreach (GradientStop stop in gradient.GradientStops)
                        stop.Color = Opaque(stop.Color);
            }

            BindingOperations.SetBinding(background, Brush.OpacityProperty, new Binding
            {
                Source = this,
                Path = new PropertyPath(BackgroundOpacityProperty),
                Mode = BindingMode.OneWay,
            });
            resources[key] = background;
        }
    }

    internal void PreviewTransparency(int transparency) => SetValue(BackgroundOpacityProperty, 1 - transparency / 100.0);
}
