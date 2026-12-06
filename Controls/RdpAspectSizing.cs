using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoulLink.Controls;

internal static class RdpAspectSizing
{
    internal static Rect Resize(int edge, Rect proposed, Size current, Size minimum, Size maximum, double ratio,
        Func<double, Size> getInsets)
    {
        bool left = edge is 1 or 4 or 7;
        bool right = edge is 2 or 5 or 8;
        bool top = edge is 3 or 4 or 5;
        bool bottom = edge is 6 or 7 or 8;
        bool horizontal = left || right, vertical = top || bottom;
        if (!horizontal && !vertical) return proposed;

        double width = Math.Clamp(proposed.Width, minimum.Width, maximum.Width);
        double height = Math.Clamp(proposed.Height, minimum.Height, maximum.Height);
        bool widthDrives = horizontal && (!vertical ||
            Math.Abs(proposed.Width - current.Width) >= Math.Abs(proposed.Height - current.Height) * ratio);
        if (widthDrives)
        {
            height = HeightFor(width);
            if (height < minimum.Height || height > maximum.Height)
            {
                height = Math.Clamp(height, minimum.Height, maximum.Height);
                width = WidthFor(height, width);
            }
        }
        else
        {
            double requestedWidth = WidthFor(height, width);
            width = Math.Clamp(requestedWidth, minimum.Width, maximum.Width);
            if (Math.Abs(width - requestedWidth) > 1) height = HeightFor(width);
        }

        width = Math.Clamp(Math.Round(width), minimum.Width, maximum.Width);
        height = Math.Clamp(Math.Round(height), minimum.Height, maximum.Height);
        // Keep the edge opposite the mouse fixed. A side-only drag grows around
        // the centre of the perpendicular axis.
        double x = left ? proposed.Right - width : right ? proposed.Left : proposed.Left + (proposed.Width - width) / 2;
        double y = top ? proposed.Bottom - height : bottom ? proposed.Top : proposed.Top + (proposed.Height - height) / 2;
        return new Rect(x, y, width, height);

        double HeightFor(double windowWidth)
        {
            var insets = getInsets(windowWidth);
            return Math.Max(1, windowWidth - insets.Width) / ratio + insets.Height;
        }

        double WidthFor(double windowHeight, double initialWidth)
        {
            // Toolbar wrapping changes the vertical inset at specific widths.
            // Resolve again at the proposed width. If it alternates across a wrap
            // boundary, use the narrower result and let the viewport fit inside it.
            var insets = getInsets(initialWidth);
            double first = Math.Max(1, windowHeight - insets.Height) * ratio + insets.Width;
            insets = getInsets(Math.Clamp(first, minimum.Width, maximum.Width));
            double second = Math.Max(1, windowHeight - insets.Height) * ratio + insets.Width;
            if (Math.Abs(first - second) <= 1) return second;
            insets = getInsets(Math.Clamp(second, minimum.Width, maximum.Width));
            double third = Math.Max(1, windowHeight - insets.Height) * ratio + insets.Width;
            return Math.Abs(third - second) <= 1 ? third : Math.Min(second, third);
        }
    }
}

public sealed class RdpAspectViewport : Decorator
{
    private double _pixelRatio;
    private Size _frameInsets;

    internal void SetAspect(double pixelRatio, Size frameInsets)
    {
        if (_pixelRatio == pixelRatio && _frameInsets == frameInsets) return;
        _pixelRatio = pixelRatio;
        _frameInsets = frameInsets;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child == null) return default;
        Child.Measure(FitArea(availableSize));
        return Child.DesiredSize;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var fitted = FitArea(arrangeSize);
        Child?.Arrange(new Rect((arrangeSize.Width - fitted.Width) / 2, (arrangeSize.Height - fitted.Height) / 2,
            fitted.Width, fitted.Height));
        return arrangeSize;
    }

    private Size FitArea(Size available)
    {
        if (_pixelRatio <= 0 || available.Width <= _frameInsets.Width || available.Height <= _frameInsets.Height ||
            !double.IsFinite(available.Width) || !double.IsFinite(available.Height)) return available;

        var dpi = VisualTreeHelper.GetDpi(this);
        double width = (available.Width - _frameInsets.Width) * dpi.DpiScaleX;
        double height = (available.Height - _frameInsets.Height) * dpi.DpiScaleY;
        if (width / height > _pixelRatio) width = Math.Round(height * _pixelRatio);
        else height = Math.Round(width / _pixelRatio);
        return new Size(Math.Min(available.Width, width / dpi.DpiScaleX + _frameInsets.Width),
            Math.Min(available.Height, height / dpi.DpiScaleY + _frameInsets.Height));
    }
}
