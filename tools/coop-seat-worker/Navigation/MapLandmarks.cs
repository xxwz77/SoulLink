using OpenCvSharp;

namespace SoulLink.CoopSeat;

// A dark map has little usable terrain. A few locked statues can still fix
// translation and scale. None of these reference points authorizes a click.
internal static class MapLandmarks
{
    // BetterGI AutoTrackPath tp.json, Teyvat Goddess position [2], [0].
    private static readonly WorldPoint[] Statues =
    [
        new(-575.6, 1859.34), new(-1265.917, 1928.381), new(-1323.474, 2566.115),
        new(176.326, 2642.847), new(251.5922, 1281.923), new(252.7817, -10.81458),
        new(1471.453, 762.0538), new(986.8069, -346.0569), new(-257.8801, 627.0403),
        new(-1025.779, 1177.422), new(-3902.613, -2424.81), new(-3239.26, -3533.164),
        new(-2216.55, -3701.82), new(-4028.888, -4435.686), new(-3270.453, -6131.487),
        new(-579.4578, -3832.218), new(1999.368, -681.9624), new(2345.15, -9.47),
        new(2568.04, -1418.14), new(3430.235, -107.7823), new(3403.5, -1170.36),
        new(2294.501, -826.3391), new(4042.77, -724.94), new(3985.63, -1994.09),
        new(4994.377, -2156.107), new(4479, -2915.65), new(3251.242, -600.2162),
        new(5071.962, -1587.048), new(6183.744, 481.467), new(5002.755, 1663.831),
        new(4747.685, 2632.997), new(4633.176, 3598.518), new(5946.32, 615.8235),
        new(4541.794, 4232.266), new(3869.965, 4498.225), new(3639.841, 3807.382),
        new(3553.699, 3023.539), new(1464.208, 2001.296), new(2324.15, 1600.579),
        new(4450.407, 1258.131), new(7745.57, -1395.92), new(8598.354, -1934.191),
        new(8578.123, -2656.534), new(8668.51, -2224.33), new(9520.9, -1777.462),
        new(9755.238, -616.9355), new(10027.03, -2610.78), new(13595.97, -159.3611),
        new(9848.209, -1288.161), new(9430.01, 3043.37), new(9496.254, 1731.14),
        new(10407.87, 1652.94), new(9633.44, 4974.03), new(9664.909, 5565.878),
        new(9870.67, 6080.89), new(8954.82, 5503.6), new(7842.39, 7607.96),
        new(6755.051, 9480.659), new(6655.25, 8323.37), new(7897.01, 9286.47),
        new(5700.875, 9721.123), new(-77.536, 3309.774), new(4445.208, 9889.805),
        new(3817.643, 10093.02),
    ];

    internal static MapTransform? Locate(Mat frame, int slider)
    {
        // Sample the canvas only, avoiding both the task list and details panel.
        int dark = 0;
        for (int y = 165; y < 950; y += 110)
        for (int x = 460; x < 1420; x += 120)
        {
            var pixel = frame.At<Vec3b>(y, x);
            if (pixel.Item0 < 83 && pixel.Item1 < 54 && pixel.Item2 < 50) dark++;
        }
        if (dark < 40) return null;

        using var icon = GameVision.Load("RecognitionObject", "LockedStatue.png");
        using var template = QuarterGray(icon);
        using var gray = QuarterGray(frame);
        using var scores = new Mat();
        Cv2.MatchTemplate(gray, template, scores, TemplateMatchModes.CCoeffNormed);
        Span<Point> hits = stackalloc Point[10];
        int count = 0;
        while (count < hits.Length)
        {
            Cv2.MinMaxLoc(scores, out _, out var peak, out _, out var p);
            if (peak < 0.76) break;
            hits[count++] = new(p.X * 4 + 19, p.Y * 4 + 28);
            Cv2.Rectangle(scores, new Rect(p.X - 10, p.Y - 14, 21, 29), Scalar.Black, -1);
        }
        return Fit(hits[..count], slider);
    }

    private static Mat QuarterGray(Mat source)
    {
        using var small = new Mat();
        Cv2.Resize(source, small, new Size(source.Width / 4, source.Height / 4), interpolation: InterpolationFlags.Area);
        return small.CvtColor(ColorConversionCodes.BGR2GRAY);
    }

    internal static MapTransform? Fit(ReadOnlySpan<Point> hits, int slider)
    {
        if (hits.Length < 3) return null;
        double nominal = SeatMapDrag.PixelsPerUnit(slider);
        int best = 2;
        bool ambiguous = false;
        MapTransform? result = null;
        // Test axis-aligned pairs only. A third independent match is mandatory.
        for (int i = 0; i < hits.Length; i++)
        for (int j = i + 1; j < hits.Length; j++)
        {
            var p = hits[i];
            double dx = hits[j].X - p.X, dy = hits[j].Y - p.Y;
            double len2 = dx * dx + dy * dy;
            if (len2 < 250 * 250) continue;
            foreach (var a in Statues)
            foreach (var b in Statues)
            {
                double x = a.X - b.X, y = a.Y - b.Y;
                if (Math.Abs(x * nominal - dx) > 6 + Math.Abs(dx) * 0.05 ||
                    Math.Abs(y * nominal - dy) > 6 + Math.Abs(dy) * 0.05) continue;
                double unit = (x * dx + y * dy) / len2;
                if (unit <= 0 || Math.Abs(dx - x / unit) > 5 || Math.Abs(dy - y / unit) > 5) continue;
                int matches = 0;
                foreach (var h in hits)
                {
                    double wx = a.X - (h.X - p.X) * unit, wy = a.Y - (h.Y - p.Y) * unit;
                    foreach (var s in Statues)
                    {
                        if (Math.Abs(s.X - wx) > 6 * unit || Math.Abs(s.Y - wy) > 6 * unit) continue;
                        matches++;
                        break;
                    }
                }
                if (matches < best || matches < 3) continue;
                var anchor = SeatMapFeatures.ImagePoint(a, 256);
                var map = new MapTransform(unit / 4, 0, anchor.X - p.X * unit / 4, anchor.Y - p.Y * unit / 4);
                if (matches > best)
                {
                    best = matches;
                    ambiguous = false;
                    result = map;
                }
                else if (result is { } previous &&
                    SeatMapDrag.Position(map).DistanceTo(SeatMapDrag.Position(previous)) > 14 * unit)
                    ambiguous = true;
            }
        }
        return ambiguous ? null : result;
    }
}
