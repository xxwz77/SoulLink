using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    // Borrow only an already-open route matcher. The owner cannot resume
    // navigation or dispose it until the selection's finally has joined L1.
    internal Func<IMapFeatures?>? MiniFeatures { get; set; }
    private Task<WorldPoint?>? _openingMini;
    // Only a measured position on the last HUD before M may prove displacement.
    // The last route fix remains useful as a cheap map search hint.
    internal WorldPoint? OpeningPosition { get; private set; }
    private WorldPoint? _mapHint, _mapDestination;
    private bool _tryAreaLabel;

    private void BeginLocate(WorldPoint? player, SeatTeleportPoint target)
    {
        OpeningPosition = null;
        _mapHint = player is { } p && OverviewSearch.InAtlas(p) ? p : null;
        _mapDestination = OverviewSearch.InAtlas(target.Marker) ? target.Marker : null;
        _tryAreaLabel = !_mapHint.HasValue;
    }

    private void HintMapCenter(WorldPoint center)
    {
        _mapHint = OverviewSearch.InAtlas(center) ? center : null;
        _tryAreaLabel = false;
    }

    private void StartMiniLocate(Mat frame)
    {
        if (_openingMini != null || _mapHint is not { } player || MiniFeatures?.Invoke() is not { } features)
            return;
        var token = ct;
        token.ThrowIfCancellationRequested();
        using var crop = new Mat(frame, SeatVision.MiniMap);
        var owned = crop.Clone();
        // Even a cancellation before the thread starts must release the copy.
        _openingMini = Task.Run(() =>
        {
            using (owned)
            {
                try { return OpeningMiniFix(owned, features, player, token); }
                catch (Exception e) when (e is OpenCVException or IOException or InvalidDataException)
                {
                    return null;
                }
            }
        });
    }

    private static WorldPoint? OpeningMiniFix(Mat crop, IMapFeatures features, WorldPoint expected, CancellationToken token)
    {
        if (token.IsCancellationRequested) return null;
        using var gray = crop.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var mask = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.Black);
        var middle = new Point(gray.Width / 2, gray.Height / 2);
        Cv2.Circle(mask, middle, 97, Scalar.White, -1);
        Cv2.Circle(mask, middle, 19, Scalar.Black, -1);
        Cv2.MeanStdDev(gray, out _, out var contrast, mask);
        if (contrast.Val0 < 12 || token.IsCancellationRequested ||
            features.Locate(gray, mask, expected) is not { } fit ||
            fit.Scale is not (>= .68 and <= 3.44)) return null;
        var found = SeatMapFeatures.WorldPosition(fit.ToMap(middle.X, middle.Y), 2048);
        return OverviewSearch.InAtlas(found) && found.DistanceTo(expected) <= 60 ? found : null;
    }

    private async Task<WorldPoint?> OpeningPriorAsync()
    {
        if (_openingMini != null)
        {
            try
            {
                if (await _openingMini.WaitAsync(TimeSpan.FromMilliseconds(120), ct) is { } measured)
                {
                    OpeningPosition = measured;
                    HintMapCenter(measured);
                    Diagnostic?.Invoke("map-opening-mini");
                }
            }
            catch (TimeoutException)
            {
                // Don't block opening on a cold matcher. Join it before
                // the navigation code borrows the same resources again.
            }
        }
        ct.ThrowIfCancellationRequested();
        return _mapHint;
    }

    private async Task FinishMiniLocateAsync()
    {
        var pending = _openingMini;
        _openingMini = null;
        _mapHint = _mapDestination = null;
        _tryAreaLabel = false;
        if (pending != null) OpeningPosition = await pending.ConfigureAwait(false);
    }

    private int? ViewportFeatures(WorldPoint center, int slider) =>
        _features is { IsCompletedSuccessfully: true, Result: SeatMapFeatures local }
            ? local.CountViewport(center, slider) : null;

    private static WorldPoint? AreaHint(IReadOnlyList<SeatTeleportPoint> points, IReadOnlyList<OcrWord> words)
    {
        var label = string.Concat(words.OrderBy(w => w.X).Select(w => w.Text)).Replace(" ", "");
        if (label.Length < 2) return null;
        // Only unambiguous catalogue names on this map qualify. Never use
        // underground arrival coordinates to infer a surface viewport.
        var matches = points.Where(p => p.Layer == null && p.Area.Length >= 2 &&
            (label == p.Area || label == p.Country + p.Area) && OverviewSearch.InAtlas(p.Marker))
            .GroupBy(p => (p.Country, p.Area)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var group = matches[0];
        return new((group.Min(p => p.Marker.X) + group.Max(p => p.Marker.X)) / 2,
            (group.Min(p => p.Marker.Y) + group.Max(p => p.Marker.Y)) / 2);
    }

    private async Task<MapTransform?> TryReadMapAsync(int attempts, int slider, SeatTeleportPoint? point = null,
        Action<MapTransform, Mat>? onMeasured = null)
    {
        for (int retry = 0; retry < attempts; retry++)
        {
            if (retry > 0) await TeleportTiming.Delay(TeleportTiming.BigMapInputReadyDelayMs, ct);
            using var frame = await ReadCanvasFrameAsync(slider);
            // Never keep retrying FLANN on a dark or transitioning canvas.
            bool last = retry == attempts - 1;
            if (ReadMap(frame, slider, point, allowGlobal: last) is { } measured)
            {
                onMeasured?.Invoke(measured, frame);
                return measured;
            }
            if (!_tryAreaLabel || last || ReadLayerControls(vision, frame).Underground) continue;
            _tryAreaLabel = false;
            // Cold opening only, after a failed target search. No extra capture.
            IReadOnlyList<OcrWord> words;
            try { words = game.ReadText(frame, new Rect(1440, 984, 358, 38)); }
            catch (Exception e) when (e is NavigationFailure or OpenCVException or System.Runtime.InteropServices.COMException)
            {
                continue;
            }
            if (words.Count != 0 && AreaHint(Destinations.Points, words) is { } area)
                HintMapCenter(area);
        }
        return null;
    }

    private MapTransform? ReadMap(Mat frame, int slider, SeatTeleportPoint? point = null,
        bool details = false, bool allowGlobal = true)
    {
        ct.ThrowIfCancellationRequested();
        if (slider is < 464 or > 616) return null;
        if (ReadLayerControls(vision, frame, details).Underground)
        {
            if (point?.Layer != null && LocateHall(vision, frame, point, slider, details) is { } hall &&
                OverviewSearch.Accept(hall, slider) &&
                HallLayerBadge(frame, hall.ToScreen(SeatMapFeatures.ImagePoint(point.Marker, 256)))) return hall;
            return null;
        }
        var result = MapLandmarks.Locate(frame, slider);
        if (result == null)
        {
            var target = point?.Marker ?? _mapDestination;
            if (target is { } at && (!OverviewSearch.InAtlas(at) ||
                _mapHint is { } hint && hint.DistanceTo(at) < 420)) target = null;
            if (_mapHint == null && target == null && !allowGlobal) return null;
            var search = new OverviewSearch(slider, _mapHint, target, allowGlobal);
            result = LocateMap(MapIndex.GetAwaiter().GetResult(), frame, details, search);
        }
        ct.ThrowIfCancellationRequested();
        if (result is not { } fit || !OverviewSearch.Accept(fit, slider)) return null;
        if (!details) HintMapCenter(SeatMapDrag.Position(fit));
        return fit;
    }

    internal static MapTransform? LocateMap(IMapFeatures features, Mat frame, bool details = false,
        OverviewSearch? search = null)
    {
        using var gray = new Mat();
        using var small = new Mat();
        Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Resize(gray, small, new Size(480, 270), interpolation: InterpolationFlags.Area);
        using var mask = new Mat(small.Height, small.Width, MatType.CV_8UC1, Scalar.Black);
        Cv2.Rectangle(mask, new Rect(29, 25, details ? 305 : 423, 217), Scalar.White, -1);
        var result = search is { } request
            ? features.LocateOverview(small, mask, request) : features.Locate(small, mask, null);
        return result is { } match ? match with { A = match.A / 4, B = match.B / 4 } : null;
    }
}
