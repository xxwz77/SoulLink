using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneEntities
{
    // Reference 841 has a pointed, warm white crown, a lilac lower band
    // and a split base of dark stone. Look for that arrangement in the
    // current view, including the area below the minimap, without an F row.
    private const string CrystalName = "克什尼克晶矿";

    private static unsafe void Crystals(Mat frame, List<Hit> hits, bool menu)
    {
        using var view = new Mat(frame, FieldView);
        using var small = new Mat();
        Cv2.Resize(view, small, new Size(view.Width / 2, view.Height / 2), interpolation: InterpolationFlags.Area);
        using var mask = new Mat(small.Size(), MatType.CV_8UC1);
        int width = small.Width;
        int count = 0;
        var pixels = (Vec3b*)small.Data;
        var bits = (byte*)mask.Data;
        for (int i = 0; i < width * small.Height; i++)
        {
            int r = pixels[i].Item2, g = pixels[i].Item1, b = pixels[i].Item0;
            bool bright = r >= 135 && g >= 105 && b >= 104 && r >= g - 12 && r >= b - 47 && g >= r - 80;
            bits[i] = bright ? (byte)255 : (byte)0;
            if (bright) count++;
        }
        if (count < 60) return;
        // Join only narrow seams between facets, not adjacent deposits.
        using var solid = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(mask, solid, MorphTypes.Close, kernel);
        Cv2.FindContours(solid, out Point[][] parts, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        int found = 0;
        foreach (var part in parts)
        {
            if (part.Length < 7) continue;
            var box = Cv2.BoundingRect(part);
            int w = box.Width, h = box.Height;
            if (w is < 12 or > 150 || h is < 14 or > 150 || w > h * 1.75 || h > w * 1.75 ||
                box.Top <= 0 || box.Left <= 0 || box.Right >= width || box.Bottom + h / 4 >= small.Height) continue;
            var bounds = new Rect(FieldView.X + box.X * 2, FieldView.Y + box.Y * 2, w * 2, h * 2);
            if (SeatVision.MiniMap.Contains(new Point(bounds.X + w, bounds.Y + h)) ||
                menu && (bounds & InteractionPanel).Width > 0) continue;

            int bright = 0, warm = 0, pink = 0, tip = 0, bottom = 0, light = 0, stone = 0;
            int warmY = 0, pinkY = 0;
            for (int dy = 0; dy < h + h / 4; dy++)
            for (int x = box.Left; x < box.Right; x++)
            {
                int i = (box.Top + dy) * width + x;
                int r = pixels[i].Item2, g = pixels[i].Item1, b = pixels[i].Item0;
                if (dy >= 3 * h / 4 && b > r + 8 && g <= 91 && r <= 94 && b <= 148) stone++;
                if (dy >= h || bits[i] == 0) continue;
                bright++;
                if (dy < h / 4) tip++;
                if (dy >= 3 * h / 4) bottom++;
                if (Math.Min(r, Math.Min(g, b)) > 152) light++;
                if (r >= 155 && g >= 128 && r > g && g >= b - 3 && r - b is >= 9 and < 90)
                {
                    warm++;
                    warmY += dy;
                }
                if (b >= 133 && r >= g + 10 && b >= g + 8 && Math.Abs(r - b) <= 50)
                {
                    pink++;
                    pinkY += dy;
                }
            }
            if (bright < .29 * w * h || bright > .74 * w * h || warm < .20 * bright || pink < .13 * bright ||
                tip < .025 * bright || tip > .32 * bright || bottom < .02 * bright || bottom > .40 * bright ||
                light < .20 * bright || stone < .19 * w * h) continue;
            double crown = warmY / (double)(warm * h), foot = pinkY / (double)(pink * h);
            if (crown is < .19 or > .64 || foot < .49 || foot - crown < .14) continue;
            double hull = Cv2.ContourArea(Cv2.ConvexHull(part));
            if (hull <= 0 || Cv2.ContourArea(part) / hull is < .44 or > .87) continue;
            // Use a stricter subset for a first-frame match. A map hint
            // never supplies missing colour, silhouette, scale or support.
            bool strong = foot - crown >= .16 && foot >= .54 && crown is >= .31 and <= .54 &&
                          warm >= .26 * bright && pink >= .16 * bright && stone >= .215 * w * h &&
                          light >= .70 * bright && Math.Min(w, h) >= 16;
            hits.Add(new(Source.Crystal, bounds, null, CrystalName, strong ? .97 : .92) { Immediate = strong });
            if (++found >= 16) break;
        }
        GC.KeepAlive(mask);
        GC.KeepAlive(small);
    }
}
