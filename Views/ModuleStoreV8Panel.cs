using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace SoulLink.Views;

/// <summary>均分卡片宽度，每行独立取最高项，长说明不会撑高其他行。</summary>
public sealed class ModuleStoreV8Panel : Panel
{
    private const double Gap = 17;
    private const double CardWidth = 355;

    protected override Size MeasureOverride(Size availableSize) => LayoutCards(availableSize.Width, measure: true);
    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutCards(finalSize.Width, measure: false);
        return finalSize;
    }

    private Size LayoutCards(double width, bool measure)
    {
        if (!double.IsFinite(width)) width = CardWidth;
        var items = InternalChildren.Cast<UIElement>().Where(item => item.Visibility != Visibility.Collapsed).ToArray();
        if (items.Length == 0) return default;
        int columns = Math.Clamp((int)((width + Gap) / (CardWidth + Gap)), 1, items.Length);
        double cell = Math.Max(0, (width + Gap) / columns - Gap);
        double y = 0;
        for (int start = 0; start < items.Length; start += columns)
        {
            int end = Math.Min(start + columns, items.Length);
            if (start > 0) y += Gap;
            double height = 0;
            for (int i = start; i < end; i++)
            {
                if (measure) items[i].Measure(new Size(cell, double.PositiveInfinity));
                height = Math.Max(height, items[i].DesiredSize.Height);
            }
            if (!measure)
                for (int i = start; i < end; i++)
                    items[i].Arrange(new Rect((i - start) * (cell + Gap), y, cell, height));
            y += height;
        }
        return new Size(width, y);
    }
}
