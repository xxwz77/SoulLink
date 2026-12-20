using OpenCvSharp;

namespace SoulLink.CoopSeat;

// All coordinates refer to the worker's normalized 1920 x 1080 client image.
// Off-map indicators move along four fixed rails. A new frame owns a new scan.
internal sealed class TeleportSafeArea
{
    private const int Left = 142, Right = 1776, Top = 121, Bottom = 956;
    private readonly record struct Indicator(double X, double Y, bool Horizontal, double Extension)
    {
        internal bool Covers(double x, double y, double radius)
        {
            double a = (x - X) / (Horizontal ? radius + Extension : radius);
            double b = (y - Y) / (Horizontal ? radius : radius + Extension);
            return a * a + b * b <= 1;
        }
    }

    private readonly List<Indicator> _indicators = [];
    private bool _banner;

    internal static bool Clear(double x, double y, double edge, double padding, string? country = null)
    {
        if (!(x >= edge && x <= 1920 - edge && y >= edge && y <= 1080 - edge)) return false;
        bool Over(double left, double top, double right, double bottom) =>
            x >= left - padding && x < right + padding && y >= top - padding && y < bottom + padding;
        return !(Over(8, 8, 400, 430) || Over(930, 8, 1912, 100) ||
                 Over(8, 422, 73, 656) || Over(1780, 350, 1912, 724) ||
                 Over(8, 975, 107, 1072) || Over(1457, 975, 1912, 1072) ||
                 country == "至冬" && Over(799, 984, 1128, 1072));
    }

    // A confirmed isolated icon needs no selection ring behind the right
    // details pane. All other cases must fit to its left after selection.
    internal static bool CanInspect(double x, double y, string? country, double inset = 0, bool wide = false) =>
        x >= 80 + inset && x <= (wide ? 1840 : 1370) - inset && y >= 100 + inset && y <= 985 - inset &&
        Clear(x, y, 25 + inset, 8 + inset, country);

    internal bool Blocked(double x, double y, bool drag = false)
    {
        if (_banner && x is >= 662 and <= 1263 && y is >= 7 and <= 143) return true;
        foreach (var pin in _indicators)
            if (pin.Covers(x, y, drag ? 76 : 66)) return true;
        return false;
    }

    internal static bool PlayerBlocks(WorldPoint player, WorldPoint center, double scale, double x, double y)
    {
        double dx = (center.X - player.X) * scale, dy = (center.Y - player.Y) * scale;
        if (!double.IsFinite(dx) || !double.IsFinite(dy) || Math.Abs(dx) <= 830 && Math.Abs(dy) <= 430)
            return false;
        double tx = (dx < 0 ? 960 - Left : Right - 960) / Math.Abs(dx);
        double ty = (dy < 0 ? 540 - Top : Bottom - 540) / Math.Abs(dy);
        double t = Math.Min(tx, ty);
        return new Indicator(960 + dx * t, 540 + dy * t, ty <= tx, 0).Covers(x, y, 66);
    }

    // Distance we can leave untravelled, measured BEFORE any final zoom.
    // Reserve at least 60 px along the ray. A long throw with 8% loss
    // can miss by more, especially once magnified by the final zoom.
    internal static double DragOffset(double dx, double dy, int slider, int final, string? country = null,
        TeleportSafeArea? area = null, double margin = 165, bool wide = false)
    {
        double length = double.Hypot(dx, dy);
        if (!double.IsFinite(length) || length < 20) return 0;
        double expand = Math.Max(1, SeatMapDrag.PixelsPerUnit(final) / SeatMapDrag.PixelsPerUnit(slider));
        bool Fits(double offset, double pad)
        {
            double x = 960 - dx * offset * expand / length, y = 540 - dy * offset * expand / length;
            return CanInspect(x, y, country, wide: wide) && Clear(x, y, pad, pad, country) &&
                   area?.Blocked(x, y) != true;
        }

        double kept = 0;
        for (int d = 20; d <= Math.Min(length, 920); d += 20)
        {
            double loss = Math.Max(60, (length - d) * .08 + 6);
            if (!Fits(d, margin) || !Fits(d + loss, Math.Max(45, margin - 35))) break;
            kept = d;
        }
        return kept;
    }

    internal static bool Valid(Mat? frame) =>
        frame is { IsDisposed: false } && !frame.Empty() && frame.Width == 1920 && frame.Height == 1080 &&
        (frame.Type() == MatType.CV_8UC3 || frame.Type() == MatType.CV_8UC4);

    internal static bool NeedsScan(double x, double y) =>
        x is >= 662 and <= 1263 && y is >= 7 and <= 143 ||
        Math.Abs(x - Left) <= 76 || Math.Abs(x - Right) <= 76 ||
        Math.Abs(y - Top) <= 76 || Math.Abs(y - Bottom) <= 76;

    // Invalid captures must remain distinguishable from a verified clear frame.
    // Honor row stride for non-contiguous ROIs, and ignore any alpha channel.
    internal static unsafe TeleportSafeArea? Detect(Mat? frame)
    {
        if (!Valid(frame)) return null;
        var result = new TeleportSafeArea();
        int bytes = frame!.Channels();
        long pitch = frame.Step();
        byte* data = (byte*)frame.Data;
        int warm = 0, total = 0;
        for (int y = 28; y <= 108; y += 4)
        for (int x = 780; x <= 1210; x += 4)
        {
            var pixel = data + y * pitch + x * bytes;
            int b = pixel[0], g = pixel[1], r = pixel[2];
            if (r > 225 && g > 218 && b > 195 && r - b is >= 0 and <= 35 ||
                r > 228 && g > 185 && b is > 70 and < 145) warm++;
            total++;
        }
        result._banner = 100 * warm >= 45 * total;

        Scan(true, Top, 58);
        Scan(true, Bottom, 960);
        Scan(false, Left, 78);
        Scan(false, Right, 1782);
        GC.KeepAlive(frame);
        return result;

        // Project gold pixels onto the rail, then check for a dark circular
        // backing. This rejects isolated golden terrain and bright buttons.
        void Scan(bool horizontal, int rail, int band)
        {
            int first = horizontal ? 78 : 58, last = horizontal ? 1840 : 1018;
            Span<int> density = stackalloc int[last + 1];
            density.Clear();
            for (int y = horizontal ? band : first; y <= (horizontal ? band + 58 : last); y += 2)
            {
                var row = data + pitch * y;
                for (int x = horizontal ? first : band; x <= (horizontal ? last : band + 58); x += 2)
                {
                    var pixel = row + x * bytes;
                    int b = pixel[0], g = pixel[1], r = pixel[2];
                    if (r > 210 && g > 180 && b < 110 && r - b > 130 && r - g is >= 10 and <= 55)
                        density[horizontal ? x : y]++;
                }
            }

            int begin = 0, end = 0, weight = 0, sum = 0;
            for (int i = first; i <= last + 2; i += 2)
            {
                int n = i <= last ? density[i] : 0;
                if (n == 0 && i <= last) continue;
                if (i > last || i - end > 30)
                {
                    if (weight >= 14)
                    {
                        double seed = (double)sum / weight;
                        double best = double.NegativeInfinity;
                        Indicator? found = null;
                        for (int shift = -42; shift <= 42; shift += 6)
                        {
                            int pos = Math.Clamp((int)Math.Round(seed) + shift, horizontal ? Left : Top, horizontal ? Right : Bottom);
                            int cx = horizontal ? pos : rail, cy = horizontal ? rail : pos;
                            int dark = 0;
                            foreach (var delta in Ring)
                            {
                                var p = data + (cy + delta.Y) * pitch + (cx + delta.X) * bytes;
                                if (p[0] < 115 && p[1] < 105 && p[2] < 95) dark++;
                            }
                            double percent = 100d * dark / Ring.Length;
                            double score = percent - .25 * Math.Abs(pos - seed);
                            if (percent < 58 || score <= best) continue;
                            best = score;
                            found = new Indicator(cx, cy, horizontal, Math.Max(weight >= 55 ? 16 : 0, (end - begin - 20) / 2d));
                        }
                        if (found.HasValue) result._indicators.Add(found.Value);
                    }
                    weight = sum = 0;
                }
                if (weight == 0) begin = i;
                weight += n;
                sum += n * i;
                end = i;
            }
        }
    }

    private static readonly Point[] Ring = (from row in Enumerable.Range(-9, 19)
                                            from col in Enumerable.Range(-9, 19)
                                            where (row * row + col * col) * 16 is >= 484 and <= 1296
                                            select new Point(col * 4, row * 4)).ToArray();
}
