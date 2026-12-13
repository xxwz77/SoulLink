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
    private double _calibration = 1;
    private int _noMovement;
    private double _motion = 1;
    private WorldPoint? _beforeDrag;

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
        if (_beforeDrag is { } before && observed.DistanceTo(before) * scale < 25)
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
                aligned = dot > 0.97 * actual * predicted && ratio is > 0.55 and < 1.65;
                // Reacquire a genuine overshoot, but never train on its inertia.
                if (aligned && ratio is > 0.78 and < 1.22)
                    _motion = Math.Clamp(_motion * (1 + 0.35 * (ratio - 1)), 0.88, 1.12);
            }
            if (!aligned && observed.DistanceTo(Center) * scale > 220 + 130 * BlindSteps &&
                observed.DistanceTo(target) * scale > 210) return false;
            _noMovement = 0;
        }

        Center = observed;
        _calibration = scale / PixelsPerUnit(sliderY);
        BlindSteps = 0;
        _beforeDrag = null;
        return true;
    }

    internal const int MaxX = 1180, MaxY = 680;
    internal readonly record struct Pan(int X, int Y, int Count);

    // Stop inside the clickable viewport, accounting for the final zoom-in. When
    // estimating through unrevealed terrain keep aiming at the centre instead.
    internal static Pan Estimate(double x, double y, int slider, bool measured)
    {
        double fullX = x, fullY = y;
        if (measured)
        {
            double ratio = slider <= 545 ? 1 : PixelsPerUnit(slider) / PixelsPerUnit(532);
            // Leave room for lost motion and keep clear of the left task list.
            x -= Math.Clamp(x * 0.50, -300 * ratio, 420 * ratio);
            y -= Math.Clamp(y * 0.50, -300 * ratio, 300 * ratio);
        }
        // A capped pointer stroke cannot move the map by the entire runway.
        double available = measured ? BaseGain(slider) * 0.92 : 1;
        double width = measured ? (MaxX - Lead) * available : MaxX;
        double height = measured ? (MaxY - Lead) * available : MaxY;
        int count = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(x) / width, Math.Abs(y) / height)));
        // Use spare travel in each gesture to absorb up to 8% lost motion, never
        // beyond the true centre. Correct again from the next measured view.
        double Fraction(double shortened, double full, int limit) =>
            Math.Clamp(Math.CopySign(Math.Min(Math.Abs(full), Math.Abs(shortened) / 0.92), full) / count, -limit, limit);
        return new((int)Math.Round(Fraction(x, fullX, MaxX)), (int)Math.Round(Fraction(y, fullY, MaxY)), count);
    }

    internal (int X, int Y)? Next(WorldPoint target, int sliderY, bool measured = false)
    {
        var scale = PixelsPerUnit(sliderY) * _calibration;
        double x = (target.X - Center.X) * scale;
        double y = (target.Y - Center.Y) * scale;
        if (Math.Abs(x) <= 155 && Math.Abs(y) <= 120) return null;
        var move = Estimate(x, y, sliderY, measured);
        return (move.X, move.Y);
    }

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
        _beforeDrag = Center;
        Center = new(Center.X + dx / scale, Center.Y + dy / scale);
        BlindSteps++;
    }
}
