using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace SoulLink.Theme;

/// <summary>Paint separators behind the four existing cells, without adding columns or hit targets.</summary>
public sealed class OverviewMetricPanel : UniformGrid
{
    public static readonly DependencyProperty DividerProperty = DependencyProperty.Register(
        nameof(Divider), typeof(ImageSource), typeof(OverviewMetricPanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty RuleProperty = DependencyProperty.Register(
        nameof(Rule), typeof(Brush), typeof(OverviewMetricPanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty WaveProperty = DependencyProperty.Register(
        nameof(Wave), typeof(Brush), typeof(OverviewMetricPanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public ImageSource? Divider
    {
        get => (ImageSource?)GetValue(DividerProperty);
        set => SetValue(DividerProperty, value);
    }

    public Brush? Rule
    {
        get => (Brush?)GetValue(RuleProperty);
        set => SetValue(RuleProperty, value);
    }

    public Brush? Wave
    {
        get => (Brush?)GetValue(WaveProperty);
        set => SetValue(WaveProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (RenderSize.Width < 1 || RenderSize.Height < 1) return;
        if (Wave is SolidColorBrush { Color.A: > 0 } wave)
        {
            var path = new StreamGeometry();
            double width = RenderSize.Width;
            double handle = Math.Min(14, width * .04);
            const double y = 2;
            using (var line = path.Open())
            {
                line.BeginFigure(new Point(11, y), false, false);
                line.BezierTo(new Point(width / 3, y - handle), new Point(width * 2 / 3, y + handle),
                    new Point(width - 11, y), true, false);
            }
            path.Freeze();
            dc.DrawGeometry(null, new Pen(wave, 1), path);
        }

        var mark = Divider;
        bool showMark = mark is { Width: > 0 } && RenderSize.Height >= 24;
        var ink = new Pen(Rule, 1);
        double mid = RenderSize.Height / 2;
        for (int i = 1; i < InternalChildren.Count; i++)
        {
            // Use the shared boundary after WPF layout rounding, not an offset from either icon.
            var previous = InternalChildren[i - 1];
            double right = VisualTreeHelper.GetOffset(previous).X + previous.RenderSize.Width;
            double x = (right + VisualTreeHelper.GetOffset(InternalChildren[i]).X) / 2;
            if (showMark)
            {
                dc.DrawImage(mark, new Rect(x - 11, mid - 11, 22, 22));
            }
            else dc.DrawLine(ink, new Point(x, mid / 2), new Point(x, mid * 1.5));
        }
    }
}
