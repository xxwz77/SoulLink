using System.Text.Json;
using OpenCvSharp;
using static SoulLink.CoopSeat.TeleportTiming;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    internal readonly record struct MapRoute(string? Region, int Travel, int Final, int Pans, int Zooms,
        bool Secondary, double EstimatedMs, int PrimaryLimit, int MaxClick, bool Wide = false)
    {
        internal bool SwitchRegion => Region != null;
    }

    // A typed selection can distinguish a statue from a waypoint. Different
    // floors, regions or labels alone do not disambiguate two identical icons.
    private readonly record struct ClickLimits(int Primary, int Secondary);
    private static readonly WorldPoint[] TightPins =
    [
        new(-796.32, 1037.22), new(1184.09, 622.63), new(3383.84, 2692.99),
        new(-2469.92, 4300.78), new(3887.81, 1235.82), new(2777.39, 1525.53),
        new(9605.335, -1852.241), new(828.93, -582.76), new(522.56, 528.84),
        new(117.9796, 2651.545), new(131.9534, 2651.928), new(-825.87, 1039.45),
        new(-4378.864, -2501.427), new(-4404.72, -2485.26), new(9691.779, -1624.362),
        new(9709.071, -1649.9), new(9724.226, 5445.849), new(9715.974, 5480.602),
        new(9643.603, -1857.9)
    ];

    private readonly record struct AdjacentPin(WorldPoint Position, double Limit);
    private AdjacentPin[]? _customPins;

    // Optional data only. A damaged file must not disable the built-in rules.
    private static AdjacentPin[] ReadAdjacentPins(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return [];
        try
        {
            var path = Path.Combine(root, "User", "PluginData", "gemini_teleport", "special_adjacent_tp_points.json");
            if (!File.Exists(path)) return [];
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length is <= 0 or > 262144) return [];
            byte[] bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            return ParseAdjacentPins(bytes.AsSpan().StartsWith("\uFEFF"u8) ? bytes.AsMemory(3) : bytes);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private static AdjacentPin[] ParseAdjacentPins(ReadOnlyMemory<byte> bytes)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var pins = new List<AdjacentPin>();
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            double? Number(string name) => entry.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double v) && double.IsFinite(v) ? v : null;
            if (Number("x") is double x && Number("y") is double y)
                pins.Add(new(new(x, y), Math.Clamp(Number("zoom") ?? 1.5, 1, 6)));
        }
        return pins.ToArray();
    }

    private static ClickLimits Limits(SeatTeleportPoint point, IReadOnlyList<SeatTeleportPoint> points, int retry,
        AdjacentPin[]? customPins = null) => Limits(point, points, retry, customPins, out _);

    private static ClickLimits Limits(SeatTeleportPoint point, IReadOnlyList<SeatTeleportPoint> points, int retry,
        AdjacentPin[]? customPins, out double clearance)
    {
        double visible = Math.Min(MaxZoomLevel, point.Type == "Goddess" ? 6 : 4.4);
        double nearest = double.PositiveInfinity, identical = double.PositiveInfinity;
        bool found = false;
        foreach (var other in points)
        {
            if (!found && other == point) { found = true; continue; }
            double distance = point.Marker.DistanceTo(other.Marker);
            nearest = Math.Min(nearest, distance);
            if (point.Type == other.Type) identical = Math.Min(identical, distance);
        }

        clearance = found ? nearest : 0;
        double single = Math.Clamp(Math.Max(MinZoomLevel, nearest / 30), 1, visible);
        if (TightPins.Any(p => p.DistanceTo(point.Marker) <= 50)) single = Math.Min(single, 1.5);
        else if (customPins != null)
        {
            foreach (var pin in customPins)
            {
                if (pin.Position.DistanceTo(point.Marker) > 50) continue;
                single = Math.Min(single, pin.Limit);
                break;
            }
        }
        if (retry >= 2) single = Math.Min(single, 2);
        int primary = MapZoom.SliderY(single);
        if (point.Layer != null) return new(Math.Min(510, primary), 0);
        if (!found || retry > 0 || point.Type is not ("TeleportWaypoint" or "Goddess")) return new(primary, 0);
        double chooser = Math.Clamp(Math.Max(MinZoomLevel, identical / 30), 1, visible);
        return new(primary, chooser > single + MapZoom.Precision ? MapZoom.SliderY(chooser) : 0);
    }

    internal MapRoute PlanRoute(MapTransform? view, SeatTeleportPoint point, int slider, bool allowSwitch = true,
        WorldPoint? assumedCenter = null, Mat? frame = null, WorldPoint? player = null, int retry = 0)
    {
        var limits = Limits(point, Destinations.Points, retry, _customPins ??= ReadAdjacentPins(bgiRoot), out double clearance);
        return ChooseRoute(view, assumedCenter, point.Marker, slider, limits, point.Layer != null, point.Country,
            allowSwitch, null, TeleportSafeArea.Detect(frame), player, _zoom.Step, ViewportFeatures, clearance);
    }

    // All costs are milliseconds. Keep profile-dependent components separate
    // from the measured fixed overhead (GeminiTeleport cost model v7).
    private static double ZoomCost(int from, int to, double step)
    {
        double delta = Math.Abs(MapZoom.Level(from) - MapZoom.Level(to));
        if (delta <= MapZoom.Precision) return 0;
        int count = MapZoom.WheelCount(delta, step);
        if (count > 0)
            return Math.Max(20, CostZoomWheelBaseMs + WheelPreScrollDelayMs - 10 + WheelSettleMs - 75)
                 + count * (WheelNotchIntervalMs + 1);
        return Math.Max(30, CostZoomSliderBaseMs + 4 * (OperationStepDelayMs - 25) + SliderPostMoveSettleMs - 15
            + (SliderZoomStableTimeoutLongMs - 300) / 2d);
    }

    private static double PanCost(int count, double average)
    {
        double fixedMs = Math.Max(40, CostDragFixedMs + 2 * (DragPreHoldMs - 25) + DragStep0HoldMs - 35 + DragMinBrakeHoldMs - 100);
        double steps = Math.Clamp(average / 40, 3, 40);
        return count * (fixedMs + steps * (DragStepIntervalMs + 2) * CostDragMsPer100Px / 10) + (count - 1) * (CostLocalLocateMs + 35);
    }

    private static double RegionCost => Math.Max(50, CostSwitchAreaMs + TeyvatDragReadyAfterClickMs - 535 +
        AreaDrawerOpenInitialDelayMs - 110 + AreaDrawerCloseInitialDelayMs - 95 +
        2 * (ClickPreDownMs + ClickHoldMs - 26));
    private static double ChooserCost => Math.Max(50, CostSecondarySelectMs + OptionListPopupDelayMs - 270 +
        OptionListClickPreDownMs + ClickHoldMs - 55);

    private static MapRoute ChooseRoute(MapTransform? view, WorldPoint? assumed, WorldPoint target, int slider,
        ClickLimits limits, bool layered, string? country, bool allowSwitch, WorldPoint? onlyRegion,
        TeleportSafeArea? area, WorldPoint? player, double step, Func<WorldPoint, int, int?>? features, double clearance = 0)
    {
        if (slider is < 464 or > 616 || !Finite(target)) throw new NavigationFailure("地图缩放或目标坐标无效");
        MapRoute? best = null;
        if (view is { } fix && SeatMapDrag.ScaleMatches(fix, slider))
            Start(SeatMapDrag.Position(fix), null, .25 / fix.Scale / SeatMapDrag.PixelsPerUnit(slider));
        else if (assumed is { } center) Start(center, null, 1);
        if (allowSwitch && (best == null || best.Value.EstimatedMs > CostLocalLocateMs))
        {
            if (onlyRegion is { } one) Start(one, country ?? "", 1);
            else foreach (var region in SeatMapDrag.Regions)
                Start(region.Value.Center, region.Key, 1);
        }
        return best ?? throw new NavigationFailure("没有可验证的地图起点或目标超出安全拖动范围") { ReasonCode = "map-reacquire" };

        void Start(WorldPoint origin, string? region, double calibration)
        {
            if (!Finite(origin)) return;
            double change = region == null ? 0 : RegionCost;
            double overlap = Math.Min(.55 * change, Math.Max(0, TeyvatDragReadyAfterClickMs - TeyvatDirectClickOrZoomReadyAfterClickMs));
            var occlusions = region == null ? area : null;

            Evaluate(limits.Primary, false);
            if (limits.Secondary > limits.Primary) Evaluate(limits.Secondary, true);

            void Evaluate(int limit, bool secondary)
            {
                double prefix = change + (secondary ? ChooserCost : 0);
                if (best is { } current && prefix - overlap >= current.EstimatedMs) return;
                // Stay at the measured zoom, zoom only once to the click limit,
                // or use the widest travel view and restore detail afterwards.
                // Keep the nominal layered click ceiling exact even when
                // the measured thumb is already within one-pixel tolerance.
                Try(slider, layered ? Math.Min(slider, limit) :
                    MapZoom.Level(slider) <= MapZoom.Level(limit) + MapZoom.Precision ? slider : limit);
                if (Math.Abs(MapZoom.Level(slider) - MapZoom.Level(limit)) > MapZoom.Precision)
                    Try(limit, limit);
                if (MapZoom.Level(limit) < MaxZoomLevel - .25 && MapZoom.Level(slider) < MaxZoomLevel - MapZoom.Precision)
                    Try(MapZoom.SliderY(MaxZoomLevel), limit);
                if (layered && best is { Pans: > 1 } local && local.Region == region)
                {
                    // FocusMove advances at most 80% of the ray. Try the first
                    // reachable zoom setting that fits this stroke even at
                    // 92% response and the near end of the accepted zoom band.
                    int Strokes(int y, double gain)
                    {
                        double scale = .8 * SeatMapDrag.PixelsPerUnit(y) * calibration / gain;
                        return SeatMapDrag.EstimateSegments((target.X - origin.X) * scale,
                            (target.Y - origin.Y) * scale, y).Segments;
                    }
                    if (Strokes(slider, 1) > 1)
                    {
                        double increment = Math.Clamp(step, .02, .25);
                        int ticks = (int)Math.Ceiling((MaxZoomLevel - MapZoom.Level(slider)) / increment);
                        for (int i = 1; i <= ticks; i++)
                        {
                            double level = MapZoom.Level(slider) + i * increment;
                            if (level >= MaxZoomLevel) break;
                            int y = MapZoom.SliderY(level);
                            int near = MapZoom.SliderY(MapZoom.Level(y) - (MapZoom.WheelCount(level - MapZoom.Level(slider), step) > 0
                                ? MapZoom.WheelTolerance : MapZoom.SliderTolerance));
                            if (Strokes(near, .92) != 1) continue;
                            Try(y, limit, focusStroke: true);
                            break;
                        }
                    }
                }

                void Try(int travel, int final, bool focusStroke = false)
                {
                    bool before = travel != slider, after = travel != final && (!layered || !MapZoom.Reached(travel, final));
                    double pre = before ? ZoomCost(slider, travel, step) : 0;
                    double post = after ? ZoomCost(travel, final, step) : 0;
                    if (!double.IsFinite(pre) || !double.IsFinite(post)) return;
                    double scale = SeatMapDrag.PixelsPerUnit(final) * calibration;
                    double x = 960 - (target.X - origin.X) * scale;
                    double y = 540 - (target.Y - origin.Y) * scale;
                    bool wide = !layered && !secondary && clearance * scale > 60;
                    bool direct = onlyRegion == null ? TeleportSafeArea.CanInspect(x, y, country, wide: wide) : Safe(x, y);
                    if (layered) direct &= Math.Abs(x - 960) <= 290 && Math.Abs(y - 540) <= 210;
                    if (direct && occlusions?.Blocked(x, y) != true &&
                        !(player is { } p && TeleportSafeArea.PlayerBlocks(p, origin, scale, x, y)))
                    {
                        // No reason to visit an intermediate zoom for a stationary click.
                        if (!after) Submit(0, pre + CostLocalLocateMs - overlap);
                        return;
                    }

                    // Zooming in first only makes the same drag longer.
                    if (before && travel < slider) return;
                    double travelScale = SeatMapDrag.PixelsPerUnit(travel) * calibration;
                    double dx = (target.X - origin.X) * travelScale, dy = (target.Y - origin.Y) * travelScale;
                    double length = double.Hypot(dx, dy);
                    if (length <= 5 || !double.IsFinite(length)) return;
                    if (best is { } fastest && prefix + pre - Math.Min(pre, overlap) + post >= fastest.EstimatedMs) return;
                    double safeOffset = layered ? 0 : TeleportSafeArea.DragOffset(dx, dy, travel, final, country, occlusions, 90, wide);
                    var (reserve, keypoints) = SeatMapDrag.SelectLandingOffset(origin, target, travel, length, safeOffset, features);
                    double penalty = keypoints switch { < 160 => 1200, < 260 => 600, _ => 0 };
                    // Charge the intermediate setting for its single requested
                    // focus stroke. The final focus check can still require a
                    // second gesture, which invalidates that saving.
                    double fraction = focusStroke ? .8 : 1 - reserve / length;
                    var (count, average) = SeatMapDrag.EstimateSegments(dx * fraction, dy * fraction, travel);
                    // Gesture lengths are capped at 80% of the remaining ray
                    // so a +25% response cannot overshoot. Compare the predicted
                    // residual in FINAL pixels against the real clickable area.
                    if (count == 1 && onlyRegion == null)
                    {
                        bool Reaches(double response)
                        {
                            double left = (1 - Math.Min(.8, fraction) * response) * scale / travelScale;
                            double u = 960 - dx * left, v = 540 - dy * left;
                            return TeleportSafeArea.CanInspect(u, v, country, after ? 10 : 0, wide) &&
                                (!layered || Math.Abs(u - 960) <= 290 && Math.Abs(v - 540) <= 210);
                        }
                        if (!Reaches(1))
                        {
                            count++;
                            average = SeatMapDrag.Lead + (average - SeatMapDrag.Lead) / 2;
                        }
                        else if (!Reaches(.92)) penalty += .45 * CostDragFixedMs;
                    }
                    if (focusStroke && best is { } existing && count >= existing.Pans) return;
                    // Leave one stroke for correction even at 8% input loss.
                    if (count is < 1 or > 7 || count == 7 &&
                        SeatMapDrag.EstimateSegments(dx * fraction / .92, dy * fraction / .92, travel).Segments > 7)
                        return;
                    // A multi-stroke route must register its first viewport,
                    // not just its final one. Estimate the clipped gesture and
                    // sample within the 423x217 mask of the 480x270 overview.
                    if (count > 1 && features != null)
                    {
                        double capacity = length / Math.Max(Math.Abs(dx) / SeatMapDrag.MaxX, Math.Abs(dy) / SeatMapDrag.MaxY);
                        double reach = (capacity - SeatMapDrag.Lead) * SeatMapDrag.DefaultSlope(travel);
                        double part = Math.Min(Math.Min(.8, fraction), reach / length);
                        if (part > 0 && part < 1)
                        {
                            var first = new WorldPoint(origin.X + part * (target.X - origin.X),
                                origin.Y + part * (target.Y - origin.Y));
                            int inner = MapZoom.SliderY(.79 * MapZoom.Level(travel) / calibration);
                            penalty += features(first, inner) switch { < 160 => 1200, < 260 => 600, _ => 0 };
                        }
                    }
                    double drag = PanCost(count, average) + penalty;
                    Submit(count, pre - Math.Min(pre, overlap) + drag + post + (after ? CostLocalLocateMs : 0));

                    void Submit(int count, double cost)
                    {
                        cost += prefix;
                        if (best is { } previous && cost >= previous.EstimatedMs) return;
                        best = new(region, travel, final, count, (before ? 1 : 0) + (after ? 1 : 0),
                            secondary, cost, limits.Primary, limit, wide);
                    }
                }
            }
        }
    }

    private static bool Finite(WorldPoint p) => double.IsFinite(p.X) && double.IsFinite(p.Y);

    // Registration and floor templates use a stricter crop than direct click.
    private static bool Safe(double x, double y, double inset = 0) =>
        x >= 135 + inset && x <= 1370 - inset && y >= 150 + inset && y <= 935 - inset &&
        (x >= 430 + inset || y >= 475 + inset);

    internal static bool SafeClick(Mat frame, Point click, string? country = "至冬", bool wide = false) =>
        TeleportSafeArea.CanInspect(click.X, click.Y, country, wide: wide) && TeleportSafeArea.Valid(frame) &&
        (!TeleportSafeArea.NeedsScan(click.X, click.Y) || TeleportSafeArea.Detect(frame)?.Blocked(click.X, click.Y) == false);

    internal static int[] SelectionZooms(int slider, bool layered, int final, int primaryLimit)
    {
        int limit = layered ? Math.Min(510, primaryLimit) : primaryLimit;
        int[] options = [final, limit, 532, 510, 490, MapZoom.SliderY(2), 468];
        return options.Where((z, i) => i == 0 || z <= limit).Distinct().ToArray();
    }

    internal static bool WithinLayerFocus(Point marker) =>
        Math.Abs(marker.X - 960) <= 290 && Math.Abs(marker.Y - 540) <= 210;

    internal static bool CanSelect(MapTransform map, WorldPoint target, int slider, int final, string? country = "至冬", bool wide = false)
    {
        if (slider is < 464 or > 616 || MapZoom.Level(slider) > MapZoom.Level(final) + MapZoom.Precision || !SeatMapDrag.ScaleMatches(map, slider)) return false;
        var marker = map.ToScreen(SeatMapFeatures.ImagePoint(target, 256));
        return TeleportSafeArea.CanInspect(marker.X, marker.Y, country, wide: wide);
    }

    internal static bool FitsAfterZoom(MapTransform map, WorldPoint target, int slider, int final, string? country = "至冬", bool wide = false)
    {
        if (!SeatMapDrag.ScaleMatches(map, slider)) return false;
        var marker = map.ToScreen(SeatMapFeatures.ImagePoint(target, 256));
        double ratio = SeatMapDrag.PixelsPerUnit(final) / SeatMapDrag.PixelsPerUnit(slider);
        return TeleportSafeArea.CanInspect(960 + (marker.X - 960) * ratio, 540 + (marker.Y - 540) * ratio, country, 10, wide);
    }

    // Offline map probes supply only a marker and a single region, without a
    // typed destination or catalog. Keep their conservative click limits.
    internal static int[] SelectionZooms(int slider, bool layered) =>
        layered && slider > 518 ? [510, 490, 532, slider] :
        slider <= 545 ? [slider, 510, 490, 532] : [slider, 532, 510, 490];

    internal static bool CanSelect(MapTransform map, WorldPoint target, int slider)
    {
        if (slider is < 464 or > 545 || !SeatMapDrag.ScaleMatches(map, slider)) return false;
        var marker = map.ToScreen(SeatMapFeatures.ImagePoint(target, 256));
        return Safe(marker.X, marker.Y);
    }

    internal static bool FitsAfterZoom(MapTransform map, WorldPoint target, int slider)
    {
        var marker = map.ToScreen(SeatMapFeatures.ImagePoint(target, 256));
        double ratio = SeatMapDrag.PixelsPerUnit(532) / SeatMapDrag.PixelsPerUnit(slider);
        return Safe(960 + (marker.X - 960) * ratio, 540 + (marker.Y - 540) * ratio, 35);
    }

    internal readonly record struct MapPlan(bool SwitchRegion, int Travel, int Pans = 0, int Zooms = 0);

    internal static bool PreferRegion(WorldPoint? player, WorldPoint target, WorldPoint region, int slider, bool layered)
    {
        if (player is not { } at || !Finite(at)) return false;
        return ChooseRoute(null, at, target, slider, new(layered ? 510 : 532, 0), layered,
            null, true, region, null, at, MapZoom.InitialStep, null).SwitchRegion;
    }

    internal static MapPlan Plan(MapTransform? view, WorldPoint target, WorldPoint region, int slider,
        bool allowSwitch = true, bool layered = false)
    {
        if (view is { } map && SeatMapDrag.ScaleMatches(map, slider))
        {
            if (CanSelect(map, target, slider) && (!layered || slider <= 518 &&
                WithinLayerFocus(map.ToScreen(SeatMapFeatures.ImagePoint(target, 256))))) return new(false, slider);
            if (!layered && !ZoomReached(slider, 532) && FitsAfterZoom(map, target, slider)) return new(false, 532, Zooms: 1);
        }
        var route = ChooseRoute(view, null, target, slider, new(layered ? 510 : 532, 0), layered,
            null, allowSwitch, region, null, null, MapZoom.InitialStep, null);
        return new(route.SwitchRegion, route.Travel, route.Pans, route.Zooms);
    }
}
