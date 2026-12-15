using System.Text.Json;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Offline only. No game window, route dispatch, injected keys or built-in
    // route rewrites. Measure coordinate prediction, not a task success rate.
    internal static int MeasureOriginals(string[] files)
    {
        Cv2.SetNumThreads(2);
        var root = AppContext.BaseDirectory;
        var catalog = new SeatTeleportCatalog(root);
        using var mini = new SeatMapFeatures(root, 2048);
        int exit = 0;
        foreach (string file in files)
        {
            var name = Path.GetFileName(file);
            try
            {
                using var stream = File.OpenRead(file);
                if (stream.Length is <= 0 or > Job.FileLimit) throw new InvalidDataException("文件大小异常");
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                var nodes = SeatRoute.ReadFileRoute(bytes, "万叶", out bool needsAvatar);
                var scripts = new Dictionary<string, int>();
                foreach (var role in new[] { "万叶", "迪希雅", "琴" })
                {
                    var compiled = SeatRoute.ReadFileRoute(bytes, role, out _);
                    scripts[role] = compiled.Sum(n => n.Commands.Count);
                }
                string? problem = null;
                try { SeatRoute.CheckFileMap(nodes, catalog, mini, default); }
                catch (NotSupportedException e) { problem = e.Message; exit = 1; }
                WorldPoint? from = null;
                var legs = new List<object>();
                foreach (var n in nodes)
                {
                    if (n.Type == "teleport")
                    {
                        var tp = catalog.Resolve(n.Point, n.Action == "force_tp");
                        if (tp.Layer is { } layer)
                        {
                            using var underground = new PotMinimapWeather(root, layer.Area);
                            if (!underground.HasLayer(tp.Arrival, layer.Arrival))
                            {
                                problem ??= $"节点 {n.Id} 缺少地下层落点特征";
                                exit = 1;
                            }
                        }
                        from = tp.Arrival;
                        continue;
                    }
                    if (n.Type == "orientation" || from == null) continue;
                    double distance = from.Value.DistanceTo(n.Point);
                    var runs = new List<object>();
                    if (n.Mode is "walk" or "run" or "dash" or "fly")
                        foreach (var speed in new[] { 3, 6, 10, 14, 24, 36, 48, 72 })
                            runs.Add(MeasureLeg(from.Value, n, speed));
                    legs.Add(new { n.Id, n.Mode, distance, runs });
                    from = n.Point;
                }
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    name, problem, nodes = nodes.Length, needsAvatar, scripts, legs,
                    teleports = nodes.Count(n => n.Type == "teleport"),
                    orientations = nodes.Count(n => n.Type == "orientation"),
                    sync = nodes.Count(n => n.SyncPoint.Length > 0),
                    actions = nodes.Count(n => n.Action == "combat_script"),
                    landings = nodes.Count(n => n.Action == "stop_flying")
                }));
            }
            catch (Exception e) when (e is InvalidDataException or JsonException or NotSupportedException
                or InvalidOperationException or IOException or KeyNotFoundException or FormatException)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { name, problem = e.Message }));
                exit = 1;
            }
        }
        return exit;
    }

    private static object MeasureLeg(WorldPoint from, SeatWaypoint node, int speed)
    {
        // Compare both priors on identical samples, counting warm-up and
        // rejected estimates as the last measured position in both groups.
        var random = new Random(127 + node.Id);
        double length = from.DistanceTo(node.Point), traveled = 0;
        double radius = Transit(node) ? 3 : 2.6;
        var estimator = new MotionPrior(node.Point, radius);
        var motion = node.Mode == "fly" ? SeatMotion.Flying : SeatMotion.Normal;
        double heading = TargetHeading(from, node.Point);
        var (sin, cos) = Math.SinCos(heading * Math.PI / 180);
        long now = 0;
        int frames = 0, predicted = 0, suspicious = 0;
        double before = 0, after = 0;
        WorldPoint last = from;
        while (traveled + radius < length)
        {
            int dt = random.Next(80, 201);
            now += dt;
            // A temporary slowdown on each leg. No speed is fed to the estimator.
            double factor = traveled / length is >= .4 and < .6 ? .65 : 1;
            traveled = Math.Min(length, traveled + factor * speed * dt / 1000);
            var truth = new WorldPoint(from.X - cos * traveled, from.Y - sin * traveled);
            var observation = new WorldPoint(truth.X + (random.NextDouble() - .5) * .5,
                truth.Y + (random.NextDouble() - .5) * .5);
            var guess = estimator.Predict(last, now, "W");
            if (guess is WorldPoint p)
            {
                predicted++;
                if (MotionPrior.RequiresConfirmation(last, p, observation)) suspicious++;
            }
            before += last.DistanceTo(truth);
            after += (guess ?? last).DistanceTo(truth);
            frames++;
            estimator.Observe(new(observation, heading, motion, heading), now, "W");
            last = observation;
        }
        return new { speed, frames, predicted, before, after, suspicious };
    }
}
