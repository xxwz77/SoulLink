using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    private SeatTeleportCatalog? _neighbors;
    // Keep selection and isolation on the same signed route catalog.
    private SeatTeleportCatalog Destinations => _neighbors ??= catalog?.Invoke() ?? new SeatTeleportCatalog(bgiRoot);

    private IEnumerable<Point> NeighborPixels(SeatTeleportPoint target, MapTransform map)
    {
        foreach (var point in Destinations.Nearby(target))
            yield return map.ToScreen(SeatMapFeatures.ImagePoint(point, 256));
    }

    // Separate the icons before clicking. Reacquire the map after zooming.
    private bool Crowded(SeatTeleportPoint target, MapTransform map, Point at) =>
        Destinations.Points.Any(p => p != target && p.Type == target.Type &&
            p.Marker.DistanceTo(target.Marker) * .25 / map.Scale <= 39 &&
            map.ToScreen(SeatMapFeatures.ImagePoint(p.Marker, 256)).DistanceTo(at) < 38);

    // Limit corrections to a small translation of an already verified terrain fit.
    // Two independent icons must agree. A player arrow alone never enables F.
    private Point? FromNeighbors(Mat frame, SeatTeleportPoint target, MapTransform map, Point at)
    {
        var offsets = new List<Point>();
        var seen = new List<Point>();
        foreach (var p in NeighborPixels(target, map))
        {
            if (!Safe(p.X, p.Y, 25) || p.DistanceTo(at) < 48) continue;
            var box = new Rect(p.X - 28, p.Y - 36, 56, 72);
            if (vision.MapMarker(frame, box, false, false) is not { } hit ||
                hit.DistanceTo(p) > 12 || seen.Any(prior => prior.DistanceTo(hit) < 50)) continue;
            seen.Add(hit);
            offsets.Add(hit - p);
        }
        if (offsets.Count < 2) return null;
        var cluster = offsets.Select(o => offsets.Where(other => other.DistanceTo(o) <= 4).ToArray())
            .MaxBy(group => group.Length)!;
        if (cluster.Length < 2 || cluster.Length * 2 <= offsets.Count) return null;
        var corrected = new Point(at.X + (int)Math.Round(cluster.Average(p => p.X)),
            at.Y + (int)Math.Round(cluster.Average(p => p.Y)));
        return Safe(corrected.X, corrected.Y) ? corrected : null;
    }

    private Marker? RefineMarker(Mat frame, SeatTeleportPoint target, MapTransform map, Point projected, Marker? hit)
    {
        if (hit is { Locked: false } known && known.Center.DistanceTo(projected) < 9) return known;
        var center = FromNeighbors(frame, target, map, projected);
        if (center is not { } p) return hit is { } h && h.Center.DistanceTo(projected) < 9 ? h : null;
        if (vision.WaypointBesidePlayer(frame, p) is { } beside) return new(beside, false, Inferred: true);
        // Search only the inferred icon, excluding the nearby second waypoint.
        var area = new Rect(p.X - 22, p.Y - 29, 44, 58);
        if (vision.MapMarker(frame, area, false, false) is { } icon && icon.DistanceTo(p) <= 7 &&
            BlueCore(frame, icon)) return new(icon, false);
        if (hit is { } found && found.Center.DistanceTo(p) < 9) return found;
        // An opaque arrow may hide the entire icon. A click can only open details;
        // a new projection, selected ring, region and action are checked afterwards.
        using var crop = new Mat(frame, new Rect(p.X - 16, p.Y - 16, 32, 32));
        using var arrow = new Mat();
        Cv2.InRange(crop, new Scalar(190, 168, 0), new Scalar(255, 255, 75), arrow);
        return Cv2.CountNonZero(arrow) >= 150 ? new Marker(p, false, Inferred: true) : null;
    }

    // A pin hidden behind the player distorts the contour used by the
    // precision calibration. This weaker cue is only a reason to inspect
    // the projected map pin, never a location fix or teleport confirmation.
    internal static bool PlayerOccludesPin(Mat frame, Point at)
    {
        if (!Safe(at.X,at.Y,48)) return false;
        using var region = new Mat(frame, new Rect(at.X-48,at.Y-48,96,96));
        using var mask = new Mat();
        Cv2.InRange(region, new Scalar(190,168,0), new Scalar(255,255,75), mask);
        if (Cv2.CountNonZero(mask) is < 360 or > 980) return false;
        var box = Cv2.BoundingRect(mask);
        if (box.Width is < 26 or > 44 || box.Height is < 26 or > 44) return false;
        using var centre = new Mat(mask, new Rect(32,32,32,32));
        return Cv2.CountNonZero(centre) >= 150;
    }

    private static bool BlueCore(Mat frame, Point hit)
    {
        using var core = new Mat(frame, new Rect(hit.X - 7, hit.Y - 14, 16, 20));
        using var blue = new Mat();
        Cv2.CvtColor(core, blue, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(blue, new Scalar(85, 60, 70), new Scalar(122, 255, 255), blue);
        return Cv2.CountNonZero(blue) >= 32;
    }
}
