using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    // BetterGI AutoTrackPath tp.json. Orient the view with neighbouring waypoints;
    // the target waypoint itself is reserved for the subsequent target check.
    private static readonly WorldPoint[] HallNeighbours =
    [
        new(5390.190, -2337.714), new(5550.401, -2618.342), new(5168.988, -2344.471),
        new(5643.530, -2450.542), new(5143.219, -2777.232), new(5749.022, -2663.536),
        new(5535.779, -2052.963), new(5713.183, -2853.434), new(4795.874, -2578.890),
        new(4813.307, -2735.558), new(5979.550, -2127.277), new(4692.027, -2351.576),
        new(5537.569, -1756.104), new(5730.818, -1806.670), new(5043.935, -1794.773),
        new(5818.056, -1642.119)
    ];

    internal readonly record struct LayerControls(Point? Switch, Point? Surface, bool SurfaceSelected)
    {
        internal bool Underground => Surface != null && !SurfaceSelected;
    }

    internal static LayerControls ReadLayerControls(GameTemplates templates, Mat frame, bool details = false)
    {
        // The layer strip docks against the details pane while a waypoint is selected.
        int column = details ? 1367 : 1843;
        var strip = new Rect(column - 23, 250, 46, 570);
        Point? Find(string stem, double minimum) =>
            templates.Find(frame, stem + "FastDrag.png", strip, green: true, minimum: minimum) ??
            templates.Find(frame, stem + ".png", strip, minimum: minimum);

        var surface = Find("MapUndergroundToGroundButton", 0.86);
        if (surface is not { } button) return default;
        return new(Find("MapUndergroundSwitchButton", 0.85), surface, SurfaceHighlighted(frame, button));
    }

    private static bool SurfaceHighlighted(Mat frame, Point button)
    {
        // The selected rim pulses to pale cyan (BGR 255,242,155). Only accept
        // this lighter shade with the blue diamond beneath the white glyph.
        int blue = 0;
        for (int y = 13; y <= 17; y++)
        for (int x = -5; x <= 5; x++)
        {
            var p = frame.At<Vec3b>(button.Y + y, button.X + x);
            if (p.Item0 >= 150 && p.Item1 >= 110 && p.Item2 < 70 && p.Item0 - p.Item1 > 24) blue++;
        }
        // The cyan rim is present only when ground is the selected row. The player
        // indicator next to it remains cyan underground and covers one sector only.
        Span<int> cyan = stackalloc int[4];
        cyan.Clear();
        for (int y = -34; y <= 34; y++)
        for (int x = -34; x <= 34; x++)
        {
            if (x * x + y * y is < 27 * 27 or > 34 * 34) continue;
            var p = frame.At<Vec3b>(button.Y + y, button.X + x);
            if (!FloorCyan(p) && !(blue >= 32 && p.Item0 >= 220 && p.Item1 >= 200 && p.Item1 - p.Item2 >= 55)) continue;
            cyan[(x < 0 ? 0 : 1) + (y < 0 ? 0 : 2)]++;
        }
        return cyan[0] >= 12 && cyan[1] >= 12 && cyan[2] >= 12;
    }

    // A floor change can also change zoom. Always measure the resulting slider.
    private Task<int> ReturnMapToSurfaceAsync(int _, Action<string>? progress) =>
        WaitForMapAsync(MapRenderBudget, surface: new(progress));

    private sealed class SurfaceTransition(Action<string>? progress)
    {
        private (Point Slider, Point Button)? previous;
        private bool clicked;
        internal bool Pending { get; private set; }

        internal bool Observe(Point? slider, LayerControls controls, out Point? click)
        {
            click = null;
            var prior = previous;
            previous = null;
            if (slider is not { } actual) return false;
            // Once we clicked, a vanishing layer strip may be an animation.
            // Require a positive surface highlight before sampling the terrain.
            Pending = controls.Underground || clicked && !controls.SurfaceSelected;
            if (!Pending) return true;
            if (!clicked && controls.Surface is { } button)
            {
                previous = (actual, button);
                if (prior is { } last && actual == last.Slider && button.DistanceTo(last.Button) <= 2)
                {
                    progress?.Invoke("已识别地下图层 · 切回地表地图定位");
                    click = button;
                    clicked = true;
                }
            }
            return false;
        }
    }

    private async Task<bool> CheckSurfaceAsync(SurfaceTransition transition, Mat? frame, Point? slider)
    {
        if (frame == null || slider == null ||
            vision.Find(frame, "GoTeleport.png", SeatVision.TeleportButton, minimum: 0.82) != null)
            return transition.Observe(null, default, out _);
        bool ready = transition.Observe(slider, ReadLayerControls(vision, frame), out var click);
        if (click is { } button)
        {
            Diagnostic?.Invoke("map-layer-ground");
            ct.ThrowIfCancellationRequested();
            await ClickAsync(button.X, button.Y);
        }
        return ready;
    }

    internal static MapTransform? LocateHall(GameTemplates templates, Mat frame, SeatTeleportPoint target, int slider,
        bool details = false)
    {
        if (target.Layer != SeatMapLayer.ScepterHall) return null;
        // A details panel can hide most of the eastern reference points.
        // The western canvas below the HUD still contains valid neighbours.
        var region = new Rect(135, 145, (details ? 1335 : 1760) - 135, 820);
        using var canvas = new Mat(frame, region);
        using var hsv = new Mat();
        using var blue = new Mat();
        Cv2.CvtColor(canvas, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(85, 60, 70), new Scalar(122, 255, 255), blue);
        Cv2.FindContours(blue, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var markers = new List<Point>();
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            if (box.Width is < 6 or > 22 || box.Height is < 5 or > 22) continue;
            var seed = new Point(region.X + box.X + box.Width / 2, region.Y + box.Y + box.Height / 2 + 5);
            if (FindMarker(templates, frame, seed, "TeleportWaypoint") is { } hit &&
                !markers.Any(other => other.DistanceTo(hit) < 12)) markers.Add(hit);
            if (markers.Count > 36) return null;
        }
        return FitHall(markers, target.Marker, slider);
    }

    private static MapTransform? FitHall(IReadOnlyList<Point> hits, WorldPoint target, int slider)
    {
        if (hits.Count < 3) return null;
        var nominal = SeatMapDrag.PixelsPerUnit(slider);
        int best = 2;
        double bestError = double.PositiveInfinity;
        Point? previous = null;
        MapTransform? answer = null;
        bool ambiguous = false;
        for (int i = 0; i < hits.Count - 1; i++)
        for (int j = i + 1; j < hits.Count; j++)
        {
            var p = hits[i];
            var q = hits[j];
            double dx = q.X - p.X, dy = q.Y - p.Y;
            if (dx * dx + dy * dy < 85 * 85) continue;
            foreach (var a in HallNeighbours)
            foreach (var b in HallNeighbours)
            {
                double wx = a.X - b.X, wy = a.Y - b.Y;
                double separation = wx * wx + wy * wy;
                if (separation < 60 * 60) continue;
                double scale = (wx * dx + wy * dy) / separation;
                if (scale / nominal is < 0.82 or > 1.18 ||
                    Math.Abs(dx - wx * scale) > 5 || Math.Abs(dy - wy * scale) > 5) continue;
                var projected = new Point((int)Math.Round(p.X + (a.X - target.X) * scale),
                    (int)Math.Round(p.Y + (a.Y - target.Y) * scale));
                if (!Safe(projected.X, projected.Y)) continue;
                int matched = 0;
                double error = 0;
                foreach (var neighbour in HallNeighbours)
                {
                    double x = p.X + (a.X - neighbour.X) * scale, y = p.Y + (a.Y - neighbour.Y) * scale;
                    double nearest = 36;
                    foreach (var hit in hits)
                    {
                        double sx = x - hit.X, sy = y - hit.Y;
                        nearest = Math.Min(nearest, sx * sx + sy * sy);
                    }
                    if (nearest >= 36) continue;
                    matched++;
                    error += nearest;
                }
                if (matched <= 2 || matched < best) continue;
                if (matched > best) ambiguous = false;
                else
                {
                    if (previous is { } old && old.DistanceTo(projected) > 12) ambiguous = true;
                    if (error >= bestError) continue;
                }
                var anchor = SeatMapFeatures.ImagePoint(a, 256);
                double unit = 0.25 / scale;
                answer = new(unit, 0, anchor.X - p.X * unit, anchor.Y - p.Y * unit);
                previous = projected;
                best = matched;
                bestError = error;
            }
        }
        return ambiguous ? null : answer;
    }

    internal static bool HallLayerBadge(Mat frame, Point marker)
    {
        if (!Safe(marker.X, marker.Y)) return false;
        // The badge is blue only when this waypoint belongs to the displayed floor.
        // Search to its lower right, clear of the blue centre of the pin itself.
        int cyan = 0;
        for (int y = 8; y <= 24; y++)
        for (int x = 9; x <= 24; x++)
            if (FloorCyan(frame.At<Vec3b>(marker.Y + y, marker.X + x))) cyan++;
        return cyan >= 34;
    }

    private static bool FloorCyan(Vec3b pixel) => pixel.Item2 < 110 && pixel.Item1 >= 128 && pixel.Item0 >= 150 &&
        pixel.Item0 - pixel.Item2 >= 55 && pixel.Item1 - pixel.Item2 >= 50;
}
