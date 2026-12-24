using System;
using System.Windows;
using System.Windows.Media;
using SoulLink.Theme;

namespace SoulLink.Views;

// Static drawing on a single layer per visible account, using the theme's shared, frozen PNGs.
public sealed class AccountIllustration : FrameworkElement
{
    public static readonly DependencyProperty VariantProperty = DependencyProperty.Register(
        nameof(Variant), typeof(int), typeof(AccountIllustration),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty NightProperty = DependencyProperty.Register(
        nameof(Night), typeof(bool), typeof(AccountIllustration),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public int Variant { get => (int)GetValue(VariantProperty); set => SetValue(VariantProperty, value); }
    public bool Night { get => (bool)GetValue(NightProperty); set => SetValue(NightProperty, value); }

    private static readonly (uint left, uint right)[] Colors =
    [
        (0xfffcff, 0xe7d8ff), (0xf9fdff, 0xcfe9ff), (0xfffcfd, 0xffdaea), (0xfffdf5, 0xffe4be),
        (0x29203e, 0x574071), (0x1b253f, 0x305b7f), (0x38233d, 0x78415b), (0x362633, 0x76462d)
    ];
    private static Color Rgb(uint value) => Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);

    protected override void OnRender(DrawingContext dc)
    {
        if (!MoonArt.Decorated || ActualWidth < 1 || ActualHeight < 1) return;
        int pose = Math.Clamp(Variant, 0, 3);
        var (baseColor, tint) = Colors[pose + (Night ? 4 : 0)];
        double w = ActualWidth, h = ActualHeight;
        var bounds = new Rect(0, 0, w, h);
        var clip = new RectangleGeometry(bounds, 18, 18);
        var fill = new LinearGradientBrush(Rgb(baseColor), Rgb(tint), 4);
        fill.GradientStops.Insert(1, new GradientStop(DesktopPalette.Mix(Rgb(baseColor), Rgb(tint), .44), .56));
        dc.PushClip(clip);
        dc.DrawRectangle(fill, null, bounds);
        if (MoonArt.Get($"scene{pose}") is { } scene)
        {
            double size = Math.Max(w * .54, h * scene.Width / scene.Height);
            double sceneHeight = size * scene.Height / scene.Width;
            var sceneRect = new Rect(w - size, (h - sceneHeight) / 2, size, sceneHeight);
            var background = new DrawingGroup();
            using (var paint = background.Open()) paint.DrawImage(scene, sceneRect);
            var fade = new LinearGradientBrush(Color.FromArgb(0,255,255,255), Color.FromArgb(Night ? (byte)117 : (byte)160, 255, 255, 255), 0);
            fade.GradientStops[0].Offset = Math.Clamp(1 - w * .52 / size, 0, .82);
            background.OpacityMask = fade;
            background.Freeze();
            dc.DrawDrawing(background);
        }
        var gold = new SolidColorBrush(Color.FromArgb(Night ? (byte)175 : (byte)155, 232, 192, 129));
        double width = Math.Min(w * .411, h * 1.10);
        double cx = w - width * .53, cy = h * .53;
        var disc = new RadialGradientBrush(Color.FromArgb(12,255,255,255),Color.FromArgb(65,255,240,208));
        dc.DrawEllipse(disc, new Pen(gold, 1.1), new Point(cx,cy),width*.46,width*.46);
        for(int i=0;i<8;i++)
        {
            double x=w*(.32 + .077 * i), y=h * (.09 + .072 * ((i*7+pose) % 11));
            double length = i%3 == 0 ? 4.5 : 2.5;
            dc.DrawEllipse(gold, null, new Point(x,y), length*.18, length);
            dc.DrawEllipse(gold, null, new Point(x,y), length*.76, length*.17);
        }
        dc.Pop();
        if (MoonArt.Get($"girl{pose}") is { } girl)
        {
            double scale = Math.Min(width/girl.Width,(h+8)/girl.Height);
            double artWidth = girl.Width*scale, artHeight = girl.Height*scale;
            dc.DrawImage(girl, new Rect(w-artWidth-5, h-artHeight-4, artWidth, artHeight));
        }
    }
}
