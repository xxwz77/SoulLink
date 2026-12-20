using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatVision
{
    // Capture normalizes the whole window, but the HUD can snap to a different
    // pixel grid. Anchor the illuminated glyph to the actual T key, never to
    // orange scenery or a white patch at the nominal button position.
    internal enum TransformKey { Missing, Inactive, Active }

    internal static TransformKey ReadTransformKey(Mat frame)
    {
        if (frame.Empty() || frame.Type() != MatType.CV_8UC3 ||
            frame.Width < 960 || Math.Abs(frame.Width * 9 - frame.Height * 16) > 16) return TransformKey.Missing;
        var band = new Rect(1440, 934, 120, 132);
        if (frame.Width == 1920 && frame.Height == 1080)
        {
            using var hud = new Mat(frame, band);
            return ActiveTransformHud(hud);
        }
        int Scale(int value) => (int)Math.Round(value * frame.Width / 1920d);
        using var crop = new Mat(frame, new Rect(Scale(band.X), Scale(band.Y),
            Scale(band.Right) - Scale(band.X), Scale(band.Bottom) - Scale(band.Y)));
        using var normalized = new Mat();
        Cv2.Resize(crop, normalized, band.Size);
        return ActiveTransformHud(normalized);
    }

    private static TransformKey ActiveTransformHud(Mat hud)
    {
        var state = TransformKey.Missing;
        using var keys = new Mat(hud, new Rect(0, 82, hud.Width, 50));
        using var ink = new Mat();
        Cv2.InRange(keys, Scalar.All(0), Scalar.All(168), ink);
        Cv2.FindContours(ink, out Point[][] shapes, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        foreach (var shape in shapes)
        {
            var box = Cv2.BoundingRect(shape);
            if (box.Width is < 6 or > 21 || box.Height is < 8 or > 23 ||
                box.Width > box.Height * 1.25 || box.Width < box.Height * .45) continue;
            int x = box.X + box.Width / 2, y = 82 + box.Y + box.Height / 2;
            if (x is < 27 or > 93 || y is < 96 or > 114 || !TLetter(ink, box)) continue;
            // Width, height and icon-to-label spacing scale together. Retain
            // the original orange/bright/white area ratios at every scale.
            foreach (double scale in (ReadOnlySpan<double>)[1, .90, 1.10, .80])
            {
                int S(int value) => (int)Math.Round(value * scale);
                Rect Around(int centerY, int w, int h) => new(x - S(w) / 2, centerY - S(h) / 2, S(w), S(h));
                // Ignore the antialiased outermost pixel after resampling.
                var cap = Around(y, 26, 23);
                var icon = Around(y - S(39), 48, 46);
                var center = Around(y - S(39), 32, 32);
                if (Pixels(hud, cap, Scalar.All(200), Scalar.All(255)) * 700 < 500 * cap.Width * cap.Height) continue;
                state = TransformKey.Inactive;
                if (Pixels(hud, icon, new(0, 75, 215), new(145, 195, 255)) * 2208 >= 1100 * icon.Width * icon.Height &&
                    Pixels(hud, center, new(155, 206, 220), Scalar.All(255)) * 1024 >= 300 * center.Width * center.Height)
                    return TransformKey.Active;
            }
        }
        return state;
    }

    private static bool TLetter(Mat ink, Rect box)
    {
        int bar = 0, stem = 0, sides = 0;
        for (int y = 0; y < box.Height; y++)
        {
            int width = 0, middle = 0;
            for (int x = 0; x < box.Width; x++)
            {
                if (ink.At<byte>(box.Y + y, box.X + x) == 0) continue;
                width++;
                if (Math.Abs(2 * x + 1 - box.Width) <= box.Width / 2) middle++;
            }
            if (y < box.Height / 3) bar = Math.Max(bar, width);
            else
            {
                if (middle != 0) stem++;
                sides += width - middle;
            }
        }
        return bar * 5 >= box.Width * 4 && stem * 2 >= box.Height && sides <= box.Height;
    }
}
