using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneEntities
{
    private static readonly Rect InteractionPanel = new(1070, 300, 480, 480);

    // Scan the central view at a coarse stride and check the top and bottom
    // edges of each potential gauge in the original image. A distant red
    // surface, a floating level or a direction indicator is insufficient.
    private static unsafe void HealthBars(Mat frame, List<Hit> output, bool menu)
    {
        static bool Red(Vec3b c) => c.Item2 >= 195 && c.Item1 is >= 42 and <= 134 &&
            c.Item2 - c.Item1 >= 100 && Math.Abs(c.Item0 - c.Item1) <= 29;
        Span<Rect> bars = stackalloc Rect[24];
        int count = 0;
        int stride = checked((int)frame.Step());
        for (int y = 41; y < 940 && count < bars.Length; y += 3)
        {
            bool top = y < 140;
            var row = (Vec3b*)frame.Ptr(y);
            for (int x = 320; x < 1600 && count < bars.Length; x += 4)
            {
                if (!Red(row[x])) continue;
                int left = x;
                while (x < 1600 && Red(row[x])) x += 4;
                int width = x - left;
                if (left == 320 || x >= 1600 || width < 36 ||
                    (top ? left > 748 || x > 1920 - left + 36 : width > 312)) continue;
                int mid = left + width / 2;
                var center = row[mid];
                var bytes = (byte*)(row + mid);
                int up = 0, down = 0;
                while (up < 3 && Red(*(Vec3b*)(bytes - (up + 1) * stride))) up++;
                while (down < 18 && Red(*(Vec3b*)(bytes + (down + 1) * stride))) down++;
                int height = up + down + 1;
                if (up >= 3 || height is < 3 or > 17 || width < 6 * height) continue;
                int uniform = 0;
                for (int i = 1; i <= 9; i++)
                {
                    int key = left + width * i / 10;
                    var p = (byte*)(row + key);
                    if (Math.Abs(row[key].Item2 - center.Item2) < 18 &&
                        Math.Abs(row[key].Item1 - center.Item1) < 15 &&
                        Red(*(Vec3b*)(p - up * stride)) && Red(*(Vec3b*)(p + down * stride)) &&
                        !Red(*(Vec3b*)(p - (up + 2) * stride)) && !Red(*(Vec3b*)(p + (down + 2) * stride)))
                        uniform++;
                }
                if (uniform < 8) continue;
                var bar = new Rect(left, y - up, width, height);
                if (menu && (bar & InteractionPanel).Width > 0) continue;
                bars[count++] = bar;
            }
        }

        for (int i = 0; i < count; i++)
        {
            Rect bar = bars[i];
            bool top = bar.Top < 140;
            int center = top ? 960 : bar.X + bar.Width / 2;
            int width = top ? 780 : 400;
            var region = new Rect(center - width / 2, Math.Max(0, bar.Top - 88), width, Math.Min(88, bar.Top));
            bool isolated = !menu || (region & InteractionPanel).Width <= 0;
            for (int j = 0; j < count && isolated; j++)
                if (i != j && Math.Abs(bar.Y - bars[j].Y) < 92 &&
                    Math.Abs(center - bars[j].X - bars[j].Width / 2) < width / 2)
                    isolated = false;
            var text = isolated ? Plate(frame, region) : null;
            // A top HUD bar may belong to a challenge. Only a readable
            // catalogued title may turn it into an encounter label.
            if (!top || text != null) output.Add(new(top ? Source.Boss : Source.Bar, bar, text));
        }
        GC.KeepAlive(frame);
    }

    private static unsafe Ink? Plate(Mat frame, Rect area)
    {
        Span<byte> pixels = stackalloc byte[area.Width * area.Height];
        Ink? result = null;
        int top = -1, left = area.Width, right = -1, ink = 0;
        for (int y = 0; y < area.Height; y++)
        {
            var row = (Vec3b*)frame.Ptr(y + area.Y) + area.X;
            int count = 0;
            for (int x = 0; x < area.Width; x++)
            {
                var p = row[x];
                int min = Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
                bool white = min >= 190 && Math.Max(p.Item0, Math.Max(p.Item1, p.Item2)) - min <= 35;
                pixels[y * area.Width + x] = white ? (byte)1 : (byte)0;
                if (!white) continue;
                count++;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }
            if (count != 0)
            {
                if (top < 0) top = y;
                ink += count;
                continue;
            }
            if (top < 0) continue;
            int h = y - top, w = right + 1 - left;
            if (top >= 2 && area.Height - y >= 2 && h is >= 12 and <= 42 && w >= h * 1.65 &&
                left >= 5 && right < area.Width - 5 && Math.Abs(left + right - area.Width) <= 24 &&
                ink >= h * w * .18 && ink <= h * w * .68)
            {
                // Suppress "Lv." before OCR. A capital L has no ink in
                // the upper right of its first glyph.
                int stroke = 0;
                for (int j = 0; j < h / 2; j++)
                for (int k = h * 2 / 5; k < h * 3 / 4; k++)
                    stroke += pixels[(top + j) * area.Width + left + k];
                if (stroke >= h / 3)
                {
                    if (result != null) return null;
                    result = Ink.Crop(pixels, area.Width, left, top, w, h);
                }
            }
            top = -1;
            left = area.Width;
            right = -1;
            ink = 0;
        }
        return result;
    }
}
