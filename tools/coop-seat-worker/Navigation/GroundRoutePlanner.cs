using System.Globalization;
using System.Text.Json;

namespace SoulLink.CoopSeat;

// Offline only. Import explicit, operator-confirmed surface runs, never derive
// traversability from SIFT matches. Intersections require identical endpoints.
internal sealed class GroundRoutePlanner
{
    private readonly Dictionary<WorldPoint, HashSet<WorldPoint>> outgoing = [];

    private void Add(WorldPoint from, WorldPoint to)
    {
        if (from == to || !double.IsFinite(from.DistanceTo(to))) return;
        if (!outgoing.TryGetValue(from, out var edges)) outgoing.Add(from, edges = []);
        edges.Add(to);
        outgoing.TryAdd(to, []);
    }

    private List<WorldPoint>? Find(WorldPoint start, WorldPoint goal)
    {
        if (!outgoing.ContainsKey(start) || !outgoing.ContainsKey(goal)) return null;
        var frontier = new PriorityQueue<(WorldPoint Node, double Cost), double>();
        var cost = new Dictionary<WorldPoint, double> { [start] = 0 };
        var previous = new Dictionary<WorldPoint, WorldPoint>();
        frontier.Enqueue((start, 0), start.DistanceTo(goal));
        while (frontier.TryDequeue(out var entry, out _))
        {
            var (at, distance) = entry;
            if (distance > cost[at]) continue;
            if (at == goal)
            {
                var result = new List<WorldPoint> { goal };
                while (at != start) result.Add(at = previous[at]);
                result.Reverse();
                return result;
            }
            foreach (var next in outgoing[at])
            {
                double candidate = distance + at.DistanceTo(next);
                if (cost.TryGetValue(next, out var known) && candidate >= known) continue;
                cost[next] = candidate;
                previous[next] = at;
                frontier.Enqueue((next, candidate), candidate + next.DistanceTo(goal));
            }
        }
        return null;
    }

    internal static int Run(string[] args)
    {
        static double Coordinate(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                && double.IsFinite(number) ? number : throw new InvalidDataException("坐标无效。");
        bool list = args[0] == "--list-ground";
        int firstFile = list ? 1 : 5;
        if (args.Length <= firstFile) return 2;
        try
        {
            var graph = new GroundRoutePlanner();
            var catalog = new SeatTeleportCatalog(AppContext.BaseDirectory);
            foreach (string path in args[firstFile..])
            {
                using var stream = File.OpenRead(path);
                if (stream.Length is <= 0 or > Job.FileLimit) throw new InvalidDataException("路线大小无效。");
                var data = new byte[stream.Length];
                stream.ReadExactly(data);
                var nodes = SeatRoute.ReadFileRoute(data, "", out _);
                foreach (var (from, to) in VerifiedRoads.Segments(nodes, catalog)) graph.Add(from, to);
            }
            if (list)
            {
                foreach (var (from, destinations) in graph.outgoing)
                    foreach (var to in destinations) Console.WriteLine(JsonSerializer.Serialize(new { from, to }));
                return 0;
            }
            var pathPoints = graph.Find(new(Coordinate(args[1]), Coordinate(args[2])),
                new(Coordinate(args[3]), Coordinate(args[4])));
            Console.WriteLine(JsonSerializer.Serialize(new { found = pathPoints != null, path = pathPoints }));
            return pathPoints == null ? 3 : 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
            UnauthorizedAccessException or NotSupportedException or KeyNotFoundException or InvalidOperationException or
            ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine($"地表路段导入失败 · {ex.GetType().Name}");
            return 1;
        }
    }

    internal static void Verify()
    {
        var graph = new GroundRoutePlanner();
        WorldPoint start = new(0, 0), end = new(3000, 0);
        for (int i = 0; i < 1500; i++) graph.Add(new(i * 2, 0), new(i * 2 + 2, 0));
        graph.Add(start, new(200, 40));
        graph.Add(new(200, 40), end);
        graph.Add(new(900, .01), new(900, 5));
        var path = graph.Find(start, end);
        if (path?.Count != 1501 || path[750] != new WorldPoint(1500, 0) ||
            graph.Find(end, start) != null || graph.Find(start, new(900, 5)) != null ||
            graph.Find(start, new(5, 0)) != null || graph.Find(start, start)?.Count != 1)
            throw new InvalidDataException("地表路径拼接或单向约束错误。");
        var catalog = new SeatTeleportCatalog("""
            {"data":[{"mapName":"Teyvat","points":[
              {"type":"Goddess","country":"须弥","position":[0,0,0],"tranPosition":[0,0,0]},
              {"type":"TeleportWaypoint","country":"须弥","position":[0,0,80],"tranPosition":[0,0,80]}
            ]}]}
            """u8.ToArray());
        SeatWaypoint Point(int x) => new(x + 1, new(x, 0), "path", "run", "", "", 0, []);
        var anchor = Point(0) with { Type = "teleport" };
        var edges = VerifiedRoads.Segments([anchor, Point(2), Point(4), Point(6) with { Mode = "jump" },
            Point(8), Point(10), Point(80) with { Type = "teleport" }, Point(82), Point(84),
            anchor, Point(2), Point(42), Point(44)], catalog).ToArray();
        if (edges.Length != 1 || edges[0] != (Point(2).Point, Point(4).Point))
            throw new InvalidDataException("误把楼层不明、跳跃或间隔过大的路段当成地面通路。");
        Console.WriteLine("Offline surface planning: 1500 legs, detour cost, direction and disconnected points passed.");
    }
}
