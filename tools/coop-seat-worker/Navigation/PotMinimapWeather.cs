using System.IO.Compression;
using System.Text.Json;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Route-scoped local template matching. Scale and position are never inferred from
// a missing frame, nor is this used to acquire an unknown region.
internal sealed partial class PotMinimapWeather(string assets, string area = "snow") : IDisposable
{
    private const int Size = 156;
    private const double MinScore = 0.42;
    private const double MinGap = 0.035;
    // At the west city boundary the outdoor minimap spans three times the city view.
    private const double Outdoor = 5.0 / 3;
    private const double HallScale = Outdoor / 2;
    private const double MaxScale = 1.72;
    private static readonly double[] PresetScales = [Outdoor, 0.55, 0.70, 0.43, 0.87, 1.09, 1.34];
    private readonly Dictionary<string, Mat> loaded = new(StringComparer.Ordinal);
    private ZipArchive? archive;
    private PotMinimapPatch[]? index;
    private Match? pending;
    private bool tracking;
    private long lastScan = -10_000;
    private int alternate;
    internal bool CanTryFeatures { get; private set; }
    internal bool DeferredSurface { get; private set; }
    internal bool AwaitingConfirmation => !tracking && pending != null;

    internal readonly record struct Match(WorldPoint Point, double Scale, double Rotation, string Layer, double Score);

    internal bool CoversPosition(WorldPoint point)
    {
        EnsureIndex();
        return index!.Any(p => Covers(p, point, 0));
    }

    internal bool HasLayer(WorldPoint anchor, string layer)
    {
        EnsureIndex();
        return index!.Any(p => p.Layer == layer && Covers(p, anchor, 0) && GetImage(p) != null);
    }

    internal void Interrupt()
    {
        pending = null;
        tracking = false;
        CanTryFeatures = false;
        lastScan = -10_000;
        alternate = 0;
    }

    internal Match? Observe(Mat frame, WorldPoint anchor, double? scale, double rotation, double radius, long now,
        double travelSpeed = 0, bool deferRescan = false, bool repeated = false)
    {
        CanTryFeatures = false;
        DeferredSurface = false;
        if (!tracking && now - lastScan < 180) return null;
        if (now - lastScan > 1200) pending = null;
        long gap = now - lastScan;
        lastScan = now;
        bool hall = area == SeatMapLayer.ScepterHall.Area;
        double guess = Math.Clamp(pending?.Scale ?? scale ?? (hall ? HallScale : 0.55), 0.34, MaxScale);
        bool surface = tracking && pending is { } last && SamePositionLayer(last.Layer, "City_6104");
        // Under an established surface lock, let visible quadrants vote
        // first. Reacquire locally on an inconclusive or conflicting layer.
        bool obscured = false;
        var match = surface
            ? Find(frame, anchor, [guess], rotation, radius, out obscured, true, blocks: true)
            : null;
        if (!obscured && (match == null || !SamePositionLayer(match.Value.Layer, "City_6104")))
            match = Find(frame, anchor, [guess], rotation, radius, out obscured, surface);
        if (obscured) { pending = null; tracking = false; return null; }
        // A single weak frame on a verified straight must not discard
        // the last good pair and then force a 180 ms cold acquisition.
        // No position is returned. The next fresh frame must match again.
        if (deferRescan && surface && gap is > 0 and <= 300 &&
            (match == null || !repeated && gap <= 155 && OverlappingFloor(match.Value, anchor, guess)))
        {
            DeferredSurface = true;
            lastScan = now - gap;
            return null;
        }
        if (match == null)
        {
            var scales = new List<double> { guess * 0.88, guess * 1.12 };
            // The hall minimap zooms briefly as the teleport finishes.
            if (hall)
            {
                if (Math.Abs(guess - HallScale) > 0.01) scales.Add(HallScale);
                if (Math.Abs(guess - 0.86) > 0.01) scales.Add(0.86);
                if (Math.Abs(guess - 0.89) > 0.01) scales.Add(0.89);
            }
            // Never lose a changed scale hint behind the preceding floor's pending fix.
            if (scale is >= 0.34 and <= MaxScale && Math.Abs(scale.Value - guess) > 0.025)
                scales.Add(scale.Value);
            // The previous SIFT scale is most useful. On failure, try a different
            // standard zoom on each scan without multiplying the per-frame search.
            int index = alternate++ % PresetScales.Length;
            double other = guess > 1.5 && index == 0 ? 0.55 : PresetScales[index];
            if (Math.Abs(guess - other) > 0.025 && scales.All(s => Math.Abs(s - other) > 0.025)) scales.Add(other);
            match = Find(frame, anchor, scales, rotation, radius);
            CanTryFeatures = match == null;
        }
        var prior = pending;
        pending = match;
        double step = tracking && gap is > 0 and <= 450 ? travelSpeed * gap / 1000 : 0;
        tracking = match is { } current && prior is { } earlier && SamePositionLayer(current.Layer, earlier.Layer) &&
            Math.Abs(current.Scale - earlier.Scale) <= 0.08 &&
            (current.Point.DistanceTo(earlier.Point) <= 5 ||
             step > 0 && current.Point.DistanceTo(earlier.Point) <= Math.Min(28, step * 1.35 + 1) &&
             current.Point.DistanceTo(anchor) <= 3 + step * .3);
        return tracking ? match : null;
    }

    // At a street shared by two floors the best template can alternate.
    // Retain the last confirmed pair for one fresh-frame retry only. Never
    // report this candidate as a fix, even if its XY exactly matches.
    internal static bool OverlappingFloor(Match candidate, WorldPoint projected, double scale) =>
        !SamePositionLayer(candidate.Layer, "City_6104") && candidate.Score >= .62 &&
        Math.Abs(candidate.Scale - scale) <= .01 && candidate.Point.DistanceTo(projected) <= 1.5;

    // The city and outdoor atlas overlap on the same surface. Underground
    // patches can share XY with the surface or another floor but are distinct.
    internal static bool SamePositionLayer(string first, string second) =>
        first == second || (first, second) is ("City_6104", "MapBack_07") or ("MapBack_07", "City_6104");

    // SIFT can recover an unexpected zoom or rotation. Confirm its projected
    // centre against the strongest nearby terrain peak, not global brightness.
    internal bool Plausible(Mat frame, WorldPoint point, double scale, double rotation, long? confirmedAt = null)
    {
        if (scale is not (>= 0.34 and <= MaxScale) || !double.IsFinite(rotation) ||
            Find(frame, point, [scale], rotation, 9, out _, true) is not { } fix || fix.Point.DistanceTo(point) > 2)
            return false;
        if (confirmedAt is long now)
        {
            Interrupt();
            // The independent feature fix has already corroborated this surface.
            // Seed the next frame instead of stopping again for a cold start.
            if (area == "snow" && SamePositionLayer(fix.Layer, "City_6104"))
            {
                pending = fix;
                tracking = true;
                lastScan = now;
            }
        }
        return true;
    }

    internal Match? Find(Mat frame, WorldPoint anchor, IEnumerable<double> scales, double rotation, double radius) =>
        Find(frame, anchor, scales, rotation, radius, out _);

    private Match? Find(Mat frame, WorldPoint anchor, IEnumerable<double> scales, double rotation, double radius, out bool obscured,
        bool surfaceReference = false, bool blocks = false)
    {
        obscured = false;
        EnsureIndex();
        if (index is not { Length: > 0 }) return null;
        double searchRadius = Math.Clamp(radius, 5, 28);
        var candidates = index.Where(p => Covers(p, anchor, searchRadius)).ToArray();
        if (candidates.Length == 0) return null;

        var screen = SeatVision.MiniMap;
        var patch = new Rect(screen.X + (screen.Width - Size) / 2, screen.Y + (screen.Height - Size) / 2, Size, Size);
        if (patch.Right > frame.Width || patch.Bottom > frame.Height) return null;
        using var crop = new Mat(frame, patch);
        using var gray = new Mat();
        using var mask = new Mat(Size, Size, MatType.CV_8UC1, Scalar.Black);
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        CreateMask(crop, gray, mask);
        // On a pale minimap the normal fog mask can remove genuine faint
        // ridges. Recover local contrast while retaining the original icon
        // mask, and demand a stronger, unambiguous match on these frames.
        bool enhanced = Cv2.CountNonZero(mask) < MinimumVisible && SeatNavigation.HasIceContours(frame);
        if (enhanced)
        {
            using var background = new Mat();
            Cv2.GaussianBlur(gray, background, new Size(21,21), 0);
            Cv2.AddWeighted(gray, 3, background, -3, 128, gray);
            mask.SetTo(Scalar.Black);
            CreateMask(crop, gray, mask);
        }
        if (Math.Abs(rotation) > 1.5)
        {
            using var transform = Cv2.GetRotationMatrix2D(new Point2f(Size / 2, Size / 2), -rotation, 1);
            using var rotated = new Mat();
            Cv2.WarpAffine(gray, rotated, transform, gray.Size());
            rotated.CopyTo(gray);
            Cv2.WarpAffine(mask, rotated, transform, mask.Size(), InterpolationFlags.Nearest);
            rotated.CopyTo(mask);
        }
        if (Cv2.CountNonZero(mask) < MinimumVisible)
        {
            obscured = true;
            return null;
        }

        var hits = new List<Match>();
        var templates = new Dictionary<(int Width, int Height), (Mat Data, Mat Mask)>();
        try
        {
            foreach (var source in candidates)
            {
                var layer = GetImage(source);
                if (layer == null) continue;
                foreach (double scale in scales.Distinct())
                {
                    int width = (int)Math.Round(Size * scale * source.ScaleX);
                    int height = (int)Math.Round(Size * scale * source.ScaleY);
                    if (width < 35 || height < 35 || width > 288 || height > 288) continue;
                    if (!templates.TryGetValue((width, height), out var template))
                    {
                        template = PrepareTemplate(gray, mask, new Size(width, height));
                        templates.Add((width, height), template);
                    }
                    if (Search(layer, source, template, anchor, searchRadius, scale, rotation, blocks) is { } hit)
                        hits.Add(hit);
                }
            }
        }
        finally
        {
            foreach (var (data, weights) in templates.Values)
            {
                data.Dispose();
                weights.Dispose();
            }
        }
        if (hits.Count == 0) return null;
        var best = hits.MaxBy(x => x.Score);
        if (enhanced && best.Score < .57) return null;
        // In the old city, the underground tile also contains outdoor streets.
        // Only retain a confirmed surface (or a SIFT reference) when both
        // surface maps agree independently, including with competing peaks.
        if (surfaceReference && area == "snow" && SurfaceConsensus(hits, best) is { } street)
            return street;
        // Acquiring a floor and genuine floor changes still require a clear winner.
        return hits.Any(other => (other.Point.DistanceTo(best.Point) > 6 || !SamePositionLayer(other.Layer, best.Layer)) &&
            best.Score - other.Score < MinGap) ? null : best;
    }

    internal static Match? SurfaceConsensus(List<Match> hits, Match best)
    {
        Match? city = null, atlas = null;
        foreach (var hit in hits)
        {
            if (hit.Point.DistanceTo(best.Point) > 1.5)
            {
                if (best.Score - hit.Score < MinGap) return null;
                continue;
            }
            if (hit.Score < 0.62) continue;
            if (hit.Layer == "City_6104") city = hit;
            if (hit.Layer == "MapBack_07") atlas = hit;
        }
        if (city is not { } a || atlas is not { } b || a.Point.DistanceTo(b.Point) > 1.5) return null;
        var surface = a.Score >= b.Score ? a : b;
        return best.Score - surface.Score <= 0.11 ? surface : null;
    }

    private static bool Covers(PotMinimapPatch patch, WorldPoint anchor, double radius) =>
        anchor.X - radius <= patch.Left && anchor.X + radius >= patch.Left - patch.Width / patch.ScaleX &&
        anchor.Y - radius <= patch.Top && anchor.Y + radius >= patch.Top - patch.Height / patch.ScaleY;

    private static Match? Search(Mat image, PotMinimapPatch source, (Mat Data, Mat Mask) template,
        WorldPoint anchor, double radius, double scale, double rotation, bool blocks)
    {
        var width = template.Data.Width;
        var height = template.Data.Height;
        // At the outdoor zoom, route 10 reaches x=3049 while a full
        // 260 px template only fits up to x=3046. Keep its centre fixed
        // and crop both sides of the affected axis, never pad atlas pixels.
        int EdgeTrim(double centre, int extent, int length, double units)
        {
            double available = Math.Min(centre, extent - centre) - radius * units;
            return Math.Clamp((int)Math.Ceiling(length * 0.5 - available), 0, length / 6);
        }
        int trimX = EdgeTrim((source.Left - anchor.X) * source.ScaleX, image.Width, width, source.ScaleX);
        int trimY = EdgeTrim((source.Top - anchor.Y) * source.ScaleY, image.Height, height, source.ScaleY);
        if (trimX != 0 || trimY != 0)
        {
            var roi = new Rect(trimX, trimY, width - 2 * trimX, height - 2 * trimY);
            using var data = new Mat(template.Data, roi);
            using var mask = new Mat(template.Mask, roi);
            return MatchRegion(image, source, (data, mask), anchor, radius, scale, rotation, blocks);
        }
        return MatchRegion(image, source, template, anchor, radius, scale, rotation, blocks);
    }

    private static Match? MatchRegion(Mat image, PotMinimapPatch source, (Mat Data, Mat Mask) template,
        WorldPoint anchor, double radius, double scale, double rotation, bool blocks)
    {
        var width = template.Data.Width;
        var height = template.Data.Height;
        int x = (int)Math.Round((source.Left - anchor.X) * source.ScaleX - width / 2.0);
        int y = (int)Math.Round((source.Top - anchor.Y) * source.ScaleY - height / 2.0);
        int dx = (int)Math.Ceiling(radius * source.ScaleX);
        int dy = (int)Math.Ceiling(radius * source.ScaleY);
        var lookup = new Rect(x - dx, y - dy, width + 2 * dx, height + 2 * dy)
            .Intersect(new Rect(0, 0, image.Width, image.Height));
        if (lookup.Width < width || lookup.Height < height || Cv2.CountNonZero(template.Mask) < width * height * 0.16)
            return null;
        Cv2.MeanStdDev(template.Data, out _, out var contrast, template.Mask);
        if (contrast.Val0 < 2.0) return null;

        // Only the observed minimap needs filtering every fix. The tile
        // contours are immutable and shared across zoom candidates.
        using var high = new Mat(image, lookup);
        using var scores = new Mat();
        Point blockPeak = default;
        if (blocks)
        {
            if (!MatchBlocks(high, template.Data, template.Mask, scores, out blockPeak)) return null;
        }
        else Cv2.MatchTemplate(high, template.Data, scores, TemplateMatchModes.CCoeffNormed, template.Mask);
        using var valid = new Mat();
        Cv2.InRange(scores, new Scalar(-1.005), new Scalar(1.005), valid);
        // The rectangular OpenCV search contains corners outside the safe radius.
        using var local = new Mat(scores.Rows, scores.Cols, MatType.CV_8UC1, Scalar.Black);
        Cv2.Ellipse(local, new Point(x - lookup.X, y - lookup.Y), new Size(dx, dy),
            0, 0, 360, Scalar.White, -1);
        Cv2.BitwiseAnd(valid, local, valid);
        Cv2.MinMaxLoc(scores, out _, out double best, out _, out var peak, valid);
        if (best < MinScore || !double.IsFinite(best) || blocks && blockPeak != peak) return null;

        // Refine only a unique concave peak, never the match score or its
        // ambiguity margin. A whole atlas pixel can exceed the final tolerance.
        double Refine(int u, int v)
        {
            if (peak.X < u || peak.Y < v || peak.X + u >= scores.Cols || peak.Y + v >= scores.Rows ||
                valid.At<byte>(peak.Y - v, peak.X - u) == 0 || valid.At<byte>(peak.Y + v, peak.X + u) == 0)
                return 0;
            double a = scores.At<float>(peak.Y - v, peak.X - u);
            double b = scores.At<float>(peak.Y + v, peak.X + u);
            return best > a && best > b ? .5 * (b - a) / (2 * best - a - b) : 0;
        }
        var position = new WorldPoint(source.Left - (lookup.X + peak.X + Refine(1, 0) + width / 2.0) / source.ScaleX,
            source.Top - (lookup.Y + peak.Y + Refine(0, 1) + height / 2.0) / source.ScaleY);
        if (position.DistanceTo(anchor) > radius + 0.7) return null;
        Cv2.Circle(valid, peak, (int)Math.Ceiling(6 * Math.Max(source.ScaleX, source.ScaleY)), Scalar.Black, -1);
        Cv2.MinMaxLoc(scores, out _, out double competitor, out _, out _, valid);
        return best - competitor >= MinGap ? new Match(position, scale, rotation, source.Layer, best) : null;
    }

    private const int MinimumVisible = (int)(Math.PI * 73 * 73 * 0.25);

    private static void CreateMask(Mat crop, Mat gray, Mat mask)
    {
        Cv2.Circle(mask, new Point(Size / 2, Size / 2), Size / 2 - 5, Scalar.White, -1);
        Cv2.Circle(mask, new Point(Size / 2, Size / 2), 13, Scalar.Black, -1);
        using var icons = new Mat();
        using var hsv = new Mat();
        using var saturated = new Mat();
        Cv2.InRange(crop, Scalar.All(244), Scalar.All(255), icons);
        Cv2.CvtColor(crop, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(0, 185, 150), new Scalar(179, 255, 255), saturated);
        Cv2.BitwiseOr(icons, saturated, icons);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
        Cv2.Dilate(icons, icons, kernel);
        Cv2.BitwiseNot(icons, icons);
        using var visible = new Mat();
        Cv2.BitwiseAnd(mask, icons, visible);
        if (Cv2.CountNonZero(visible) < MinimumVisible)
        {
            // Recover broad pale snowfields only on a low-coverage retry. The opening
            // excludes individual bright flakes and icons, and leaves clipped whites out.
            using var pale = new Mat();
            using var broad = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(15, 15));
            Cv2.InRange(crop, Scalar.All(185), Scalar.All(250), pale);
            Cv2.MorphologyEx(pale, pale, MorphTypes.Open, broad);
            Cv2.Erode(pale, pale, kernel);
            Cv2.BitwiseOr(icons, pale, icons);
        }
        Cv2.BitwiseAnd(mask, icons, mask);

        // The moving veil is blue-white, often well below clipping. Suppress only
        // bright areas with little local contrast, retaining visible roads on snow.
        using var pixels = new Mat();
        using var mean = new Mat();
        using var variance = new Mat();
        gray.ConvertTo(pixels, MatType.CV_32FC1);
        var tile = new Size(15, 15);
        Cv2.Blur(pixels, mean, tile);
        Cv2.Multiply(pixels, pixels, pixels);
        Cv2.Blur(pixels, variance, tile);
        Cv2.Multiply(mean, mean, mean);
        Cv2.Subtract(variance, mean, variance);
        Cv2.InRange(variance, Scalar.All(-1), Scalar.All(36), visible);
        using var paleRegions = new Mat();
        Cv2.InRange(gray, Scalar.All(155), Scalar.All(255), paleRegions);
        Cv2.BitwiseAnd(visible, paleRegions, visible);
        mask.SetTo(Scalar.Black, visible);
    }

    internal static (Mat Data, Mat Mask) PrepareTemplate(Mat gray, Mat mask, Size size)
    {
        using var resized = new Mat();
        using var excluded = new Mat();
        var filtered = new Mat();
        Cv2.Resize(gray, resized, size, interpolation: InterpolationFlags.Area);
        Cv2.Resize(mask, filtered, size, interpolation: InterpolationFlags.Area);
        Cv2.Compare(filtered, Scalar.All(255), filtered, CmpType.EQ);
        Cv2.BitwiseNot(filtered, excluded);
        resized.SetTo(Cv2.Mean(resized, filtered), excluded);
        using var erode = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
        Cv2.Erode(filtered, filtered, erode);
        return (HighPass(resized), filtered);
    }

    internal static Mat HighPass(Mat image)
    {
        using var smooth = new Mat();
        var result = new Mat();
        image.ConvertTo(result, MatType.CV_32FC1);
        Cv2.GaussianBlur(result, smooth, new Size(9, 9), 0);
        Cv2.Subtract(result, smooth, result);
        return result;
    }

    private void EnsureIndex()
    {
        if (index != null) return;
        index = [];
        var path = Path.Combine(assets, "Assets/Map/Teyvat", PotMinimapPatch.FileName);
        if (!ExecutionData.HasMaps && !File.Exists(path)) return;
        try
        {
            archive = new ZipArchive(new MemoryStream(ExecutionData.MapBytes(path), false), ZipArchiveMode.Read);
            if (archive.Entries.Count is < 4 or > 13 ||
                archive.GetEntry(PotMinimapPatch.IndexName) is not { Length: <= 16_384 } entry) return;
            using var stream = entry.Open();
            var patches = JsonSerializer.Deserialize<PotMinimapPatch[]>(stream);
            if (patches is not { Length: >= 3 and <= 12 } || patches.Length + 1 != archive.Entries.Count ||
                patches.Where((p, i) => p.Image != $"patch{i}.png").Any() ||
                patches.Any(p => !double.IsFinite(p.Left) || !double.IsFinite(p.Top) ||
                    p.ScaleX is < 0.85 or > 1.4 || p.ScaleY is < 0.85 or > 1.4 ||
                    p.Width is < 74 or > 1200 || p.Height is < 74 or > 1200) ||
                patches.Sum(p => p.Width * p.Height) > 3_000_000)
                return;
            index = patches.Where(p => p.Area == area).ToArray();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            archive?.Dispose();
            archive = null;
        }
    }

    private Mat? GetImage(PotMinimapPatch patch)
    {
        if (loaded.TryGetValue(patch.Image, out var image)) return image;
        if (archive?.GetEntry(patch.Image) is not { Length: > 0 and <= 1_500_000 } entry) return null;
        using var data = new MemoryStream((int)entry.Length);
        using var stream = entry.Open();
        stream.CopyTo(data);
        image = Cv2.ImDecode(data.ToArray(), ImreadModes.Grayscale);
        if (image.Empty() || image.Width != patch.Width || image.Height != patch.Height)
        {
            image.Dispose();
            return null;
        }
        using (image)
        {
            var contours = HighPass(image);
            loaded.Add(patch.Image, contours);
            return contours;
        }
    }

    public void Dispose()
    {
        foreach (var image in loaded.Values) image.Dispose();
        loaded.Clear();
        archive?.Dispose();
        archive = null;
    }
}
