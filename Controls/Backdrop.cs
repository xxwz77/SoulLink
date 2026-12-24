using System;
using System.Windows;
using System.Windows.Media;

namespace SoulLink.Controls;

/// <summary>Static theme surface for the independent windows that already host this element.</summary>
public sealed class AuroraBackdrop : FrameworkElement
{
    private static readonly DependencyProperty SurfaceBrushProperty = DependencyProperty.Register(
        "SurfaceBrush", typeof(Brush), typeof(AuroraBackdrop),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public AuroraBackdrop()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
        SetResourceReference(SurfaceBrushProperty, "DialogUnderlay");
    }

    public void RefreshAnimationState() => InvalidateVisual();

    public void InvalidateStaticFrame() => InvalidateVisual();

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        if (GetValue(SurfaceBrushProperty) is Brush brush && RenderSize.Width > 0 && RenderSize.Height > 0)
            drawing.DrawRectangle(brush, null, new Rect(RenderSize));
        if (!Theme.MoonArt.Decorated || ActualWidth < 260 || ActualHeight < 112) return;
        // Restrict the ornament to the quiet end of the title strip.
        if (Theme.MoonArt.Get("crescent") is { } moon)
        {
            double side = Math.Clamp(ActualWidth * .105, 32, 70);
            drawing.PushOpacity(.18);
            drawing.DrawImage(moon, new Rect(ActualWidth - side - 48, 8, side, side));
            drawing.Pop();
        }
    }
}
