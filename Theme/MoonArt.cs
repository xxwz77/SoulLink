using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SoulLink.Theme;

internal static class MoonArt
{
    private static readonly string[] Artwork =
    [
        "moon", "scene0", "knot", "luna", "sleep", "crescent", "compass", "calendar",
        "book", "home", "win", "peek", "mora0", "mora1", "mora2", "mora3",
        "mora4", "mora5", "mora6", "mora7", "pendant", "girl0", "girl1", "girl2", "girl3"
    ];

    // Only the thumbnail outlives a change of theme. The resource keys are cleared
    // together so controls cached in hidden pages do not retain full-size bitmaps.
    private static BitmapImage? _thumbnail;
    private static readonly Dictionary<string, BitmapImage> Active = new(StringComparer.Ordinal);
    internal static bool Decorated { get; private set; }

    internal static ImageSource? Get(string name)
    {
        if (Active.TryGetValue(name, out var image)) return image;
        if (Decode(name) is not { } decoded) return null;
        if (Services.ThemeManager.Palette.IsMoon) Active[name] = decoded;
        return decoded;
    }

    private static BitmapImage? Decode(string name, int width = 0)
    {
        try
        {
            var uri = new Uri($"/SoulLink;component/Assets/Moon/{name}.png", UriKind.Relative);
            using var stream = Application.GetResourceStream(uri)?.Stream;
            if (stream == null) return null;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = stream;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = width;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (System.IO.IOException) { return null; }
    }

    internal static void DrawPreview(DrawingContext dc, DesktopPalette palette, Rect bounds)
    {
        var halo = new RadialGradientBrush(DesktopPalette.Mix(palette.Base, palette.Accent, .34), palette.Base);
        halo.Freeze();
        dc.DrawRectangle(halo, null, bounds);
        if ((_thumbnail ??= Decode("moon", 256)) is not { } image) return;
        double scale = Math.Min(bounds.Width / image.Width, bounds.Height / image.Height);
        double w = image.Width * scale, h = image.Height * scale;
        dc.DrawImage(image, new Rect((bounds.Width - w) / 2, (bounds.Height - h) / 2, w, h));
    }

    internal static void Apply(ResourceDictionary styles, DesktopPalette palette, bool cards)
    {
        bool moon = palette.IsMoon, night = palette.Dark;
        Decorated = moon && cards;
        static SolidColorBrush Ink(uint rgb, byte alpha = 255)
        {
            var brush = new SolidColorBrush(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            brush.Freeze();
            return brush;
        }
        static LinearGradientBrush Wash(uint start, uint middle, uint end, double angle)
        {
            var brush = new LinearGradientBrush(Ink(start).Color, Ink(end).Color, angle);
            brush.GradientStops.Insert(1, new(Ink(middle).Color, .61));
            brush.Freeze();
            return brush;
        }

        styles["MoonCardNight"] = night;
        styles["MoonSectionBand"] = styles["V8HeaderBrush"];
        styles["MoonFrameEnabled"] = Decorated;
        styles["MoonEmptyPadding"] = new Thickness(0, Decorated ? 2 : 40, 0, 0);
        styles["MoonNoticeAlignment"] = Decorated ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        styles["MoonPlainVisible"] = Decorated ? Visibility.Collapsed : Visibility.Visible;
        styles["MoonHeaderRadius"] = Decorated ? new CornerRadius(20, 20, 0, 0) : new CornerRadius(0);
        styles["MoonAsideWidth"] = new GridLength(Decorated ? .31 : 0, GridUnitType.Star);
        styles["MoonHeaderInset"] = Decorated ? new Thickness(17, 0, 0, 0) : new Thickness(0);
        styles["MoonGold"] = Ink(night ? 0xefcb8cu : 0xc19962u);
        styles["MoonBlush"] = Ink(night ? 0xfeb3ceu : 0xd7739bu);
        styles["MoonVisible"] = moon ? Visibility.Visible : Visibility.Collapsed;
        styles["MoonHidden"] = moon ? Visibility.Collapsed : Visibility.Visible;
        styles["MoonCardsVisible"] = Decorated ? Visibility.Visible : Visibility.Collapsed;
        styles["ShellThemeLabel"] = moon ? "月栖" : "主题";
        styles["RailRadius"] = moon ? new CornerRadius(14) : new CornerRadius(16, 6, 16, 6);
        styles["RailInnerRadius"] = moon ? new CornerRadius(11) : new CornerRadius(13, 4, 13, 4);
        styles["RailSelectedIcon"] = styles[moon ? "V8Accent" : "WindowBackground"];
        styles["RailSelectionEdge"] = styles[moon ? "MoonGold" : "V8Accent"];
        styles["RailBadge"] = styles["V8Badge"];
        styles["RailBadgeSize"] = moon ? 31d : 19d;
        if (!moon)
        {
            if (Active.Count == 0) return;
            foreach (string name in Artwork) styles.Remove("MoonArt." + name);
            Active.Clear();
            return;
        }

        foreach (string name in Artwork)
            if (Get(name) is { } art) styles["MoonArt." + name] = art;
        styles["V8SidebarBrush"] = night ? Wash(0x1c1b32, 0x1c1b32, 0x29213e, 90)
            : Wash(0xfcfbff, 0xfcfbff, 0xf0e7fe, 90);
        styles["V8TitleBrush"] = Ink(night ? 0x1c1b31u : 0xfffcffu);
        styles["V8HeaderBrush"] = Ink(night ? 0x302a49u : 0xf8f6fdu, 212);
        styles["V8Hairline"] = styles["StrokeSoft"] = Ink(night ? 0x3b3554u : 0xe9e3f3u);
        styles["V8PagePattern"] = night ? Wash(0x141325, 0x251e40, 0x191426, 34)
            : Wash(0xf6f3ff, 0xeee6ff, 0xf9eff8, 34);
        styles["GlassControlFill"] = Ink(night ? 0x3b2f56u : 0xf2edfeu);
        styles["DesktopMenuSelection"] = night ? Wash(0x48336d, 0x4b386a, 0x623f67, 16)
            : Wash(0xebdefe, 0xf1e6ff, 0xffecf5, 16);
        if (!cards) return;
        styles["DesktopCardRadius"] = new CornerRadius(21);
        styles["GlassControlRadius"] = new CornerRadius(14);
        styles["DesktopGlassEdge"] = night ? Ink(0xedce98, 107) : Ink(0xcaa06c, 136);
        styles["DesktopPanel"] = styles["OverviewAccountsCard"] = styles["OverviewActionsCard"] =
            styles["OverviewLogCard"] = styles["OverviewAutomationCard"] =
                night ? Wash(0x292643, 0x23223b, 0x26213c, 32) : Wash(0xffffff, 0xfffdff, 0xf8f6fd, 32);
        styles["MoonSectionBand"] = night ? Wash(0x302845, 0x392d51, 0x483457, 8)
            : Wash(0xf8f4ff, 0xeee5ff, 0xffedf6, 8);
        if (Get("luna") is { } badge) styles["RailBadge"] = badge;
        if (Get("girl1") is { } welcome) styles["V8Corner"] = welcome;
        if (Get("sleep") is { } sleeper) styles["V8RailArt"] = sleeper;
        if (Get("crescent") is { } corner)
        {
            styles["ThemeCorner"] = corner;
            styles["ThemeCornerVisibility"] = Visibility.Visible;
        }
    }

    // One existing TickHub subscription controls the whole shell. The larger
    // images only move briefly during interaction and never re-render at idle.
    internal static bool MotionActive { get; private set; }
    private static readonly HashSet<Image> Floating = [];
    internal static void Float(Image image)
    {
        var offset = new TranslateTransform();
        image.RenderTransform = offset;
        void Sync()
        {
            if (image.IsLoaded && image.IsVisible) Floating.Add(image);
            else { Floating.Remove(image); offset.Y = 0; }
        }
        image.IsVisibleChanged += (_, _) => Sync();
        image.Loaded += (_, _) => Sync();
        image.Unloaded += (_, _) => { Floating.Remove(image); offset.Y = 0; };
        Sync();
    }

    internal static void Advance(double seconds, FrameworkElement? spark, bool idle)
    {
        MotionActive = true;
        if (spark is { IsVisible: true }) spark.Opacity = .60 + .38 * Math.Sin(seconds * 2.3);
        if (!idle) MoveIllustrations(seconds);
    }

    private static void MoveIllustrations(double seconds)
    {
        foreach (var image in Floating)
            if (image.Source != null && image.RenderTransform is TranslateTransform { IsFrozen: false } shift)
                shift.Y = -Math.Min(1.5, image.ActualHeight * .012) * (1 - Math.Cos(seconds * 1.8));
    }

    internal static void ResetMotion(FrameworkElement? spark)
    {
        MotionActive = false;
        if (spark != null) spark.Opacity = .75;
        MoveIllustrations(0);
    }
}
