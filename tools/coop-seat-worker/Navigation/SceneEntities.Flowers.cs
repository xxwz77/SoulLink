using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneEntities
{
    private enum Bloom { Sweet, ClosedLily, OpenLily }

    // A pickup prompt has no world bearing. Only a pair of staggered sweet
    // flower heads, or the characteristic bud or open corolla of a glaze
    // lily, can place a label in the view. Test neither on an unrelated route
    // unless the corresponding interaction row is actually visible.
    private static void Flowers(Mat frame, List<Hit> hits, bool menu, SceneHint[]? hints)
    {
        bool sweet = false, lily = false, hasRows = false;
        foreach (var hit in hits)
        {
            if (hit.Source != Source.Pickup) continue;
            hasRows = true;
            sweet |= hit.Name == "甜甜花";
            lily |= hit.Name == "琉璃百合";
        }
        bool checkSweet = sweet, checkLily = lily;
        foreach (var hint in hints ?? [])
        {
            if (hint.Monster || hint.Range is not (> 0 and <= 20)) continue;
            checkSweet |= hint.Name == "甜甜花";
            checkLily |= hint.Name == "琉璃百合";
        }
        if (!checkSweet && !checkLily) return;
        using var view = new Mat(frame, FieldView);
        using var small = new Mat();
        using var hsv = new Mat();
        Cv2.Resize(view, small, new Size(view.Width / 2, view.Height / 2), interpolation: InterpolationFlags.Area);
        Cv2.CvtColor(small, hsv, ColorConversionCodes.BGR2HSV);
        if (checkSweet) Find(Bloom.Sweet, "甜甜花", sweet, new(11, 110, 122), new(29, 230, 255));
        if (checkLily)
        {
            Find(Bloom.ClosedLily, "琉璃百合", lily, new(89, 62, 170), new(111, 165, 255));
            Find(Bloom.OpenLily, "琉璃百合", lily, new(78, 53, 107), new(107, 162, 244));
        }

        void Find(Bloom kind, string name, bool row, Scalar low, Scalar high)
        {
            using var mask = new Mat();
            Cv2.InRange(hsv, low, high, mask);
            Cv2.FindContours(mask, out Point[][] shapes, out _, RetrievalModes.External,
                ContourApproximationModes.ApproxSimple);
            List<Rect> heads = [];
            foreach (var shape in shapes)
            {
                var box = Cv2.BoundingRect(shape);
                int x = box.X + box.Width / 2, y = box.Y + box.Height / 2;
                // Keep the sky, the minimap, the player and interaction panel out.
                if (y < 98 || box.Bottom >= 395 || box.Left < 8 || box.Right >= small.Width - 8 ||
                    Math.Abs(x - 480) < 30 && y < 290 || box.Width > box.Height * 2.6 ||
                    box.Height > box.Width * 1.42) continue;
                var screen = new Rect(box.X * 2, box.Y * 2 + FieldView.Y, box.Width * 2, box.Height * 2);
                if (menu && (screen & InteractionPanel).Width > 0 &&
                    (!hasRows || hits.Any(h => h.Source == Source.Pickup && screen.Bottom >= h.Box.Top - 24 &&
                        screen.Top <= h.Box.Bottom + 24))) continue;
                if (!FlowerParts(hsv, mask, kind, box)) continue;
                if (kind == Bloom.Sweet) heads.Add(screen);
                else Add(screen);
                if (heads.Count >= 32) break;
            }
            // A single orange spot or a flower bed is ambiguous. Each head
            // must have exactly one plausible companion, reciprocally.
            for (int i = 0; i < heads.Count; i++)
            {
                int j = Partner(i);
                if (j > i && Partner(j) == i) Add(heads[i] | heads[j]);
            }

            int Partner(int i)
            {
                int paired = -1;
                Rect a = heads[i];
                for (int j = 0; j < heads.Count; j++)
                {
                    var b = heads[j];
                    int dx = Math.Abs(a.X + a.Width / 2 - b.X - b.Width / 2);
                    int dy = Math.Abs(a.Y + a.Height / 2 - b.Y - b.Height / 2);
                    double w = (a.Width + b.Width) / 2d;
                    if (dx < .32 * w || dx > 1.65 * w || dy < .65 * w || dy > 2.25 * w ||
                        Math.Max(a.Width, b.Width) > 1.75 * Math.Min(a.Width, b.Width)) continue;
                    if (paired != -1) return -1;
                    paired = j;
                }
                return paired;
            }

            void Add(Rect region)
            {
                var hit = new Hit(Source.Flower, region, null, name, .96);
                if (!row && !Anticipated(hit, hints)) return;
                if (hits.Any(h => h.Source is Source.Crystal or Source.Flower && (h.Box & region).Width > 0)) return;
                hits.RemoveAll(h => h.Source == Source.ItemShape && (h.Box & region).Width > 0);
                hits.Add(hit);
            }
        }
    }

    private static unsafe bool FlowerParts(Mat hsv, Mat mask, Bloom kind, Rect box)
    {
        int w = box.Width, h = box.Height;
        if (kind == Bloom.Sweet && (w is < 8 or > 52 || h < 7) ||
            kind == Bloom.ClosedLily && (w is < 15 or > 56 || h < 15) ||
            kind == Bloom.OpenLily && (w is < 26 or > 83 || h < 11)) return false;
        int count = 0, green = 0, gold = 0, filaments = 0, purple = 0;
        double hue = 0, sat = 0, value = 0, lightSquared = 0;
        for (int y = box.Top; y < box.Bottom; y++)
        {
            var pixels = (Vec3b*)hsv.Ptr(y);
            var bits = (byte*)mask.Ptr(y);
            for (int x = box.Left; x < box.Right; x++)
            {
                var c = pixels[x];
                if (c.Item0 is >= 11 and <= 39 && c.Item1 is >= 61 and <= 240 && c.Item2 >= 125) gold++;
                if (bits[x] == 0) continue;
                count++;
                hue += c.Item0;
                sat += c.Item1;
                value += c.Item2;
                lightSquared += c.Item2 * c.Item2;
            }
        }
        if (count < .32 * w * h) return false;
        hue /= count;
        sat /= count;
        value /= count;
        // Reject uniform UI dots and flat patches with the right colour.
        if (lightSquared / count - value * value < (kind == Bloom.Sweet ? 100 : 36)) return false;
        double fill = count / (double)(w * h);
        int end = Math.Min(hsv.Height, box.Bottom + (int)(.95 * w));
        for (int y = box.Bottom; y < end; y++)
        {
            var row = (Vec3b*)hsv.Ptr(y);
            for (int x = box.Left; x < box.Right; x++)
            {
                var c = row[x];
                if (c.Item0 is >= 40 and <= 95 && c.Item1 >= 72 && c.Item2 is >= 43 and <= 211) green++;
                if (c.Item0 is >= 98 and <= 155 && c.Item1 is >= 52 and <= 228 &&
                    c.Item2 is >= 72 and <= 235) purple++;
            }
        }
        int below = w * (end - box.Bottom);
        if (kind == Bloom.Sweet)
            return fill is >= .35 and <= .86 && hue is >= 17 and <= 24.3 && sat is >= 120 and <= 176 &&
                value is >= 173 and <= 236 && green > .43 * below && gold >= .64 * w * h;

        // Daytime buds have pale filaments above the closed tip. Open
        // flowers at night spread horizontally and have violet sepals below.
        Scalar Band(int top, int bottom)
        {
            using var part = new Mat(hsv, new Rect(box.Left + w / 4, box.Top + top,
                w * 3 / 4 - w / 4, bottom - top));
            return Cv2.Mean(part);
        }
        var up = Band(h / 4, h / 2 + 1);
        var down = Band(2 * h / 3, 5 * h / 6 + 1);
        double dh = down.Val0 - up.Val0, ds = down.Val1 - up.Val1, dv = down.Val2 - up.Val2;
        if (kind == Bloom.OpenLily)
            return fill <= .58 && hue is >= 89 and <= 98 && sat is >= 102 and <= 130 &&
                value is >= 153 and <= 185 && dh is >= 8 and <= 25 && ds >= 14 && dv is >= -16 and <= 13 &&
                green > .52 * below && purple > .027 * below;
        for (int y = Math.Max(0, box.Top - h); y < box.Top; y++)
        {
            var row = (Vec3b*)hsv.Ptr(y);
            for (int x = box.Left; x < box.Right; x++)
                if (row[x].Item0 is >= 45 and <= 167 && row[x].Item1 < 104 && row[x].Item2 >= 145)
                    filaments++;
        }
        return fill is >= .55 and <= .83 && hue is >= 95 and <= 105 && sat is >= 83 and <= 132 &&
            value is >= 190 and <= 236 && dh >= 2.5 && ds >= -5 && dv is >= -35 and <= 12 &&
            green > .30 * below && filaments > .06 * w * h;
    }
}
