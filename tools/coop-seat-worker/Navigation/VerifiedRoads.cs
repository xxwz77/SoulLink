namespace SoulLink.CoopSeat;

internal static class VerifiedRoads
{
    private const double MaxRecordedSpan = 24;

    // The caller admits only original routes whose surface traversal was
    // independently confirmed. A 2D route point is never a bridge or reverse edge.
    internal static IEnumerable<(WorldPoint From, WorldPoint To)> Segments(SeatWaypoint[] nodes, SeatTeleportCatalog catalog)
    {
        bool surface = false;
        SeatWaypoint? previous = null;
        foreach (var point in nodes)
        {
            if (point.Type == "teleport")
            {
                surface = IsSurfaceAnchor(point, catalog);
                previous = null;
                continue;
            }
            if (!surface) continue;
            if (point.Type == "orientation" && point.Action is "" or "log_output" &&
                point.Commands.Count == 0 && point.SyncPoint.Length == 0)
            {
                previous = null;
                continue;
            }
            if (point is not { Type: "path" or "target", Mode: "walk" or "run" or "dash", Action: "" or "log_output",
                SyncPoint.Length: 0, Commands.Count: 0, DirectGlide: false, LandingDelay: 0, LandingDelaySpecified: false } ||
                !double.IsFinite(point.Point.X) || !double.IsFinite(point.Point.Y))
            {
                // A jump, glide, climb or command can lead to another floor,
                // even when the next waypoint again says walk.
                surface = false;
                previous = null;
                continue;
            }
            if (point.Action == "log_output")
            {
                previous = null;
                continue;
            }
            if (previous is { } start && point.Corridor == null && point.Curve == null)
            {
                double length = start.Point.DistanceTo(point.Point);
                if (length > MaxRecordedSpan)
                {
                    surface = false;
                    previous = null;
                    continue;
                }
                if (point.Mode == start.Mode && length >= .5)
                    yield return (start.Point, point.Point);
            }
            previous = point;
        }
    }

    private static bool IsSurfaceAnchor(SeatWaypoint point, SeatTeleportCatalog catalog)
    {
        try
        {
            // Missing Layer on an ordinary waypoint is ambiguous. The catalog
            // annotates only the underground locations we have confirmed.
            return catalog.Resolve(point.Point, point.Action == "force_tp") is { Type: "Goddess", Layer: null } target &&
                SeatMapDrag.Regions.ContainsKey(target.Country);
        }
        catch (NotSupportedException) { return false; }
    }
}
