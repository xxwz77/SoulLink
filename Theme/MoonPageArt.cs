using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SoulLink.Theme;

// A layout-neutral, non-interactive scene for the unused width of a title row.
// Keep actions in their own DockPanel slots, outside the painting area.
public sealed class MoonPageArt : FrameworkElement
{
    public int Scene { get; set; }
    public bool IsPanel { get; set; }
    public string Portrait { get; set; } = "girl0";

    public static readonly DependencyProperty NightProperty = DependencyProperty.Register(
        nameof(Night), typeof(bool), typeof(MoonPageArt),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public bool Night { get => (bool)GetValue(NightProperty); set => SetValue(NightProperty, value); }

    public MoonPageArt()
    {
        IsHitTestVisible = false;
        SetResourceReference(VisibilityProperty, "MoonCardsVisible");
        SetResourceReference(NightProperty, "MoonCardNight");
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    internal static Grid Heading(FrameworkElement title, int scene, string icon)
    {
        var label = new DockPanel();
        label.SetResourceReference(MarginProperty, "MoonHeaderInset");
        var emblem = new Image();
        emblem.SetResourceReference(StyleProperty, "MoonSectionIcon");
        emblem.SetResourceReference(Image.SourceProperty, "MoonArt." + icon);
        label.Children.Add(emblem);
        label.Children.Add(title);
        return new Grid { Children = { new MoonPageArt { Scene = scene, Portrait = "girl" + scene }, label } };
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (!MoonArt.Decorated || w < 32 || h < 18) return;
        bool panel = IsPanel || h > 125 && w < h * 2.1;
        var bounds = new Rect(0, 0, w, h);
        int n = Math.Clamp(Scene, 0, 3);
        Color baseTone = Night ? Color.FromRgb(40, 33, 65) : Color.FromRgb(252, 249, 255);
        Color accent = (Night, n) switch
        {
            (true, 1) => Color.FromRgb(52, 70, 109),
            (true, 2) => Color.FromRgb(90, 50, 83),
            (true, 3) => Color.FromRgb(81, 53, 74),
            (true, _) => Color.FromRgb(78, 57, 116),
            (false, 1) => Color.FromRgb(208, 232, 255),
            (false, 2) => Color.FromRgb(255, 219, 235),
            (false, 3) => Color.FromRgb(255, 233, 209),
            _ => Color.FromRgb(228, 209, 255)
        };
        var gold = new SolidColorBrush(Night ? Color.FromRgb(244, 209, 151) : Color.FromRgb(188, 138, 72));
        var rim = new Pen(new SolidColorBrush(DesktopPalette.WithAlpha(gold.Color, 153)), 1);
        double radius = Math.Min(h * .35, 20);
        dc.PushClip(new RectangleGeometry(bounds, radius, radius));
        dc.DrawRectangle(new LinearGradientBrush(baseTone, accent, 4), null, bounds);
        if (MoonArt.Get("scene" + n) is { } landscape)
        {
            double sw = Math.Max(panel ? w : w * .61, h * landscape.Width / landscape.Height);
            double sh = sw * landscape.Height / landscape.Width;
            dc.PushOpacity(panel ? .32 : Night ? .45 : .61);
            dc.DrawImage(landscape, new Rect(w - sw, (h - sh) * .48, sw, sh));
            dc.Pop();
            if (!panel)
            {
                var veil = new LinearGradientBrush(baseTone, DesktopPalette.WithAlpha(baseTone, 0), 0);
                veil.GradientStops[0].Offset = .41;
                veil.GradientStops[1].Offset = .84;
                dc.DrawRectangle(veil, null, bounds);
            }
        }
        double size = Math.Min(h * .98, w * (panel ? .96 : .32));
        double cx = panel ? w * .5 : w - Math.Max(size * .72, w * .13);
        var center = new Point(cx, h * .5);
        if (panel || w > 292)
        {
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(48, 255, 235, 213)), rim, center, size * .43, size * .43);
            dc.DrawEllipse(null, rim, center, size * .48, size * .48);
            if (MoonArt.Get(Portrait) is { } image)
            {
                double scale = size / Math.Max(image.Width, image.Height);
                double iw = image.Width * scale, ih = image.Height * scale;
                dc.DrawImage(image, new Rect(cx - iw * .5, (h - ih) * .5, iw, ih));
            }
            for (int i = 0; i < 7; i++)
            {
                double x = panel ? w * (.09 + (i % 2) * .82) : w * (.48 + i * .082);
                double y = h * (.13 + (i * 7 + n) % 10 * .081);
                double r = i % 3 == 0 ? 4.4 : 2.3;
                dc.DrawEllipse(gold, null, new Point(x,y), r * .22, r);
                dc.DrawEllipse(gold, null, new Point(x,y), r * .75, r * .17);
            }
        }
        dc.Pop();
        dc.DrawRoundedRectangle(null, rim, new Rect(.5, .5, w - 1, h - 1), radius, radius);
    }
}

// Adorners use the nearest scroll content layer, preserving the existing child,
// Background opacity binding, keyboard focus and hit testing of each card.
public sealed class MoonFrame : Adorner
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(MoonFrame), new PropertyMetadata(false, Changed));
    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    private static readonly DependencyProperty InstanceProperty = DependencyProperty.RegisterAttached(
        "Instance", typeof(MoonFrame), typeof(MoonFrame));
    private static readonly DependencyProperty GoldProperty = DependencyProperty.Register(
        "Gold", typeof(Brush), typeof(MoonFrame), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly AdornerLayer _layer;
    private MoonFrame(FrameworkElement owner, AdornerLayer layer) : base(owner)
    {
        _layer = layer;
        IsHitTestVisible = false;
        SetResourceReference(GoldProperty, "MoonGold");
    }

    private static void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement owner) return;
        if ((bool)e.NewValue)
        {
            owner.Loaded += Show;
            owner.Unloaded += Hide;
            owner.IsVisibleChanged += VisibilityChanged;
            Attach(owner);
        }
        else
        {
            owner.Loaded -= Show;
            owner.Unloaded -= Hide;
            owner.IsVisibleChanged -= VisibilityChanged;
            Detach(owner);
        }
    }
    private static void Show(object sender, RoutedEventArgs e) => Attach((FrameworkElement)sender);
    private static void Hide(object sender, RoutedEventArgs e) => Detach((FrameworkElement)sender);
    private static void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue) Attach((FrameworkElement)sender);
        else Detach((FrameworkElement)sender);
    }

    private static void Attach(FrameworkElement owner)
    {
        if (!owner.IsLoaded || !owner.IsVisible || owner.GetValue(InstanceProperty) != null) return;
        for (DependencyObject? node = owner; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is Views.OverviewPage or Views.ConsolePage) return;
        if (AdornerLayer.GetAdornerLayer(owner) is not { } layer) return;
        var frame = new MoonFrame(owner, layer);
        owner.SetValue(InstanceProperty, frame);
        layer.Add(frame);
    }

    private static void Detach(FrameworkElement owner)
    {
        if (owner.GetValue(InstanceProperty) is not MoonFrame frame) return;
        frame._layer.Remove(frame);
        owner.ClearValue(InstanceProperty);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 145 || h < 66 || GetValue(GoldProperty) is not Brush gold) return;
        var pen = new Pen(gold, .9);
        dc.PushOpacity(.78);
        for (int corner = 0; corner < 4; corner++)
        {
            bool right = (corner & 1) != 0, bottom = (corner & 2) != 0;
            dc.PushTransform(new MatrixTransform(right ? -1 : 1, 0, 0, bottom ? -1 : 1, right ? w : 0, bottom ? h : 0));
            dc.DrawLine(pen, new Point(5, 21), new Point(5, 29));
            dc.DrawLine(pen, new Point(21, 5), new Point(39, 5));
            dc.DrawGeometry(null, pen, Branch);
            dc.DrawGeometry(gold, null, Gem);
            dc.Pop();
        }
        if (w >= 300 && h > 100)
        {
            dc.DrawLine(pen, new Point(w / 2 - 31, h - 4), new Point(w / 2 + 31, h - 4));
            dc.DrawEllipse(gold, null, new Point(w / 2, h - 4), 2.5, 2.5);
        }
        dc.Pop();
    }

    private static readonly Geometry Branch = Shape("M5,21 Q5,5 21,5 M6,23 Q14,19 14,12 Q10,11 12,15 Q17,16 23,6");
    private static readonly Geometry Gem = Shape("M10,5 Q10,9 14,10 Q10,11 10,15 Q9,11 6,10 Q9,9 10,5Z");
    private static Geometry Shape(string path)
    {
        var shape = Geometry.Parse(path);
        shape.Freeze();
        return shape;
    }
}
