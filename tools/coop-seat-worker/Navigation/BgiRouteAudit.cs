using System.Text.Json;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Offline import preview only. An input file is never added to the signed route set.
internal static class BgiRouteAudit
{
    internal static int Run(string folder, string? comparisonCatalog, MapPack? pack = null, string avatar = "",
        bool fileRoute = false)
    {
        Cv2.SetNumThreads(2);
        var installed = new SeatTeleportCatalog(AppContext.BaseDirectory);
        using var features = new SeatMapFeatures(AppContext.BaseDirectory, 2048);
        var reference = pack?.Teleports ?? (comparisonCatalog == null ? null : new SeatTeleportCatalog(File.ReadAllBytes(comparisonCatalog)));
        using var tiled = pack == null ? null : new SeatMapFeatures(pack);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        foreach (var path in Directory.EnumerateFiles(folder, "*.json", options).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetFileName(path).Equals("route-index.json", StringComparison.OrdinalIgnoreCase)) continue;
            var relative = Path.GetRelativePath(folder, path);
            SeatWaypoint[] nodes;
            bool needsAvatar;
            try
            {
                nodes = Read(path, avatar, fileRoute, out needsAvatar);
            }
            catch (Exception e) when (IsRouteError(e))
            {
                string reason = e is NotSupportedException or InvalidDataException ? e.Message : "无效的 BGI 路线字段";
                Console.WriteLine(JsonSerializer.Serialize(new { relative, parsed = false, reason }));
                continue;
            }
            // Resource corruption must fail the audit, not be counted as a bad route.
            var installedPoints = Resolve(nodes, installed, out _, out _);
            var points = Resolve(nodes, reference, out string? anchorError, out bool knownUnderground);
            bool builtIn = installedPoints != null;
            bool? expanded = reference == null ? null : points != null;
            bool coverage = installedPoints != null && Missing(nodes, installedPoints, features.ContainsFeatures) == null;
            int? missingNode = points == null ? null : Missing(nodes, points, features.ContainsFeatures);
            bool? expandedCoverage = expanded == true ? missingNode == null : null;
            int? packMissingNode = points == null || tiled == null ? null : Missing(nodes, points, tiled.ContainsFeatures);
            bool? packCoverage = expanded == true && tiled != null ? packMissingNode == null : null;
            int? segmentEnd = null;
            try
            {
                if (packCoverage == true) segmentEnd = MissingSegment(nodes, points!, tiled!.ContainsFeatures);
                else if (nodes.Any(n => n.Corridor != null || n.Curve != null))
                {
                    // Even without installed coverage, validate the exported
                    // geometry. Runtime recompiles at the resolved spawn.
                    var geometry = points ?? installedPoints ?? nodes.Select(n => n.Point).ToArray();
                    _ = Samples(nodes, geometry).Count();
                }
            }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { relative, parsed = false, reason = e.Message }));
                continue;
            }
            bool? surfaceCoverage = pack == null ? null : packCoverage == true && !knownUnderground && segmentEnd == null;
            Console.WriteLine(JsonSerializer.Serialize(new { relative, parsed = true, needsAvatar, builtIn, expanded,
                knownUnderground, surfaceCoverage,
                coverage, expandedCoverage, missingNode, packCoverage, packMissingNode, segmentEnd, anchorError }));
        }
        return 0;
    }

    private static bool IsRouteError(Exception error) =>
        error is InvalidDataException or JsonException or InvalidOperationException or NotSupportedException
            or KeyNotFoundException or FormatException or IOException or UnauthorizedAccessException;

    internal static SeatWaypoint[] Read(string path, string avatar, bool fileRoute = false)
        => Read(path, avatar, fileRoute, out _);

    private static SeatWaypoint[] Read(string path, string avatar, bool fileRoute, out bool needsAvatar)
    {
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > 4 * 1024 * 1024) throw new InvalidDataException("文件大小异常");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (fileRoute) return SeatRoute.ReadFileRoute(bytes, avatar, out needsAvatar);
        needsAvatar = false;
        using var json = SeatRoute.Document(bytes);
        return SeatRoute.ReadBgi(json.RootElement, avatar, bytes, collection: true);
    }

    internal static HashSet<(int,int)> Plan(SeatWaypoint[] nodes, SeatTeleportCatalog catalog, CancellationToken ct = default)
    {
        var points = Resolve(nodes, catalog, out string? reason, out _, ct) ?? throw new InvalidDataException(reason);
        var needed = new HashSet<(int,int)>();
        var anchors = points.Where((_, index) => nodes[index].Type != "orientation");
        foreach (var p in anchors.Concat(Samples(nodes, points).Select(sample => sample.Point)))
        {
            ct.ThrowIfCancellationRequested();
            var cell = MapPack.CellAt(SeatMapFeatures.ImagePoint(p, 2048));
            // The matcher reaches three cells, an accepted fix can be 90 world
            // units off the prior, and samples are at most half a cell apart.
            const int radius = 6;
            for (int y = Math.Max(0, cell.Y - radius) / MapPack.Side; y <= (cell.Y + radius) / MapPack.Side; y++)
                for (int x = Math.Max(0, cell.X - radius) / MapPack.Side; x <= (cell.X + radius) / MapPack.Side; x++)
                    needed.Add((x,y));
        }
        return needed;
    }

    internal static void RequireCoverage(SeatWaypoint[] nodes, MapPack pack, CancellationToken ct = default)
    {
        var points = Resolve(nodes, pack.Teleports, out string? reason, out _, ct) ?? throw new InvalidDataException(reason);
        if ((Missing(nodes, points, pack.ContainsFeatures, ct) ?? MissingSegment(nodes, points, pack.ContainsFeatures, ct)) is int id)
            throw new InvalidDataException($"节点 {id} 或其前方路段缺少地图特征。");
    }

    private static WorldPoint[]? Resolve(SeatWaypoint[] nodes, SeatTeleportCatalog? catalog, out string? reason, out bool underground,
        CancellationToken ct = default)
    {
        reason = null;
        underground = false;
        if (catalog == null) return null;
        var points = new WorldPoint[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var node = nodes[i];
            points[i] = node.Point;
            if (node.Type != "teleport") continue;
            try
            {
                var target = catalog.Resolve(node.Point, node.Action == "force_tp");
                underground |= target.Layer != null;
                if (!SeatMapDrag.Regions.ContainsKey(target.Country))
                    throw new NotSupportedException("区域入口不受支持。");
                points[i] = target.Arrival;
            }
            catch (NotSupportedException error) { reason = $"节点 {node.Id} · {error.Message}"; return null; }
        }
        return points;
    }

    private static int? Missing(SeatWaypoint[] nodes, WorldPoint[] points, Func<WorldPoint, bool> contains, CancellationToken ct = default)
    {
        for (int i = 0; i < nodes.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (nodes[i].Type != "orientation" && !contains(points[i])) return nodes[i].Id;
        }
        return null;
    }

    // Sampling is a conservative static hint only. A facing target is not a
    // destination, and teleporting never implies walking between the two ends.
    private static int? MissingSegment(SeatWaypoint[] nodes, WorldPoint[] points, Func<WorldPoint, bool> contains, CancellationToken ct = default)
    {
        foreach (var sample in Samples(nodes, points))
        {
            ct.ThrowIfCancellationRequested();
            if (!contains(sample.Point)) return sample.Id;
        }
        return null;
    }

    private static IEnumerable<(int Id, WorldPoint Point)> Samples(SeatWaypoint[] nodes, WorldPoint[] points)
    {
        WorldPoint from = points[0];
        int budget = 100_000;
        for (int i = 1; i < nodes.Length; i++)
        {
            if (nodes[i].Type == "orientation") continue;
            var to = points[i];
            if (nodes[i].Type != "teleport")
            {
                var path = nodes[i].GroundPath(from, out _);
                var steps = (int)Math.Ceiling((path?.Length ?? from.DistanceTo(to)) / 24);
                if ((budget -= steps) < 0) throw new NotSupportedException("路线采样范围过大。");
                for (int j = 1; j < steps; j++)
                {
                    double t = (double)j / steps;
                    yield return (nodes[i].Id, path != null ? path.At(t * path.Length) :
                        new(from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t));
                }
            }
            from = to;
        }
    }
}
