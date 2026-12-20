using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    // On an automatic floor switch the terrain texture changes, but the map pins
    // still use the same coordinates. Register the new frame from independent
    // landmarks. The requested pin, its halo and the player can never vote.
    private Point? RegisterPanel(Mat frame, SeatTeleportPoint target, MapTransform before, int slider)
    {
        if (target.Type != "TeleportWaypoint" || target.Layer != null ||
            !SeatMapDrag.ScaleMatches(before, slider) || Math.Abs(before.Rotation) > 1.2) return null;
        var original = before.ToScreen(SeatMapFeatures.ImagePoint(target.Marker, 256));
        if (!Safe(original.X, original.Y) || Crowded(target, before, original)) return null;

        var votes = new List<(Point Predicted, Point Seen)>();
        foreach (var pin in NeighborPixels(target, before))
        {
            if (!Safe(pin.X, pin.Y, 24) || pin.DistanceTo(original) < 62) continue;
            var box = new Rect(pin.X - 32, pin.Y - 40, 64, 80);
            if (vision.MapMarker(frame, box, false, false) is { } hit &&
                hit.DistanceTo(pin) <= 14 && BlueCore(frame, hit))
                votes.Add((pin, hit));
        }
        return AlignPins(original, votes);
    }

    // A majority is necessary but not sufficient. A second plausible shift,
    // repeated detections of one icon or a tiny cluster invalidate the fit.
    private static Point? AlignPins(Point target, List<(Point Predicted, Point Seen)> votes)
    {
        var distinct = new List<(Point Pin, Point Shift)>();
        foreach (var (pin, hit) in votes)
        {
            if (hit.DistanceTo(pin) > 14 || hit.DistanceTo(target) < 48 || pin.DistanceTo(target) < 62 ||
                distinct.Any(v => v.Pin.DistanceTo(pin) < 42 || (v.Pin + v.Shift).DistanceTo(hit) < 42))
                continue;
            distinct.Add((pin, hit - pin));
        }
        if (distinct.Count < 3) return null;
        int best = 0;
        Point? answer = null;
        foreach (var (_, shift) in distinct)
        {
            var group = distinct.Where(v => v.Shift.DistanceTo(shift) <= 4).ToArray();
            if (group.Length < 3 || !group.Any(a => group.Any(b => a.Pin.DistanceTo(b.Pin) >= 125))) continue;
            var offset = new Point((int)Math.Round(group.Average(v => v.Shift.X)),
                (int)Math.Round(group.Average(v => v.Shift.Y)));
            if (group.Any(v => v.Shift.DistanceTo(offset) > 4)) continue;
            Point corrected = target + offset;
            if (answer is { } other && corrected.DistanceTo(other) > 5) return null;
            if (group.Length <= best) continue;
            best = group.Length;
            answer = corrected;
        }
        return best * 2 > distinct.Count && answer is { } p && Safe(p.X, p.Y) ? p : null;
    }

    internal static void VerifyPanelRegistration()
    {
        VerifyOpeningLayer();
        VerifyIsolation();
        Point p = new(960, 540);
        (Point, Point) Vote(int x, int y, int dx = 2, int dy = -3) =>
            (new(x, y), new(x + dx, y + dy));
        var a = Vote(585, 626);
        var b = Vote(875, 427);
        var c = Vote(1104, 612);
        if (AlignPins(p, [a, b, c, Vote(782, 790, -9)]) != new Point(962, 537) ||
            AlignPins(p, [a, b, b, Vote(960, 540)]) != null ||
            AlignPins(p, [a, b, Vote(1104, 612, 23)]) != null ||
            AlignPins(p, [a, b, c, Vote(444, 585, -9), Vote(756, 601, -9), Vote(1250, 733, -9)]) != null ||
            AlignPins(p, [Vote(600, 600), Vote(660, 600), Vote(720, 600)]) != null)
            throw new InvalidDataException("切层后地图复核未能排除重复、冲突或不独立的参照图标。");
    }

    private static void VerifyIsolation()
    {
        // A domain in another region is still a competing destination. Its
        // distance in pixels changes with zoom, not with the player's altitude.
        var catalog = new SeatTeleportCatalog("""
            {"data":[{"mapName":"Teyvat","points":[
              {"type":"TeleportWaypoint","country":"甲","position":[0,100,0],"tranPosition":[0,100,0]},
              {"type":"OneTimeDomain","country":"乙","position":[0,-100,60],"tranPosition":[1,-100,62]}
            ]}]}
            """u8.ToArray());
        var target = catalog.Resolve(new WorldPoint(0, 0), false);
        var abs = SeatMapFeatures.ImagePoint(target.Marker, 256);
        MapTransform At(double scale) => new(scale, 0, abs.X - 960 * scale, abs.Y - 540 * scale);
        var hit = new Marker(new(960, 540), false);
        if (!catalog.Isolated(target, At(.25), hit) || catalog.Isolated(target, At(.32), hit) ||
            catalog.Isolated(target, At(.25), hit with { Locked = true }) ||
            catalog.Isolated(target, At(.25), hit with { Inferred = true }) ||
            catalog.Isolated(target, At(.25), hit with { Center = new(970, 540) }) ||
            catalog.Isolated(target with { Country = "乙" }, At(.25), hit))
            throw new InvalidDataException("独立传送点判断未区分当前缩放、邻近副本、灰色或推算图标。");
    }
}
