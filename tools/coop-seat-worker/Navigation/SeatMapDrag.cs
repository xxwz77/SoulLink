namespace SoulLink.CoopSeat;

// 1920x1080 slider endpoints, map scale and country centers follow OldTeaBag
// TpConfig / MapLazyAssets (ef708ad8). The estimate only authorizes a drag.
internal sealed class SeatMapDrag(WorldPoint center)
{
    internal static readonly IReadOnlyDictionary<string, (string Template, WorldPoint Center)> Regions =
        new Dictionary<string, (string, WorldPoint)>(StringComparer.Ordinal)
        {
            ["蒙德"] = ("mengde", new(-876, 2278)), ["璃月"] = ("liyue", new(270, -666)),
            ["稻妻"] = ("daozhi", new(-4400, -3050)), ["须弥"] = ("xumi", new(2877, -374)),
            ["枫丹"] = ("fengdan", new(4515, 3631)), ["纳塔"] = ("nata", new(8973.5, -1879.1)),
            ["挪德卡莱"] = ("nuodekalai", new(9542.25, 1661.84)), ["至冬"] = ("zhidong", new(6755.051, 9480.659))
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
        double scale = PixelsPerUnit(slider) * _calibration;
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
    private double _calibration = 1;
    private int _noMovement;
    private double _motion = 1;
    private WorldPoint? _beforeDrag;
    private WorldPoint _blindOrigin;
    private double _blindDistance;

    internal static double PixelsPerUnit(int sliderY)
    {
        if (sliderY is < 464 or > 616)
            throw new InvalidOperationException("缩放滑块超出已知范围。");
        return 2.361 / (1 + 5 * Math.Clamp((sliderY - 468) / 144.0, 0, 1));
    }

    internal static WorldPoint Position(MapTransform map) =>
        SeatMapFeatures.WorldPosition(map.ToMap(960, 540), 256);

    internal static bool ScaleMatches(MapTransform map, int sliderY) =>
        0.25 / map.Scale / PixelsPerUnit(sliderY) is >= 0.82 and <= 1.18;

    internal bool Observe(MapTransform map, int sliderY, WorldPoint target)
    {
        if (!ScaleMatches(map, sliderY)) return false;
        var observed = Position(map);
        var scale = 0.25 / map.Scale;
        // Accept a return to the last true center (drag missed), but reject an unrelated match.
        if (BlindSteps == 1 && _beforeDrag is { } before && observed.DistanceTo(before) * scale < 25)
        {
            _noMovement++;
            if (Stalled)
                throw new NavigationFailure("连续两次拖动后地图未移动");
        }
        else
        {
            bool aligned = false;
            if (BlindSteps == 1 && _beforeDrag is { } from && from.DistanceTo(Center) * scale > 120)
            {
                var predicted = from.DistanceTo(Center);
                var actual = from.DistanceTo(observed);
                var ratio = actual / predicted;
                double dot = (Center.X - from.X) * (observed.X - from.X) + (Center.Y - from.Y) * (observed.Y - from.Y);
                aligned = dot > 0.97 * actual * predicted && ratio is > 0.55 and < 1.8;
                // Use measured canvas gain, including a moderate, consistently directed overshoot.
                if (aligned && ratio is > 0.68 and < 1.4)
                    _motion = Math.Clamp(_motion * (1 + 0.42 * (ratio - 1)), 0.82, 1.32);
            }
            if (!aligned && observed.DistanceTo(Center) * scale > 220 + 130 * BlindSteps &&
                observed.DistanceTo(target) * scale > 210) return false;
            _noMovement = 0;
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
        if (candidate.DistanceTo(observed) * scale > 16 ||
            _blindOrigin.DistanceTo(observed) > _blindDistance * 2.0 + 160 / scale)
            return false;
        double predictedX = Center.X - _blindOrigin.X, predictedY = Center.Y - _blindOrigin.Y;
        double actualX = observed.X - _blindOrigin.X, actualY = observed.Y - _blindOrigin.Y;
        double predicted = double.Hypot(predictedX, predictedY);
        if (predicted * scale > 100 &&
            (actualX * predictedX + actualY * predictedY) / predicted * scale < -115)
            return false;
        _noMovement = 0;
        Adopt(observed, scale, sliderY);
        return true;
    }

    private void Adopt(WorldPoint observed, double scale, int sliderY)
    {
        Center = observed;
        _calibration = scale / PixelsPerUnit(sliderY);
        BlindSteps = 0;
        _beforeDrag = null;
    }

    internal const int MaxX = 1180, MaxY = 680;

    // Stop inside the clickable viewport, accounting for the final zoom-in. When
    // estimating through unrevealed terrain keep aiming at the centre instead.
    internal static (int X, int Y) Estimate(double x, double y, int slider, bool measured)
    {
        double fullX = x, fullY = y;
        if (measured)
        {
            double ratio = slider <= 545 ? 1 : PixelsPerUnit(slider) / PixelsPerUnit(532);
            // Only move axes outside the clear part of the final viewport.
            // Positive world X projects left, where the task list limits travel.
            x -= Math.Clamp(x, -320 * ratio, 440 * ratio);
            y -= Math.Clamp(y, -300 * ratio, 300 * ratio);
        }
        int count = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(x) / MaxX, Math.Abs(y) / MaxY)));
        // Allow for lost motion once. Keep a fifth of the remaining distance
        // in reserve even on the final measured stroke (up to 25% excess travel).
        double Fraction(double shortened, double full, int limit)
        {
            double distance = measured ? Math.Min(Math.Abs(full) * 0.8, Math.Abs(shortened) / 0.92)
                                       : Math.Abs(full) / count;
            return Math.CopySign(Math.Min(distance, limit), full);
        }
        return ((int)Math.Round(Fraction(x, fullX, MaxX)), (int)Math.Round(Fraction(y, fullY, MaxY)));
    }

    internal (int X, int Y)? Next(WorldPoint target, int sliderY, bool measured = false, bool centerTarget = false)
    {
        var scale = PixelsPerUnit(sliderY) * _calibration;
        double x = (target.X - Center.X) * scale;
        double y = (target.Y - Center.Y) * scale;
        if (Math.Abs(x) <= 155 && Math.Abs(y) <= 120) return null;
        // A panel may require a centred target even when the normal viewport
        // already admits the pin. Aim towards the centre with overshoot margin.
        var move = measured && centerTarget
            ? FocusMove(x, y)
            : Estimate(x, y, sliderY, measured);
        return move == (0, 0) ? null : move;
    }

    internal static (int X, int Y) FocusMove(double x, double y) =>
        ((int)Math.Round(Math.Clamp(.8 * x, -MaxX, MaxX)),
         (int)Math.Round(Math.Clamp(.8 * y, -MaxY, MaxY)));

    // The usable interior is narrower than the full input rectangle.
    // Scale both axes together before testing collision-free start points.
    internal static double InteriorScale(int dx, int dy, bool retry) =>
        Math.Min(1, Math.Min((retry ? 730 : 1080) / Math.Max(1, double.Hypot(dx, dy)),
            620d / Math.Max(1, Math.Abs(dy))));

    // The initial held movement engages the pan. A2 measured ~306 and 337
    // canvas pixels for the same 370 px gesture at slider 533 and 585.
    internal const int Lead = 22;
    private static double BaseGain(int slider) => Math.Clamp(0.88 + (slider - 533) * 0.00165, 0.81, 1.0);
    private double Gain(int slider) => BaseGain(slider) * _motion;

    internal (int X, int Y) Gesture(int dx, int dy, int slider)
    {
        double length = double.Hypot(dx, dy);
        if (length == 0) return default;
        double factor = 1 / Gain(slider) + Lead / length;
        factor = Math.Min(factor, Math.Min(MaxX / Math.Abs((double)dx), MaxY / Math.Abs((double)dy)));
        return ((int)Math.Round(dx * factor), (int)Math.Round(dy * factor));
    }

    internal (int X, int Y) Expected(int dx, int dy, int slider)
    {
        double factor = Gain(slider) * (1 - Lead / Math.Max(Lead, double.Hypot(dx, dy)));
        return ((int)Math.Round(dx * factor), (int)Math.Round(dy * factor));
    }

    internal void Advance(int dx, int dy, int sliderY)
    {
        if (BlindSteps >= 8) throw new InvalidOperationException("连续推算已达上限，无法确认地图位置。");
        var scale = PixelsPerUnit(sliderY) * _calibration;
        if (BlindSteps == 0)
        {
            _blindOrigin = Center;
            _blindDistance = 0;
        }
        _blindDistance += double.Hypot(dx, dy) / scale;
        _beforeDrag = Center;
        Center = new(Center.X + dx / scale, Center.Y + dy / scale);
        BlindSteps++;
    }
}
