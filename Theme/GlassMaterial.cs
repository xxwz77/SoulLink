using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace SoulLink.Theme;

// All relief and ornament strokes live behind the card contents, never on a text or input layer.
internal static class GlassMaterial
{
    private static readonly Dictionary<string, Geometry> Marks = new();
    private static Geometry Mark(string id)
    {
        if (Marks.TryGetValue(id, out var existing)) return existing;
        string path = id switch
        {
            "sea" => "M0,14 Q6,8 12,14 T24,14 M0,19 Q6,13 12,19 T24,19 M7,9 A5,5 0 0 1 17,9",
            "space" => "M5,12 A7,7 0 1 1 19,12 A7,7 0 1 1 5,12 M6,11 C-11,23 23,15 23,6 Q23,4 18,6",
            "berry" => "M12,7 C-2,-2 -1,18 12,22 C25,18 26,-2 12,7 M6,12 L7,13 M15,14 L16,15 M12,7 L9,1 M12,7 L17,2",
            "L1" => "M2,8 L22,8 22,21 2,21Z M2,8 L12,16 22,8 M9,8 C0,-2 11,-1 12,7 C16,-1 24,-1 15,8",
            "L2" => "M2,18 Q12,24 22,18 L19,6 Q12,3 5,6Z M5,8 Q8,13 12,9 T19,8 M12,5 L14,1",
            "L3" => "M12,0 V24 M2,6 L22,18 M2,18 L22,6 M8,3 L12,7 16,3 M8,21 L12,17 16,21",
            "L4" => "M2,6 Q12,3 22,6 L24,19 Q22,22 16,16 H8 Q2,22 0,19Z M4,11 H10 M7,8 V14 M15,11 H16 M19,9 H20",
            "L5" => "M2,14 A8,8 0 1 1 18,14 A8,8 0 1 1 2,14 M5,14 Q5,10 9,9 M16,4 A3,3 0 1 1 22,4 A3,3 0 1 1 16,4",
            "L6" => "M0,10 L24,2 15,22 11,13Z M11,13 L24,2",
            "L7" or "P4" => "M12,6 C6,-2 0,5 6,10 C-3,10 0,20 8,17 C5,25 18,25 16,17 C24,21 27,10 18,10 C24,5 17,-2 12,6Z M10,12 A2,2 0 1 1 14,12 A2,2 0 1 1 10,12",
            "L8" => "M1,12 L13,3 Q19,5 23,12 V21 H1Z M1,12 H23 M5,16 H8 M16,18 H18 M13,8 H15",
            "D1" => "M15,2 A10,10 0 1 0 22,16 A10,10 0 0 1 15,2Z M17,9 H23 M20,6 V12",
            "D2" => "M5,9 C-2,6 4,-2 9,5 Q12,4 15,5 C20,-2 26,6 19,9 C30,25 -6,25 5,9Z M7,13 L9,14 M17,13 L15,14 M11,16 H13",
            "D3" => "M2,22 V12 A10,10 0 0 1 22,12 V22 M6,22 V12 A6,6 0 0 1 18,12 V22 M10,22 V12 A2,2 0 0 1 14,12 V22",
            "D4" => "M2,16 L21,2 15,22 11,15Z M11,15 L21,2 M7,18 L3,22",
            "D5" => "M1,12 H5 L8,4 12,21 16,7 19,12 H23",
            "D6" => "M2,18 L12,2 M7,22 L18,4 M14,22 L23,8",
            "D7" => "M2,13 H22 V19 H2Z M6,13 L8,8 H16 L19,13 M12,8 V3 H17 M5,19 V22 M19,19 V22",
            "D8" => "M2,22 Q6,6 22,3 Q19,18 5,19 M2,22 L15,10",
            "sail" => "M12,1 V17 H3 Q10,9 12,1Z M15,6 V17 H22Z M1,19 H23 L19,23 H6Z",
            "umbrella" => "M2,13 A10,10 0 0 1 22,13 Q17,10 12,13 Q7,10 2,13 M12,1 V3 M12,13 V20 Q11,25 7,21",
            "P6" or "P8" => "M12,1 L15,9 23,9 16.5,14 19,22 12,17.2 5,22 7.5,14 1,9 9,9Z",
            "P7" => "M1,19 H23 M3,16 H21 M6,13 V16 M12,13 V16 M18,13 V16 M2,11 Q8,10 12,6 Q16,10 22,11 Z",
            "rose" => "M12,21 Q0,19 3,8 Q6,2 14,3 Q22,3 21,12 Q21,19 12,21Z M3,8 Q8,8 12,14 Q17,9 21,12 M7,6 Q13,1 18,8 Q14,6 12,11 Q8,7 7,6 M12,14 L12,21",
            "heart" => "M12,21 C-7,8 5,-3 12,7 C19,-3 31,8 12,21Z",
            "wing" => "M21,4 Q15,12 2,10 Q4,14 9,14 L5,15 Q7,18 13,17 L10,20 Q22,21 21,4Z",
            "bird" => "M1,2 Q10,6 12,13 Q13,4 23,3 Q20,12 15,13 L19,15 14,16 Q11,23 3,22 Q9,19 9,15 Q3,13 1,2Z",
            "crown" => "M2,6 L7,12 12,3 17,12 22,6 20,18 H4Z M5,21 H19 M11,14 L12,13 13,14 12,15Z",
            "swan" => "M21,14 Q14,21 10,15 C7,11 14,4 8,3 Q3,2 4,8 L1,9 M4,8 C10,4 5,11 5,15 Q5,24 18,20Z",
            "P1" => "M12,2 V4 M5,16 C8,11 4,5 12,5 C20,5 16,11 19,16 Q12,19 5,16 Z M10,19 Q12,23 14,19 M7,13 H17",
            "P2" => "M12,11 C-4,-4 -4,25 12,13 C28,25 28,-4 12,11Z M11,13 Q10,20 5,22 M13,13 Q14,20 19,22",
            "P3" => "M1,18 Q7,20 12,11 T23,4 M1,21 Q7,23 14,14 T23,7 M3,13 Q9,13 14,4",
            "P5" => "M9,17 V5 L21,2 V15 M9,17 A4,3 0 1 1 1,17 A4,3 0 1 1 9,17 M21,15 A4,3 0 1 1 13,15 A4,3 0 1 1 21,15",
            _ => "M12,2 Q12,12 22,12 Q12,12 12,22 Q12,12 2,12 Q12,12 12,2Z"
        };
        var shape = Geometry.Parse(path);
        shape.Freeze();
        return Marks[id] = shape;
    }

    internal static Geometry Outline(Rect rect, double radius, CornerRadius? corners)
    {
        if (corners is not { } c || c.TopLeft == c.TopRight && c.TopLeft == c.BottomLeft && c.TopLeft == c.BottomRight)
            return new RectangleGeometry(rect, radius, radius);
        double max = Math.Min(rect.Width, rect.Height) / 2;
        double tl = Math.Min(max, c.TopLeft), tr = Math.Min(max, c.TopRight);
        double bl = Math.Min(max, c.BottomLeft), br = Math.Min(max, c.BottomRight);
        var path = new StreamGeometry();
        using (var g = path.Open())
        {
            void Arc(double x, double y, double r) =>
                g.ArcTo(new Point(x, y), new Size(r, r), 0, false, SweepDirection.Clockwise, true, true);
            g.BeginFigure(new Point(rect.Left + tl, rect.Top), true, true);
            g.LineTo(new Point(rect.Right - tr, rect.Top), true, true);
            Arc(rect.Right, rect.Top + tr, tr);
            g.LineTo(new Point(rect.Right, rect.Bottom - br), true, true);
            Arc(rect.Right - br, rect.Bottom, br);
            g.LineTo(new Point(rect.Left + bl, rect.Bottom), true, true);
            Arc(rect.Left, rect.Bottom - bl, bl);
            g.LineTo(new Point(rect.Left, rect.Top + tl), true, true);
            Arc(rect.Left + tl, rect.Top, tl);
        }
        path.Freeze();
        return path;
    }

    internal static void Draw(DrawingContext dc, Rect rect, double radius, DesktopPalette palette, int index,
        CornerRadius? corners = null)
    {
        bool dark = palette.Dark;
        var edge = Outline(rect, radius, corners);
        var outer = rect;
        outer.Inflate(14, 15);
        dc.PushClip(new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(outer), edge));
        var shadow = dark ? Color.FromRgb(5,7,29) : Color.FromRgb(91,53,101);
        var shadowBounds = rect;
        shadowBounds.Offset(0, 3);
        var shadowEdge = Outline(shadowBounds, radius, corners);
        for (int i = 1; i <= 5; ++i)
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(DesktopPalette.WithAlpha(shadow,
                (byte)((dark ? 19 : 12) - i * 2))), i * 4), shadowEdge);
        dc.Pop();
        dc.PushClip(edge);
        Color Shine(byte a) => Color.FromArgb(a,255,255,255);
        var sheen = new LinearGradientBrush
        {
            StartPoint = new Point(0,0), EndPoint = new Point(1,1),
            GradientStops = {new(Shine((byte)(dark ? 19 : 84)),0),new(Shine(0),.32),
                             new(Shine(0),.73),new(Shine((byte)(dark ? 10 : 40)),1)}
        };
        dc.DrawRectangle(sheen, null, rect);
        var lip = new LinearGradientBrush(Shine((byte)(dark ? 135 : 242)), Shine(0), new Point(0,0), new Point(.22,.85));
        var rim = rect;
        rim.Inflate(-1.05,-1.05);
        dc.DrawGeometry(null, new Pen(lip, 1.65), Outline(rim, Math.Max(0, radius - 1), corners));
        if (palette.CornerArt is { } art && index >= 0 && rect.Width > 245 && rect.Height > 70)
        {
            double h = palette.IsPortrait ? 23 : 34;
            double w = h * art.Width / art.Height;
            dc.PushOpacity(.56);
            dc.DrawImage(art, new Rect(rect.Right - w - 15, rect.Bottom - h - 5, w, h));
            dc.Pop();
        }
        else if (palette.Trim == null && index >= 0 && rect.Width > 245 && rect.Height > 70)
        {
            // Keep the brightest part on the lower margin, away from numbers and toolbar targets.
            var accent = DesktopPalette.Mix(palette.Accent, palette.Motif, .27);
            var ink = new SolidColorBrush(DesktopPalette.WithAlpha(accent, (byte)(dark ? 108 : 80)));
            var line = new Pen(ink, 1.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            bool left = index % 3 == 2;
            double x = left ? rect.Left + 12 : rect.Right - 37;
            double y = rect.Bottom - 29;
            dc.PushTransform(new TranslateTransform(x,y));
            dc.PushTransform(new ScaleTransform(.86,.86));
            var symbol = (palette.Id, index % 3) switch
            {
                ("P1",2) => "P4", ("P2",0) => "D1", ("P2",1) => "heart",
                ("P3",0) => "L3", ("P3",1) => "sea", ("P4",0) => "crown", ("P4",1) => "D1", ("P4",2) => "rose",
                ("P5",0) => "swan", ("P5",2) => "wing", ("berry",1) => "heart", ("berry",2) => "P2",
                ("D2",1) => "D1", ("D2",2) => "spark", ("D8",1) => "D1",
                ("L3",0) => "D4", ("L3",1) => "L6", ("L3",2) => "D5",
                ("D6",1) => "D5", ("D6",2) => "umbrella",
                ("L5",0) => "P3", ("L5",1) or ("space",1) => "spark",
                ("sea",1) => "sail", ("sea",2) => "P3", _ => palette.Id
            };
            dc.DrawGeometry(null, line, Mark(symbol));
            dc.Pop();
            dc.Pop();
            var trail = new StreamGeometry();
            using (var path = trail.Open())
            {
                double start = left ? x + 25 : x - 5, dir = left ? 1 : -1;
                path.BeginFigure(new Point(start,y + 17),false,false);
                path.BezierTo(new(start+dir*36,y+3), new(start+dir*66,y+35), new(start+dir*134,y+14),true,false);
            }
            dc.PushOpacity(.54);
            dc.DrawGeometry(null, new Pen(ink,.9), trail);
            for (int i=0; i<4; i++)
                dc.DrawEllipse(ink,null,new Point(x+(left ? 36+i*13 : -16-i*13),y+9+(i%2)*6),1.5,1.5);
            dc.Pop();
        }
        dc.Pop();
    }
}
