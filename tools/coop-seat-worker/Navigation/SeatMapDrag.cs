using OpenCvSharp;

namespace SoulLink.CoopSeat;

// GeminiTeleport (356aeaeb) calibrations for the 1920x1080 Teyvat canvas.
// A prediction can guide a gesture. Selection always requires a measured map.
internal sealed partial class SeatMapDrag(WorldPoint center)
{
    internal static readonly IReadOnlyDictionary<string, (string Template, WorldPoint Center)> Regions =
        new Dictionary<string, (string, WorldPoint)>(StringComparer.Ordinal)
        {
            ["蒙德"] = ("mengde", new(-876.53, 2277.53)), ["璃月"] = ("liyue", new(270.11, -665.78)),
            ["稻妻"] = ("daozhi", new(-4400.35, -3050.01)), ["须弥"] = ("xumi", new(2876.45, -374.13)),
            ["枫丹"] = ("fengdan", new(4514.59, 3630.81)), ["纳塔"] = ("nata", new(8973.89, -1879.04)),
            ["挪德卡莱"] = ("nuodekalai", new(9451.96, 1661.70)), ["至冬"] = ("zhidong", new(6754.45, 9480.74))
        };

    internal WorldPoint Center { get; private set; } = center;
    internal int BlindSteps { get; private set; }
    internal bool RetryGesture => _noMovement == 1;
    internal bool Stalled => _noMovement >= 2;
    internal bool LostProjection { get; private set; }

    // Reserve the full accumulated uncertainty from the last fix, not just
    // the last gesture. An unmeasured sweep cannot authorize a click.
    internal (int X, int Y)? LimitBlind((int X, int Y) pan, WorldPoint target, int slider)
    {
        var origin = BlindSteps == 0 ? Center : _blindOrigin;
        double scale = Scale(slider);
        int Limit(int delta, double from, double now, double end)
        {
            double room = (from + .8 * (end-from) - now) * scale;
            if (delta == 0 || delta * room <= 0) return 0;
            return Math.Sign(delta) * (int)Math.Min(Math.Abs(delta), Math.Abs(room));
        }
        var result = (Limit(pan.X, origin.X, Center.X, target.X), Limit(pan.Y, origin.Y, Center.Y, target.Y));
        return result == (0,0) ? null : result;
    }

    internal NavigationFailure Lost()
    {
        LostProjection = true;
        return new NavigationFailure("无法核实地图移动方向，停止推算拖动");
    }
    private int _fixedSlider;
    private double _fixedScale;
    private int _noMovement;
    private readonly List<Point> _failedStarts = [];
    private int _confirmedPans;
    private Stroke? _stroke;
    private WorldPoint _blindOrigin;
    private double _blindDistance;

    // Cursor displacement after vision has chosen a clear start and shortened the
    // run. A blind prediction, a retry using different input, or a zoom change cannot
    // supply two comparable measurements for calibration.
    private readonly record struct Stroke(Point Start, int X, int Y, int Slider, bool FromFix);
    internal double Scale(int slider) =>
        _fixedScale > 0 && slider == _fixedSlider ? _fixedScale : PixelsPerUnit(slider);

    internal bool AllowsStart(int x, int y) =>
        !_failedStarts.Exists(p => Math.Abs(x - p.X) < 84 && Math.Abs(y - p.Y) < 84);

    internal static double ZoomLevel(int sliderY)
    {
        if (sliderY is < 464 or > 616)
            throw new InvalidOperationException("缩放滑块超出已知范围。");
        return MapZoom.Level(sliderY);
    }

    internal static double PixelsPerUnit(int sliderY) => 2.3386 / ZoomLevel(sliderY);

    internal static WorldPoint Position(MapTransform map) =>
        SeatMapFeatures.WorldPosition(map.ToMap(960, 540), 256);

    internal static bool ScaleMatches(MapTransform map, int sliderY) =>
        double.IsFinite(map.X) && double.IsFinite(map.Y) &&
        0.25 / map.Scale / PixelsPerUnit(sliderY) is >= 0.82 and <= 1.18;

    internal bool Observe(MapTransform map, int sliderY, WorldPoint target)
    {
        if (!ScaleMatches(map, sliderY)) return false;
        var observed = Position(map);
        var scale = 0.25 / map.Scale;
        if (!double.IsFinite(observed.X) || !double.IsFinite(observed.Y)) return false;
        bool aligned = false;
        if (BlindSteps == 1 && (_stroke == null || _stroke is { FromFix: true } sent && sent.Slider == sliderY))
        {
            var from = _blindOrigin;
            double predicted = from.DistanceTo(Center);
            double actual = from.DistanceTo(observed);
            // Compare long sweeps against the cursor travel before compensation.
            double raw = _stroke is { } input ? double.Hypot(input.X, input.Y) / _fixedScale : predicted;
            if (actual * scale < Math.Min(25, predicted * scale * .4) ||
                raw > 180 && actual < 35 || raw > 600 && actual < Math.Min(120, raw * .05))
            {
                if (_stroke is { } missed) _failedStarts.Add(missed.Start);
                if (++_noMovement >= 2)
                    throw new NavigationFailure("连续两次拖动后地图未移动");
                Adopt(observed, scale, sliderY);
                return true;
            }
            if (predicted * scale > 120 || _stroke is not null && predicted > 0 && actual > 0)
            {
                double ratio = actual / predicted;
                double dot = (Center.X - from.X) * (observed.X - from.X) + (Center.Y - from.Y) * (observed.Y - from.Y);
                aligned = dot > 0.97 * actual * predicted && ratio is > 0.55 and < 1.8;
                // Even near the target a one-frame reversal or implausible jump
                // must go through the caller's second, independent map fix.
                if (_stroke != null && (dot <= 0 || ratio > 1.8 ||
                    observed.DistanceTo(Center) > Math.Max(350, raw * .45) ||
                    raw > 600 && (actual > raw * 1.25 || actual > 120 && dot < .65 * actual * predicted)))
                    return false;
                if (dot >= .88 * actual * predicted && !RetryGesture && _stroke is { } stroke &&
                    (aligned || observed.DistanceTo(Center) * scale <= 350 || observed.DistanceTo(target) * scale <= 210))
                    Learn(stroke, actual, scale);
            }
        }
        if (!aligned && observed.DistanceTo(Center) * scale > 220 + 130 * BlindSteps &&
            observed.DistanceTo(target) * scale > 210) return false;
        if (BlindSteps > 0)
        {
            _noMovement = 0;
            _failedStarts.Clear();
            _confirmedPans++;
        }

        Adopt(observed, scale, sliderY);
        return true;
    }

    internal bool ConfirmReacquisition(MapTransform first, MapTransform second, int sliderY)
    {
        if (BlindSteps == 0 || !ScaleMatches(first, sliderY) || !ScaleMatches(second, sliderY))
            return false;
        var candidate = Position(first);
        var observed = Position(second);
        double scale = 0.25 / second.Scale;
        if (!double.IsFinite(candidate.DistanceTo(observed)) || Math.Abs(first.Scale / second.Scale - 1) > .02 ||
            candidate.DistanceTo(observed) * scale > 16 ||
            _blindOrigin.DistanceTo(observed) > _blindDistance * 2.0 + 160 / scale)
            return false;
        double predictedX = Center.X - _blindOrigin.X, predictedY = Center.Y - _blindOrigin.Y;
        double actualX = observed.X - _blindOrigin.X, actualY = observed.Y - _blindOrigin.Y;
        double predicted = double.Hypot(predictedX, predictedY);
        if (predicted * scale > 100 &&
            (actualX * predictedX + actualY * predictedY) / predicted * scale < -115)
            return false;
        _noMovement = 0;
        _failedStarts.Clear();
        _confirmedPans++;
        Adopt(observed, scale, sliderY);
        return true;
    }

    private void Adopt(WorldPoint observed, double scale, int sliderY)
    {
        Center = observed;
        _fixedScale = scale;
        _fixedSlider = sliderY;
        BlindSteps = 0;
        _stroke = null;
    }

    // A 2px edge anchor and 22px release inset keep the whole gesture inside
    // the bound client. Fit both axes with one factor to preserve direction.
    internal const int MaxX = 1896, MaxY = 1056;
    internal const int Lead = 63;
    internal static bool HighZoom(int slider) => ZoomLevel(slider) >= 5.2;
    internal static double DefaultSlope(int slider) => HighZoom(slider) ? 1 : .94;
    private readonly double?[] _measuredSlopes = new double?[2];
    private double Gain(int slider) => _measuredSlopes[HighZoom(slider) ? 1 : 0] ?? DefaultSlope(slider);

    private static double LongestRun(double x, double y) =>
        double.Hypot(x, y) / Math.Max(Math.Abs(x) / MaxX, Math.Abs(y) / MaxY);

    internal static (int Segments, double Average) EstimateSegments(double dx, double dy, int slider)
    {
        var distance = double.Hypot(dx, dy);
        if (!double.IsFinite(distance) || distance <= 5) return default;
        double slope = DefaultSlope(slider);
        double capacity = Math.Max(200, (.98 * LongestRun(dx, dy) - Lead) * slope);
        int count = Math.Max(1, (int)Math.Ceiling(distance / capacity));
        return (count, Lead + distance / (slope * count));
    }

    private static (int X, int Y) Fit(double x, double y, double factor)
    {
        factor = Math.Min(factor, Math.Min(MaxX / Math.Abs(x), MaxY / Math.Abs(y)));
        return ((int)Math.Round(x * factor), (int)Math.Round(y * factor));
    }

    internal static (int X, int Y) Estimate(double x, double y, int slider, bool measured)
    {
        if (measured) return Landing(x, y, slider, 532, null, null, DefaultSlope(slider), true);
        // Keep a shorter stride in terrain with no measured pose.
        int count = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(x) / 1180, Math.Abs(y) / 680)));
        return Fit(x, y, 1d / count);
    }

    // Compare the same candidate viewports in route costing and live gestures.
    // A missing feature index gives no reason to change a safe landing.
    internal static (double Offset, int? Keypoints) SelectLandingOffset(WorldPoint origin, WorldPoint target,
        int slider, double distance, double reserve, Func<WorldPoint, int, int?>? features)
    {
        if (features == null) return (reserve, null);
        int? Count(double offset)
        {
            double ratio = offset / distance;
            return features(new(target.X - (target.X - origin.X) * ratio,
                target.Y - (target.Y - origin.Y) * ratio), slider);
        }

        int? initial = Count(reserve);
        if (reserve <= 0 || initial is null or >= 260) return (reserve, initial);
        for (int divisor = 2; divisor <= 4; divisor *= 2)
        {
            double offset = reserve / divisor;
            if (Count(offset) is int count && count >= 260) return (offset, count);
        }
        return (0, Count(0));
    }

    private static (int X, int Y) Landing(double x, double y, int slider, int final, string? country,
        TeleportSafeArea? area, double slope, bool first, bool wide = false,
        WorldPoint origin = default, WorldPoint target = default, Func<WorldPoint, int, int?>? features = null)
    {
        double distance = double.Hypot(x, y);
        if (distance <= 240) return FocusMove(x, y);
        double available = .96 * LongestRun(x, y);
        double Reserve(double margin) => TeleportSafeArea.DragOffset(x, y, slider, final, country, area, margin, wide);
        double offset = first ? Reserve(165) : 0;
        if (Math.Max(120, distance - offset) / slope + Lead > available)
            offset = Reserve(first ? 90 : 140);
        if (offset <= 40 || distance - offset < 120) return FocusMove(x, y);
        offset = SelectLandingOffset(origin, target, slider, distance, offset, features).Offset;
        // Retain the worker's 25% overshoot tolerance. Keep the chosen
        // landing on the ray toward the pin, including diagonal long drags.
        double factor = 1 - offset / distance;
        return Fit(x, y, Math.Min(.8, factor));
    }

    internal (int X, int Y)? Next(WorldPoint target, int sliderY, bool measured = false, bool centerTarget = false,
        int final = 532, string? country = null, TeleportSafeArea? area = null, bool wide = false,
        Func<WorldPoint, int, int?>? features = null)
    {
        var scale = Scale(sliderY);
        double x = (target.X - Center.X) * scale;
        double y = (target.Y - Center.Y) * scale;
        if (Math.Abs(x) <= 155 && Math.Abs(y) <= 120) return null;
        var move = !measured ? Estimate(x, y, sliderY, false)
            : centerTarget ? FocusMove(x, y)
            : Landing(x, y, sliderY, final, country, area, Gain(sliderY), _confirmedPans == 0, wide,
                Center, target, features);
        return move == (0, 0) ? null : move;
    }

    internal static (int X, int Y) FocusMove(double x, double y) => Fit(x, y, .8);

    // The usable interior is narrower than the full input rectangle.
    // Scale both axes together before testing collision-free start points.
    internal static double InteriorScale(int dx, int dy, bool retry) =>
        Math.Min(1, Math.Min((retry ? 730 : 1080) / Math.Max(1, double.Hypot(dx, dy)),
            620d / Math.Max(1, Math.Abs(dy))));

    // Bind calibration to this route's measured map fixes. A different window,
    // a zoom transition or an unverified prediction cannot supply a sample.
    private void Learn(Stroke stroke, double worldDistance, double scale)
    {
        if (Math.Abs(scale / _fixedScale - 1) > .015) return;
        double length = double.Hypot(stroke.X, stroke.Y);
        if (length < Lead + 120) return;
        bool high = HighZoom(stroke.Slider);
        double sample = worldDistance * _fixedScale / (length - Lead);
        if (!double.IsFinite(sample) || sample < (high ? .86 : .78) || sample > (high ? 1.12 : 1.08)) return;
        ref var previous = ref _measuredSlopes[high ? 1 : 0];
        double prior = previous ?? DefaultSlope(stroke.Slider);
        double weight = previous == null && length > 350 ? .5 : .25;
        previous = prior + weight * (sample - prior);
    }

    internal (int X, int Y) Gesture(int dx, int dy, int slider)
    {
        double length = double.Hypot(dx, dy);
        return length == 0 ? default : Fit(dx, dy, 1 / Gain(slider) + Lead / length);
    }

    internal (int X, int Y) Expected(int dx, int dy, int slider)
    {
        double factor = Gain(slider) * (1 - Lead / Math.Max(Lead, double.Hypot(dx, dy)));
        return ((int)Math.Round(dx * factor), (int)Math.Round(dy * factor));
    }

    internal void AdvanceGesture(Point start, int dx, int dy, int slider, bool measured)
    {
        bool fromFix = measured && BlindSteps == 0 && _fixedScale > 0 && _fixedSlider == slider;
        var move = Expected(dx, dy, slider);
        Advance(move.X, move.Y, slider);
        _stroke = new Stroke(start, dx, dy, slider, fromFix);
    }

    internal void Advance(int dx, int dy, int sliderY)
    {
        if (BlindSteps >= 8) throw new InvalidOperationException("连续推算已达上限，无法确认地图位置。");
        var scale = Scale(sliderY);
        if (BlindSteps == 0)
        {
            _blindOrigin = Center;
            _blindDistance = 0;
        }
        _blindDistance += double.Hypot(dx, dy) / scale;
        _stroke = null;
        Center = new(Center.X + dx / scale, Center.Y + dy / scale);
        BlindSteps++;
    }
}
