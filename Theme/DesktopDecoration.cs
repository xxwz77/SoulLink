using System.Windows;
using System.Windows.Media;

namespace SoulLink.Theme;

internal static class DesktopDecoration
{
    // Keep the shell, cards and controls independent. The four values are clockwise from top left.
    private static (CornerRadius Cards, CornerRadius Menu, CornerRadius Controls) Shape(string id)
    {
        static CornerRadius Pair(double a, double b) => new(a, b, a, b);
        return id switch
        {
            "sweet" => (new(20), Pair(17, 7), new(15)),
            "cute" => (new(24), new(22), new(18)),
            "fairy" => (Pair(22, 8), Pair(14, 4), Pair(16, 5)),
            "tech" => (new(2), new(2), new(2)),
            "orbit" => (new(4, 18, 4, 4), new(3, 10, 3, 3), new(4, 13, 4, 4)),
            "speed" => (Pair(4, 21), Pair(3, 14), Pair(3, 16)),
            "anime" => (Pair(8, 22), Pair(7, 18), Pair(6, 17)),
            "ocean" => (Pair(31, 11), Pair(20, 7), Pair(22, 8)),
            "calm" => (Pair(5, 20), Pair(3, 18), Pair(3, 15)),
            "alpine" => (new(13, 13, 5, 5), new(10, 10, 4, 4), new(8, 8, 4, 4)),
            "sea" => (new(22, 22, 7, 19), new(15, 15, 5, 11), new(16, 16, 5, 13)),
            "D8" => (new(5, 23, 13, 5), new(4, 17, 9, 4), new(4, 15, 9, 4)),
            "berry" => (new(22, 22, 15, 15), new(18, 18, 10, 10), new(16, 16, 11, 11)),
            "D2" => (new(21, 21, 9, 21), new(17, 17, 6, 17), new(15, 15, 6, 15)),
            "L3" => (new(12, 3, 3, 3), new(10, 2, 2, 2), new(9, 2, 2, 2)),
            "D6" => (Pair(2, 10), Pair(2, 9), Pair(2, 7)),
            "L5" => (new(20, 9, 20, 20), new(16, 6, 16, 16), new(14, 6, 14, 14)),
            "space" => (new(8, 26, 26, 8), new(5, 18, 18, 5), new(5, 14, 14, 5)),
            "L9" => (new(7), new(6), new(5)),
            "L10" => (new(13), new(11), new(9)),
            "L11" => (Pair(12, 7), Pair(10, 5), Pair(9, 5)),
            "D9" => (new(4), new(4), new(3)),
            "D10" => (new(9, 9, 4, 4), new(7, 7, 3, 3), new(6, 6, 3, 3)),
            "D11" => (Pair(4, 12), Pair(3, 9), Pair(3, 8)),
            "P1" => (new(26, 9, 26, 9), Pair(15, 6), Pair(14, 5)),
            "P2" => (new(24, 24, 14, 24), new(25), new(19)),
            "P3" => (Pair(13, 3), Pair(3, 11), Pair(9, 2)),
            "P4" => (new(5), new(4), new(4)),
            "P5" => (Pair(22, 7), new(5, 20, 20, 5), Pair(6, 14)),
            "P6" => (new(17, 5, 5, 17), new(13, 4, 4, 13), new(12, 4, 4, 12)),
            "P7" => (new(6, 6, 16, 16), new(3, 3, 13, 13), new(4, 4, 11, 11)),
            "P8" => (Pair(16, 4), Pair(13, 3), Pair(11, 3)),
            _ => (new(9), new(9), new(7))
        };
    }

    private static Brush Edge(DesktopPalette palette)
    {
        Color accent = DesktopPalette.Mix(palette.Accent, palette.Motif, .28);
        Color EdgeColor(Color c, byte a) => DesktopPalette.WithAlpha(c, a);
        if (palette.IsPlain)
            return new SolidColorBrush(EdgeColor(accent, 76));
        bool angular = palette.Id is "tech" or "speed" or "orbit" or "L3" or "D6" or "P3";
        bool gold = palette.Id is "fairy" or "P4" or "P6" or "P7" or "P8";
        var edge = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = angular ? new Point(1, .32) : new Point(.82, 1)
        };
        var trim = gold ? Color.FromRgb(224, 169, 99) :
            palette.Id == "cute" ? DesktopPalette.Mix(palette.Accent, palette.Surface, .33) : palette.Motif;
        edge.GradientStops.Add(new(EdgeColor(trim, 165), 0));
        edge.GradientStops.Add(new(EdgeColor(accent, palette.Dark ? (byte)108 : (byte)84), angular ? .22 : .46));
        edge.GradientStops.Add(new(EdgeColor(trim, angular ? (byte)184 : (byte)136), 1));
        edge.Freeze();
        return edge;
    }

    // Normalized 16 DIP tile. The clear frame keeps the mark centred, even for asymmetric motifs.
    private static ImageSource DividerMark(DesktopPalette palette)
    {
        var color = palette.Id == "cute" ? palette.Accent : DesktopPalette.Mix(palette.Accent, palette.Motif, .52);
        string path = palette.Id switch
        {
            "fairy" or "L5" => "M8,1 L15,8 8,15 1,8Z",
            "P1" or "P4" => "M8,4 C5,-2 0,4 4,7 C-1,8 2,15 6,12 C7,17 13,15 12,11 C17,11 16,5 12,6 C15,0 9,0 8,4Z",
            "P2" or "sweet" or "berry" => "M8,14 C-6,5 5,-2 8,5 C11,-2 22,5 8,14Z",
            "cute" or "D2" => "M4,13 C0,13 0,7 4,7 C4,1 12,1 12,7 C16,7 16,13 12,13Z",
            "orbit" or "tech" or "L3" or "D6" => "M5,2 H11 L15,8 11,14 H5 L1,8Z",
            "calm" or "D8" or "sea" => "M3,13 Q1,4 13,3 Q13,14 3,13Z",
            "speed" or "anime" or "P3" => "M7,2 H13 L9,14 H3Z",
            "ocean" or "space" or "P5" => "M8,2 A6,6 0 1 0 8,14 A6,6 0 1 0 8,2Z",
            "P6" or "P7" or "P8" => "M2,5 L6,7 8,2 10,7 14,5 12,13 H4Z",
            _ => "M8,1 Q9,7 15,8 Q9,9 8,15 Q7,9 1,8 Q7,7 8,1Z"
        };
        var outline = palette.Id == "fairy" ? palette.Motif : color;
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 16, 16));
            dc.DrawGeometry(new SolidColorBrush(palette.Surface), new Pen(new SolidColorBrush(outline), 1)
                { LineJoin = PenLineJoin.Round }, Geometry.Parse(path));
            if (palette.Id is "fairy" or "L5")
                dc.DrawGeometry(new SolidColorBrush(DesktopPalette.WithAlpha(palette.Accent, 62)), null,
                    Geometry.Parse("M8,4.5 L11.5,8 8,11.5 4.5,8Z"));
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    // Keep the previous P1 artwork slot. The new sprig is narrower and must not shift adjacent tabs.
    private static ImageSource CornerSlot(DesktopPalette palette)
    {
        var art = palette.CornerArt!;
        if (palette.Id != "P1") return art;
        const double width = 230, height = 56;
        double w = height * art.Width / art.Height;
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
            dc.DrawImage(art, new Rect((width - w) / 2, 0, w, height));
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    internal static void Apply(ResourceDictionary styles, DesktopPalette palette, bool compact, bool plainControls = false)
    {
        bool decorated = !plainControls && palette.CornerArt != null;
        string trim = decorated ? palette.Trim! : "";
        var shape = Shape(plainControls ? "" : palette.Id);
        styles["DesktopCardRadius"] = shape.Cards;
        styles["GlassControlRadius"] = shape.Controls;
        styles["DesktopMenuRadius"] = shape.Menu;
        if (!plainControls) styles["DesktopGlassEdge"] = Edge(palette);
        styles["DesktopMenuEdge"] = plainControls ? Brushes.Transparent : styles["DesktopGlassEdge"];
        styles["DesktopMenuSelection"] = plainControls ? styles["DesktopSelection"] :
            new LinearGradientBrush(DesktopPalette.WithAlpha(palette.Accent, palette.Dark ? (byte)58 : (byte)32),
                DesktopPalette.WithAlpha(palette.Motif, palette.Dark ? (byte)37 : (byte)29), 20);
        styles["DesktopMenuHeight"] = compact ? 32d : 37d;
        styles["AccountLineHeight"] = compact ? 30d : 36d;
        styles["PageCardPadding"] = compact ? new Thickness(10, 6, 10, 6) : new Thickness(13, 10, 13, 10);

        // Only the current theme retains its artwork. OnLoad decoding closes each resource stream.
        var empty = new DrawingImage();
        empty.Freeze();
        bool ornament = !plainControls && !palette.IsPlain;
        bool wave = ornament && palette.Id is ("P1" or "sweet" or "cute" or "berry" or "D2" or "P2");
        styles["MetricDivider"] = ornament ? DividerMark(palette) : empty;
        styles["MetricWave"] = wave ? new SolidColorBrush(DesktopPalette.WithAlpha(
            DesktopPalette.Mix(palette.Accent, palette.Motif, .55), palette.Dark ? (byte)132 : (byte)112)) : Brushes.Transparent;
        bool portrait = decorated && palette.IsPortrait;
        styles["ThemeCorner"] = decorated ? CornerSlot(palette) : empty;
        styles["ThemeBadge"] = portrait ? (ImageSource?)DesktopThemeArt.Still(trim + "-badge") ?? empty : empty;
        styles["ThemeFooter"] = portrait ? styles["ThemeBadge"] :
            decorated ? (ImageSource?)DesktopThemeArt.Still(trim + "-foot") ?? empty : empty;
        styles["ThemeBadgeVisibility"] = portrait ? Visibility.Visible : Visibility.Collapsed;
        styles["ThemeCornerVisibility"] = decorated ? Visibility.Visible : Visibility.Collapsed;
        if (ornament && palette.Trim != null)
        {
            styles["ThemeBadge"] = (ImageSource?)DesktopThemeArt.Still(trim + "-badge") ?? empty;
            styles["ThemeBadgeVisibility"] = Visibility.Visible;
        }
        styles["V8Badge"] = styles["ThemeBadge"];
        styles["V8RailArt"] = styles["ThemeFooter"];
        styles["V8Corner"] = styles["V8Sprig"] = decorated
            ? (ImageSource?)DesktopThemeArt.Still(trim + "-corner") ?? empty : empty;
        styles["V8Accent"] = new SolidColorBrush(palette.Id == "P1" && ornament
            ? Color.FromRgb(255, 172, 205) : palette.Accent);
        var edge = new SolidColorBrush(DesktopPalette.WithAlpha(palette.Accent, palette.Dark ? (byte)70 : (byte)53));
        styles["V8Hairline"] = edge;
        styles["V8TitleBrush"] = new SolidColorBrush(palette.Surface);
        styles["V8HeaderBrush"] = new SolidColorBrush(DesktopPalette.WithAlpha(palette.Motif, palette.Dark ? (byte)36 : (byte)25));
        styles["V8SidebarBrush"] = new SolidColorBrush(DesktopPalette.WithAlpha(palette.Surface, 241));
        styles["V8PagePattern"] = Brushes.Transparent;
        if (ornament && palette.Id == "sweet")
        {
            styles["V8SidebarBrush"] = CheckPattern(0xfff9f6, 10);
            styles["V8HeaderBrush"] = CheckPattern(0xfff6f5, 18);
            styles["V8PagePattern"] = CheckPattern(0xfff3f2, 10);
            styles["V8TitleBrush"] = styles["PopupBackground"] = new SolidColorBrush(Color.FromRgb(255,249,246));
            styles["DesktopGlassEdge"] = new SolidColorBrush(Color.FromRgb(255,188,191));
            styles["DesktopCardRadius"] = new CornerRadius(19);
            styles["GlassControlRadius"] = new CornerRadius(16);
            styles["DesktopSelection"] = new SolidColorBrush(Color.FromRgb(255,228,233));
            styles["DesktopPanel"] = styles["OverviewAccountsCard"] = styles["OverviewLogCard"] =
                new LinearGradientBrush(Color.FromRgb(255,255,254), Color.FromRgb(255,240,242), 48);
        }
        else if (ornament && palette.Id == "P1")
        {
            styles["V8SidebarBrush"] = NightPattern(Color.FromRgb(34, 24, 47));
            styles["V8HeaderBrush"] = NightPattern(Color.FromArgb(96, 92, 48, 77));
            styles["V8TitleBrush"] = new SolidColorBrush(Color.FromRgb(34, 25, 47));
        }
        if (palette.IsDefault && !palette.IsPlain)
        {
            var paper = new SolidColorBrush(palette.MaterialStart);
            styles["DesktopPanel"] = styles["OverviewAccountsCard"] = styles["OverviewLogCard"] =
                styles["V8HeaderBrush"] = styles["V8TitleBrush"] = paper;
            styles["DesktopGlassEdge"] = new SolidColorBrush(DesktopPalette.WithAlpha(palette.Accent, 28));
            styles["DesktopCardRadius"] = new CornerRadius(12);
            styles["GlassControlRadius"] = new CornerRadius(8);
            styles["V8SidebarBrush"] = new SolidColorBrush(palette.Dark ? Color.FromRgb(16,33,54) : Color.FromRgb(249,252,254));
        }
        styles["V8HeroArt"] = palette.IsBanner && !palette.IsPlain
            ? (ImageSource?)DesktopThemeArt.Still(palette.Id) ?? empty : empty;
        styles["ThemeBanner"] = palette.IsBanner && !palette.IsPlain
            ? (ImageSource?)DesktopThemeArt.Still(palette.Id) ?? empty : empty;
    }

    private static Brush CheckPattern(int rgb, byte strength)
    {
        var color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var band = new SolidColorBrush(Color.FromArgb(strength, 247, 121, 149));
            dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(0,0,14,14));
            dc.DrawRectangle(band, null, new Rect(0,0,7,14));
            dc.DrawRectangle(band, null, new Rect(0,0,14,7));
        }
        var tile = new DrawingBrush(group) { ViewportUnits = BrushMappingMode.Absolute,
            TileMode = TileMode.Tile, Viewport = new Rect(0,0,14,14) };
        tile.Freeze();
        return tile;
    }

    private static Brush NightPattern(Color color)
    {
        var group = new DrawingGroup();
        using(var dc = group.Open())
        {
            dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(0,0,20,20));
            var dot = new SolidColorBrush(Color.FromArgb(53,250,152,192));
            dc.DrawEllipse(dot, null, new Point(5,5), 1.2, 1.2);
            dc.DrawEllipse(dot, null, new Point(15,15), 1.2, 1.2);
        }
        var brush = new DrawingBrush(group) { ViewportUnits = BrushMappingMode.Absolute,
            TileMode = TileMode.Tile, Viewport = new Rect(0,0,20,20) };
        brush.Freeze();
        return brush;
    }
}
