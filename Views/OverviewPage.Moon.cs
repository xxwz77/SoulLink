using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SoulLink.Services;
using SoulLink.Theme;

namespace SoulLink.Views;

public partial class OverviewPage
{
    private sealed record GroupProgress(int Current, int Total, string Detail)
    {
        public string Count => $"{Current} / {Total}";
        public bool AtEnd => Current == Total;
    }

    // Follow the live resource so theme previews also update an already mounted page.
    public static readonly DependencyProperty MoonCardsProperty = DependencyProperty.Register(
        nameof(MoonCards), typeof(Visibility), typeof(OverviewPage),
        new PropertyMetadata(Visibility.Collapsed));

    public Visibility MoonCards
    {
        get => (Visibility)GetValue(MoonCardsProperty);
        set => SetValue(MoonCardsProperty, value);
    }

    private void UpdateRowDensity()
    {
        AccountsList.Resources["AccountLineHeight"] = _compactRows ? 36d : 53d;
        AccountsList.Resources["MoonLineHeight"] = _compactRows ? 42d : 78d;
    }

    private void Progress_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not ProgressBar { IsVisible: true, ActualWidth: > 0, Maximum: > 0 } bar ||
            !MoonArt.MotionActive || ThemeManager.AnimationsDisabled || !_refresh.Focused ||
            e.NewValue <= e.OldValue || bar.Template?.FindName("ProgressFace", bar) is not Canvas face) return;

        // Let the bar and the accessible value update immediately. Only the portrait eases into position.
        double distance = Math.Min(24, bar.ActualWidth * (e.NewValue - e.OldValue) / bar.Maximum);
        var offset = new TranslateTransform();
        face.RenderTransform = offset;
        var motion = new DoubleAnimation(-distance, 0, TimeSpan.FromMilliseconds(190))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        Timeline.SetDesiredFrameRate(motion, 20);
        offset.BeginAnimation(TranslateTransform.XProperty, motion);
    }

    private void Progress_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && sender is ProgressBar bar &&
            bar.Template?.FindName("ProgressFace", bar) is Canvas { RenderTransform: TranslateTransform offset })
            offset.BeginAnimation(TranslateTransform.XProperty, null);
    }
}

// A single non-interactive drawing keeps the frame independent of scroll and content measurement.
public sealed class MoonOverviewFrame : FrameworkElement
{
    public static readonly DependencyProperty GoldProperty = DependencyProperty.Register(
        nameof(Gold), typeof(Brush), typeof(MoonOverviewFrame),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? Gold
    {
        get => (Brush?)GetValue(GoldProperty);
        set => SetValue(GoldProperty, value);
    }

    private static readonly Geometry Branch = Frozen(
        "M0,46 V15 Q0,0 15,0 H46 M0,32 Q6,19 17,16 C28,11 17,9 15,15 Q17,5 32,0");
    private static readonly Geometry Spark = Frozen(
        "M10,3 Q11,9 16,10 Q11,11 10,17 Q9,11 4,10 Q9,9 10,3 Z");
    private static readonly Geometry Tail = Frozen(
        "M-44,0 C-18,0 -15,-7 -5,-2 Q-13,5 -22,0 M44,0 C18,0 15,-7 5,-2 Q13,5 22,0 M-5,0 L0,-6 5,0 0,6 Z");

    private static Geometry Frozen(string path)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var ink = Gold;
        double width = ActualWidth, height = ActualHeight;
        if (ink == null || width < 110 || height < 56) return;
        var pen = new Pen(ink, 1);
        dc.PushOpacity(.42);
        dc.DrawRoundedRectangle(null, pen, new Rect(6, 6, width - 12, height - 12), 15, 15);
        dc.Pop();
        dc.PushOpacity(.9);
        for (int i = 0; i < 4; i++)
        {
            bool right = (i & 1) != 0, bottom = i > 1;
            dc.PushTransform(new MatrixTransform(right ? -1 : 1, 0, 0, bottom ? -1 : 1,
                right ? width - 6 : 6, bottom ? height - 6 : 6));
            dc.DrawGeometry(null, pen, Branch);
            dc.DrawGeometry(ink, null, Spark);
            dc.DrawEllipse(ink, null, new Point(6, 23), 1.65, 1.65);
            dc.DrawEllipse(ink, null, new Point(23, 5), 1.65, 1.65);
            dc.Pop();
        }
        dc.PushTransform(new TranslateTransform(width / 2, height - 7));
        dc.DrawGeometry(null, pen, Tail);
        dc.DrawEllipse(ink, null, new Point(), 2, 2);
        dc.Pop();
        dc.Pop();
    }
}
