using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    internal readonly record struct PlayerMapFix(WorldPoint Point, double Scale, int Zoom);

    // Only a stopped ground route may ask for this read-only map recovery. Do not
    // pan, change layers, click a marker, or assume the canvas centres on the player.
    internal async Task<WorldPoint?> CalibratePlayerAsync(WorldPoint expected, double radius)
    {
        using (var main = GameVision.CaptureIfAvailable(game, fresh: true))
            if (main == null || !vision.IsMain(main) || vision.Motion(main) != SeatMotion.Normal) return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        var token = budget.Token;
        var watch = Stopwatch.StartNew();
        PlayerMapFix? previous = null;
        WorldPoint? verified = null;
        Task<SeatMapFeatures>? temporaryIndex = null;
        lifetime.ThrowIfCancellationRequested();
        game.Press("M");
        try
        {
            while (watch.ElapsedMilliseconds < 3900)
            {
                token.ThrowIfCancellationRequested();
                using var frame = GameVision.CaptureIfAvailable(game, fresh: true);
                if (frame != null && CanvasSlider(frame) is { } slider)
                {
                    if (slider.Y is < 464 or > 616 || ReadLayerControls(vision, frame).Underground ||
                        SeatMapDrag.PixelsPerUnit(slider.Y) < .8) break;
                    var transform = MapLandmarks.Locate(frame, slider.Y);
                    if (transform == null)
                    {
                        // A canceled optional read must not occupy or invalidate the shared matcher pipe.
                        var index = _features is { IsCompletedSuccessfully: true, Result: SeatMapFeatures ready }
                            ? ready : await (temporaryIndex ??= Task.Run(() => SeatMapFeatures.PrepareGlobal(bgiRoot))).WaitAsync(token);
                        transform = LocateMap(index, frame);
                    }
                    var sample = transform is { } map ? ReadPlayerMapFix(frame, map, slider.Y, expected, radius) : null;
                    if (sample is { } hit && previous is { } before && ConfirmPlayerMapFix(before, hit))
                    {
                        verified = hit.Point;
                        break;
                    }
                    previous = sample;
                }
                else previous = null;
                await Task.Delay(140, token);
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OpenCVException)
        {
            Diagnostic?.Invoke("map-calibration-unavailable");
        }
        finally
        {
            if (temporaryIndex != null) _ = DisposeCalibrationIndexAsync(temporaryIndex);
            if (!lifetime.IsCancellationRequested && !await ClosePlayerMapAsync()) verified = null;
        }
        lifetime.ThrowIfCancellationRequested();
        return verified;
    }

    private static async Task DisposeCalibrationIndexAsync(Task<SeatMapFeatures> index)
    {
        try { (await index.ConfigureAwait(false)).Dispose(); }
        catch (Exception) { /* The optional index may have failed after the calibration timed out. */ }
    }

    private async Task<bool> ClosePlayerMapAsync()
    {
        bool pressed = false;
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 1500)
        {
            lifetime.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(game, fresh: true);
            if (frame != null && vision.IsMain(frame)) return true;
            if (!pressed && frame != null && vision.Slider(frame) != null)
            {
                game.Press("ESC");
                pressed = true;
            }
            await Task.Delay(95, lifetime);
        }
        return false;
    }

    internal static bool ConfirmPlayerMapFix(PlayerMapFix first, PlayerMapFix second) =>
        Math.Abs(first.Zoom - second.Zoom) <= 1 && Math.Abs(first.Scale / second.Scale - 1) <= .012 &&
        first.Point.DistanceTo(second.Point) <= 2.2;

    internal static PlayerMapFix? ReadPlayerMapFix(Mat frame, MapTransform map, int slider, WorldPoint expected, double radius)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3 ||
            slider is < 464 or > 616 || SeatMapDrag.PixelsPerUnit(slider) < .8 || !SeatMapDrag.ScaleMatches(map, slider) ||
            Math.Abs(map.Rotation) > 1.2 || !double.IsFinite(map.X) || !double.IsFinite(map.Y) ||
            !double.IsFinite(expected.X) || !double.IsFinite(expected.Y) ||
            !double.IsFinite(radius) || radius is < 5 or > 28) return null;
        var projected = map.ToScreen(SeatMapFeatures.ImagePoint(expected, 256));
        var browse = (int)Math.Ceiling(radius * .25 / map.Scale) + 34;
        if (projected.X < 435 - browse || projected.X > 1730 + browse ||
            projected.Y < 115 - browse || projected.Y > 925 + browse) return null;
        var area = new Rect(projected.X - browse, projected.Y - browse, browse * 2 + 1, browse * 2 + 1)
            .Intersect(new Rect(435, 115, 1295, 810));
        if (area.Width < 36 || area.Height < 36) return null;

        using var patch = new Mat(frame, area);
        using var mask = new Mat();
        Cv2.InRange(patch, new Scalar(190, 168, 0), new Scalar(255, 255, 75), mask);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        WorldPoint? candidate = null;
        foreach (var contour in contours)
        {
            double filled = Cv2.ContourArea(contour);
            if (filled is < 90 or > 1250) continue;
            var box = Cv2.BoundingRect(contour);
            if (box.Width is < 12 or > 53 || box.Height is < 12 or > 53 || box.X < 2 || box.Y < 2 ||
                box.Right > area.Width - 2 || box.Bottom > area.Height - 2 ||
                filled / (box.Width * box.Height) is < .28 or > .72) continue;
            var outline = Cv2.ApproxPolyDP(contour, Cv2.ArcLength(contour, true) * .035, true);
            if (outline.Length is < 4 or > 6 || Cv2.IsContourConvex(outline)) continue;
            double hull = Cv2.ContourArea(Cv2.ConvexHull(contour));
            if (hull <= 0 || filled / hull is < .63 or > .94) continue;
            var centre = Cv2.Moments(contour);
            var point = SeatMapFeatures.WorldPosition(map.ToMap(area.X + centre.M10 / centre.M00,
                area.Y + centre.M01 / centre.M00), 256);
            if (point.DistanceTo(expected) > radius) continue;
            if (candidate != null) return null;
            candidate = point;
        }
        return candidate is { } hit ? new(hit, map.Scale, slider) : null;
    }
}
