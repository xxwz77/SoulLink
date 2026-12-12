using System;
using System.Windows;
using System.Windows.Media;
using static System.Math;

namespace SoulLink.Theme;

// Positions are in artwork coordinates, so highlights follow the same crop at any window ratio.
internal static class IllustrationMotion
{
    private static readonly Brush Pearl = Halo(255, 250, 228);
    private static readonly Brush Amber = Halo(255, 194, 83);
    private static readonly Brush Aqua = Halo(89, 219, 255);
    private static readonly Brush Rose = Halo(255, 136, 204);
    private static readonly Brush Lilac = Halo(183, 148, 255);
    private static readonly Pen Drop = Stroke(154, 220, 255, 1.2);
    private static readonly Pen Glint = Stroke(255, 249, 224, 1.65);
    private static readonly Pen Ion = Stroke(170, 245, 255, 2);
    private static readonly Geometry Petal = BuildPetal();

    private static Geometry BuildPetal()
    {
        var g = Geometry.Parse("M-10,2 Q-6,-8 1,-5 L2,-2 Q11,-5 9,0 Q6,6 -10,2Z");
        g.Freeze();
        return g;
    }

    private static Brush Halo(byte r, byte g, byte b)
    {
        var brush = new RadialGradientBrush(Color.FromRgb(r,g,b), Color.FromArgb(0,r,g,b));
        brush.GradientStops.Insert(1, new GradientStop(Color.FromArgb(93,r,g,b),.42));
        brush.Freeze();
        return brush;
    }

    private static Pen Stroke(byte r, byte g, byte b, double width)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(r,g,b)), width);
        pen.Freeze();
        return pen;
    }

    private static double Phase(double t) => t - Floor(t);
    private static double Wave(double t) => .5 + .5 * Sin(t);

    private static void Light(DrawingContext dc, Brush brush, double x, double y, double rx, double ry, double alpha)
    {
        dc.PushOpacity(alpha);
        dc.DrawEllipse(brush, null, new Point(x,y), rx, ry);
        dc.Pop();
    }

    private static void Star(DrawingContext dc, double x, double y, double a)
    {
        var r = 1.2 + a * 5;
        dc.PushOpacity(a);
        dc.DrawEllipse(Pearl, null, new Point(x,y), 2*r, 2*r);
        dc.DrawLine(Glint, new(x-r,y), new(x+r,y));
        dc.DrawLine(Glint, new(x,y-r*1.45), new(x,y+r*1.45));
        dc.Pop();
    }

    internal static void Draw(DrawingContext dc, string id, Rect frame, double t, bool full)
    {
        var crop = new MatrixTransform(frame.Width / 1672, 0, 0, frame.Height / 941, frame.X, frame.Y);
        crop.Freeze();
        dc.PushTransform(crop);
        int count = full ? 24 : 9;
        switch (id)
        {
            case "sea":
                Light(dc, Amber, 1068, 218, 176, 150, .14+.14*Wave(t*.68));
                if (full) Light(dc, Pearl, 741+210*Sin(t*.24), 392, 577, 60, .55);
                for (int i=0; i<count; i++)
                {
                    double p = Wave(t*1.6+i*9.2);
                    double y = 488+Phase(i*.618)*437;
                    if (y is > 508 and < 631) continue;
                    Light(dc, Pearl, 1060+105*Sin(i*8.5)+18*Sin(.7*t+i), y, 15+p*56, 1.4+p*2, p*.85);
                }
                break;
            case "D8":
                Light(dc, Amber, 1110, 500, 148, 164, .26+.25*Wave(t*1.53));
                for (int i=0; i<count; i++)
                {
                    double x = 110+1460*Phase(i*.618)+51*Cos(t*.44+i);
                    double y = 325+508*Phase(i*.371)+39*Sin(t*.72+i*8);
                    double p = Wave(t*(.9+i%4*.2)+5*i);
                    Light(dc, Amber, x,y, 8+13*p,8+13*p, .68*p);
                    Light(dc, Pearl, x,y, 5,5, p);
                }
                break;
            case "berry":
                Light(dc, Pearl, 711+270*Sin(.36*t), 230, 320, 512, .26);
                for (int i=0; i<(full ? 11 : 4); i++)
                {
                    double p = Phase(t*(.043+.008*(i%4))+i*.617);
                    double x = 120+Phase(i*.394)*1420+56*Sin(p*12+i);
                    if (x is > 760 and < 1350) continue;
                    dc.PushOpacity(.66*Sin(PI*p));
                    var matrix = Matrix.Identity;
                    matrix.Rotate(340*p+i*125);
                    matrix.Translate(x, 960*p);
                    var drift = new MatrixTransform(matrix);
                    drift.Freeze();
                    dc.PushTransform(drift);
                    dc.DrawGeometry(Brushes.LightCoral, null, Petal);
                    dc.Pop();
                    dc.Pop();
                }
                if (full) Star(dc, 1280, 246, Wave(t*1.15));
                break;
            case "D2":
                Light(dc, Amber, 1466, 411, 215, 202, .21+.29*Wave(t*.96));
                if (full) Light(dc, Amber, 1214, 575, 308, 168, .13*Wave(t*.96));
                foreach (var s in NightStars) Star(dc,s.X,s.Y,Wave(t*1.7+s.X));
                break;
            case "L3":
                Light(dc, Aqua, 1334, 466, 171, 49, .37+.34*Wave(t*2.5));
                Light(dc, Aqua, 953, 629, 97, 31, .41+.28*Wave(t*2.5));
                for (int i=0; i<(full ? 10 : 4); i++)
                {
                    double p = Phase(t*.43+i*.392), x = 435+1350*p;
                    double y = 1021-399*p-102*p*p+i*9;
                    dc.PushOpacity(.72*Sin(PI*p));
                    dc.DrawLine(Ion,new(x,y),new(x+107,y-32-16*p));
                    dc.Pop();
                }
                break;
            case "D6":
                Light(dc, Aqua, 1280, 645, 135, 326, .26*Wave(t*1.3));
                if (full) Light(dc, Rose, 1040, 694, 105, 235, .35*Wave(t*1.4));
                for (int i=0; i<count*3; i++)
                {
                    double p=Phase(i*.3367+t*(.32+i%5*.051));
                    double x=1680*Phase(i*.618)-50*p, y=p*970;
                    dc.PushOpacity((.18+.08*(i%3))*Sin(PI*p));
                    dc.DrawLine(Drop,new(x,y),new(x+1.2,y-16-i%14));
                    dc.Pop();
                }
                if (full) for (int i=0; i<9; i++)
                {
                    double p=Phase(t*.7+i*.37);
                    dc.PushOpacity(.44*(1-p));
                    dc.DrawEllipse(null, Drop, new(305+1294*Phase(i*.618), 760+160*Phase(i*.427)), 33*p, 6*p);
                    dc.Pop();
                }
                break;
            case "L5":
                for (int i=0; i<(full ? 3 : 1); i++)
                {
                    double p = Wave(t*.51+i*1.36);
                    Light(dc, i switch { 0 => Pearl, 1 => Lilac, _ => Rose }, 657+749*p, 485-189*Sin(PI*p), 118, 222, .43);
                }
                if (full) Star(dc, 1057, 412, Wave(t*1.36));
                break;
            case "space":
                for (int i=0; i<count; i++)
                {
                    double x=1672*Phase(i*.618), y=941*Phase(i*.721);
                    if ((x-1122)*(x-1122)+(y-464)*(y-464)>125000)
                        Star(dc,x,y,.73*Wave(t*(.67+.24*(i%3))+i));
                }
                Light(dc,Aqua,1076,139,171,54,.33*Wave(t*.89));
                if (full)
                {
                    double p=Phase(t*.096);
                    Light(dc,Amber,393+1120*p,868-565*p,55,22,.82*Sin(PI*p));
                }
                break;
        }
        dc.Pop();
    }

    private static readonly Point[] NightStars = [new(907,68), new(1167,111), new(1305,80),
        new(936,300), new(1281,242), new(1074,65), new(1389,139)];
}
