using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoulLink.Controls;

public sealed class MiyousheBrandMark : Control
{
    private static readonly Geometry Head = Geometry.Parse("M 10.5,15 C 8.9,12 7.7,7 10.1,5.9 C 12.2,4.9 14,9.2 14.7,12.7 " +
        "C 15.6,12.5 16.4,12.5 17.3,12.7 C 18,9.2 19.8,4.9 21.9,5.9 C 24.3,7 23.1,12 21.5,15 " +
        "C 24,16.3 25.2,18.2 25.2,20.6 C 25.2,25 21,27 16,27 C 11,27 6.8,25 6.8,20.6 C 6.8,18.2 8,16.3 10.5,15 Z");
    private static readonly Geometry Nose = Geometry.Parse("M 15,22.2 Q 16,21.7 17,22.2 Q 16,24 15,22.2 Z");

    static MiyousheBrandMark()
    {
        Head.Freeze();
        Nose.Freeze();
        ForegroundProperty.OverrideMetadata(typeof(MiyousheBrandMark), new FrameworkPropertyMetadata(
            SystemColors.ControlTextBrush, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));
    }

    public MiyousheBrandMark()
    {
        IsHitTestVisible = false;
        Focusable = false;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var scale = Math.Min(ActualWidth, ActualHeight) / 25;
        var outline = new Pen(Foreground, 1.8)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        drawing.PushTransform(new MatrixTransform(scale, 0, 0, scale,
            ActualWidth / 2 - 16 * scale, ActualHeight / 2 - 16 * scale));
        drawing.DrawGeometry(null, outline, Head);
        drawing.DrawEllipse(Foreground, null, new Point(12.4, 20), 1, 1);
        drawing.DrawEllipse(Foreground, null, new Point(19.6, 20), 1, 1);
        drawing.DrawGeometry(Foreground, null, Nose);
        drawing.Pop();
    }
}
