#if SOLO_MAP_REPLAY
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Run the same controller on each authored leg independently. No game, scripts,
    // key injection or action substitution. These are not end-to-end completions.
    internal static int ProbeRoutes(string root, bool plans = false)
    {
        Cv2.SetNumThreads(2);
        if (!plans) VerifyGroundReplayAsync().GetAwaiter().GetResult();
        var catalog = new SeatTeleportCatalog(AppContext.BaseDirectory);
        using var mini = new SeatMapFeatures(AppContext.BaseDirectory, 2048);
        int errors = 0;
        foreach (string path in Directory.EnumerateFiles(root, "*.json", new EnumerationOptions {
                     RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Order())
        {
            var file = Path.GetRelativePath(root, path);
            SeatWaypoint[] nodes;
            try { nodes = BgiRouteAudit.Read(path, "万叶", true); }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or JsonException)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { file, rejected = e.Message }));
                continue;
            }
            string? mapError = null;
            try { SeatRoute.CheckFileMap(nodes, catalog, mini, default); }
            catch (NotSupportedException e) { mapError = e.Message; }
            var map = new NavigationMap(nodes, nodes.Where(n => n.Type == "teleport")
                .ToDictionary(n => n.Id, n => catalog.Resolve(n.Point, n.Action == "force_tp")));
            int variablePast = 0, variableRefused = 0, variableTaps = 0, variableTests = 0;
            if (plans)
            {
                if (mapError != null) continue;
                foreach (var node in nodes.Where(n=>n.Type=="teleport"))
                {
                    var tp = catalog.Resolve(node.Point, node.Action=="force_tp");
                    var region = SeatMapDrag.Regions[tp.Country].Center;
                    foreach (var location in SeatMapDrag.Regions)
                    foreach (int zoom in new[]{490,534,585})
                    {
                        var start = location.Value.Center;
                        var image = SeatMapFeatures.ImagePoint(start,256);
                        double scale = .25/SeatMapDrag.PixelsPerUnit(zoom);
                        var view = new MapTransform(scale,0,image.X-960*scale,image.Y-540*scale);
                        var plan = SeatTeleport.Plan(view,tp.Marker,region,zoom,layered:tp.Layer!=null);
                        if (plan.Pans > 8 || plan.SwitchRegion && start == region ||
                            !plan.SwitchRegion && plan.Travel!=zoom && tp.Layer==null && SeatTeleport.CanSelect(view,tp.Marker,zoom))
                            throw new InvalidDataException("Redundant switch, zoom or unbounded pan plan");
                        Console.WriteLine(JsonSerializer.Serialize(new {file,node.Id,from=location.Key,to=tp.Country,zoom,plan}));
                    }
                }
                continue;
            }
            var waits = new List<int>();
            int ground = 0, tests = 0, arrived = 0, past = 0, refused = 0, taps = 0,
                steps = 0, crossed = 0, modeCross = 0, stops = 0;
            var details = new List<object>();
            double sumError = 0, maximum = 0;
            for (int i = 1; i < nodes.Length; i++)
            {
                var node = nodes[i];
                if (node.Mode is not ("walk" or "run" or "dash") || map.Controller(i) is not { } course) continue;
                ground++;
                var line = course.Segment;
                if (line.Length < .1)
                {
                    if (WaitAtSamePoint(nodes[i-1], node))
                    {
                        waits.Add(node.Id);
                        var hold = new GroundTarget(line, waitOnly: true);
                        var rest = new Pose(new(line.End.X + .93, line.End.Y), null, SeatMotion.Normal);
                        if (hold.Observe(rest,100,115,50) != GroundTarget.State.Waiting ||
                            hold.Observe(rest,245,265,50) != GroundTarget.State.Waiting ||
                            hold.Observe(rest,410,430,50) != GroundTarget.State.Arrived) errors++;
                    }
                    continue;
                }
                if (node.Type != "target")
                {
                    if (map.Node(i+1) is not { } next || map.Segment(i+1) is not { } leg) continue;
                    if (!course.RollingCorner(node, next) && !course.SmoothJoin(node, next) && !course.Straight(node, next)) stops++;
                    foreach (double span in new[] { 1d, 2, 4, 8 })
                    {
                        var from = line.Ahead(line.Start, Math.Max(0, line.Length - span));
                        var to = leg.Ahead(leg.Start, Math.Min(leg.Length, span));
                        steps++;
                        int count = course.Crossed(from, to, TargetHeading(from, to));
                        if (count == 0) continue;
                        crossed++;
                        if (node.Mode != next.Mode) modeCross++;
                        if (node.Action.Length != 0 || node.Commands.Count > 0 || node.SyncPoint.Length != 0 ||
                            node.EditorLayer != next.EditorLayer || count != 1) errors++;
                    }
                    continue;
                }
                int before = taps, failed = past + refused;
                foreach (double speed in new[] { 3d, 6, 10, 14, 18 })
                foreach (int coast in new[] { 0, 12 })
                foreach (double side in new[] { -.7, 0, .7 })
                foreach (double distance in new[] { .9, 2.3, 3.5, 7.8 })
                for (int axis = 0; axis < 45; axis += 5)
                {
                    if (distance > line.Length) continue;
                    var p = line.Ahead(line.Start, line.Length - distance);
                    p = ProjectMotion(p, line.Heading(line.Length - distance) + 90, side);
                    var target = new GroundTarget(line);
                    // Alternate a 20% slowdown with normal speed and vary key-up latency.
                    variableTests++;
                    var q = p;
                    var variable = new GroundTarget(line);
                    for (int k = 0; k < 20 && variable.Position(q) == GroundTarget.State.Short; k++)
                    {
                        if (variable.Tap(q, axis) is not { } pulse) break;
                        variableTaps++;
                        double v = k % 2 == 0 ? .8 * speed : speed;
                        q = ProjectMotion(q, ChordHeading(axis, pulse.First, pulse.Second),
                            v * (pulse.Duration + (k % 2 == 0 ? coast : 12-coast)) / 1000);
                    }
                    if (variable.Position(q) == GroundTarget.State.Past) variablePast++;
                    else if (variable.Position(q) != GroundTarget.State.Arrived) variableRefused++;
                    tests++;
                    for (int k = 0; k < 20 && target.Position(p) == GroundTarget.State.Short; k++)
                    {
                        if (target.Tap(p, axis) is not { } tap) break;
                        taps++;
                        p = ProjectMotion(p, ChordHeading(axis, tap.First, tap.Second), speed * (tap.Duration + coast) / 1000);
                    }
                    if (target.Position(p) == GroundTarget.State.Arrived)
                    {
                        arrived++;
                        double miss = p.DistanceTo(line.End);
                        maximum = Math.Max(maximum, miss);
                        sumError += miss;
                    }
                    else if (target.Position(p) == GroundTarget.State.Past) past++;
                    else refused++;
                }
                details.Add(new { node.Id, taps = taps-before, failed = past+refused-failed });
            }
            Console.WriteLine(JsonSerializer.Serialize(new { file, mapError, nodes = nodes.Length, ground, tests,
                arrived, past, refused, taps, sumError, maximum, steps, crossed, modeCross, stops, variableTests, variablePast, variableRefused, variableTaps, waits, details, errors }));
        }
        return errors == 0 ? 0 : 1;
    }

    private Func<Pose>? _replayFix;

    // Exercise the actual asynchronous movement loop against controlled observations.
    // Input goes exclusively to SoloCheck. No game frame or external script is used.
    private static async Task VerifyGroundReplayAsync()
    {
        var keys = new List<string>();
        var events = new List<string>();
        var game = SoloCheck.GroundReplay(keys);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var nav = new SeatNavigation(AppContext.BaseDirectory, game, deadline.Token) { Diagnostic = events.Add };
        using var movement = new SeatMovement(game);
        var start = new SeatWaypoint(1, new(10,0), "path", "dash", "", "", 0, []);
        var target = new SeatWaypoint(2, default, "target", "dash", "combat_script", "fight_1", 0, [new("attack",A:20)]);
        var wait = target with { Id = 3, SyncPoint = "fight_2", Commands = [new("wait",A:500)] };
        var map = new NavigationMap([start,target,wait],new Dictionary<int, SeatTeleportPoint>());
        nav._bearing.Reset(0);
        // A first tap below the game's response threshold, followed by a full stride.
        nav._replayFix = () => new(new(keys.Count < 4 ? .81 : -.10,0),0,SeatMotion.Normal,0);
        await nav.MoveAsync(target,movement,wait,start,route:map.Controller(1));
        if (!keys.SequenceEqual(["+W","-W","+W","-W"]) || !events.Contains("tap-landed") || movement.Moving)
            throw new InvalidDataException("末步延迟后的停车或松键不符合预期。");
        keys.Clear();
        nav._replayFix = () => new(new(.93,0),null,SeatMotion.Normal);
        await nav.MoveAsync(wait,movement,null,target,route:map.Controller(2));
        long begin = Environment.TickCount64;
        await nav.ExecuteAsync(wait.Commands,null);
        if (keys.Count != 0 || !events.Contains("wait-in-place") || Environment.TickCount64 - begin < 485)
            throw new InvalidDataException("同坐标等待发生移动或丢失时长。");
        // A displaced actor still has to reacquire and move to the original point.
        nav._replayFix = () => new(new(keys.Count == 0 ? 1.65 : .5,0),0,SeatMotion.Normal,0);
        await nav.MoveAsync(wait,movement,null,target,route:map.Controller(2));
        if (!keys.SequenceEqual(["+W","-W"]) || movement.Moving)
            throw new InvalidDataException("脚本造成的实际位移未重新接近。");
        keys.Clear();
        nav.Rendezvous = _ => Task.CompletedTask;
        nav._replayFix = () => new(new(keys.Count == 0 ? .81 : -.1,0),0,SeatMotion.Normal,0);
        try
        {
            await nav.MoveAsync(target,movement,wait,start,route:map.Controller(1));
            throw new InvalidDataException("联机集合点不允许跨线。");
        }
        catch (NavigationFailure e) when (e.Message.Contains("越过目标线") && !movement.Moving) { }
        nav.Rendezvous = null;
        var gate = start with { Id = 2, Point = default };
        var exit = start with { Id = 3, Point = new(33,0) };
        var corner = new NavigationMap([start,gate,exit],new Dictionary<int, SeatTeleportPoint>()).Controller(1)!;
        static Pose Fix(double x) => new(new(x,0),0,SeatMotion.Normal,0);
        int samples = 0;
        nav._replayFix = () => Fix(++samples == 1 ? .4 : -1.6);
        var prior = new MotionPrior(default,1.35);
        long now = Environment.TickCount64;
        prior.Observe(Fix(8.61),now-400,"W");
        prior.Observe(Fix(6.21),now-200,"W");
        prior.Observe(Fix(3.81),now,"W");
        movement.Hold("W",null,false);
        if (!await nav.BrakeAsync(prior,Fix(3.81),movement,default,1.35,course:corner,
                stopAhead:corner.StopAhead(gate,exit)) || !corner.ConfirmedReversal ||
            !events.Contains("gate-brake") || movement.Moving)
            throw new InvalidDataException("折返制动或实测入圈丢失。");
        Console.Error.WriteLine("MoveAsync replay passed: delayed stride, stationary wait, displaced wait, strict rendezvous, measured reversal.");
    }

    // The historical overlay coordinate is a search prior, not independent ground truth.
    internal static int ProbeMinimap(string root)
    {
        Cv2.SetNumThreads(2);
        using var vision = new SeatVision(AppContext.BaseDirectory);
        using var mini = new SeatMapFeatures(AppContext.BaseDirectory, 2048);
        foreach (var path in Directory.EnumerateFiles(root, "*.jpg", SearchOption.AllDirectories).Order())
        {
            var m = Regex.Match(Path.GetFileName(path), @"route-(0[789]|10)_node-(\d+).*_x(-?[\d.]+)_y(-?[\d.]+)_");
            if (!m.Success) continue;
            var prior = new WorldPoint(double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture));
            using var frame = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
            if (frame.Width != 1920 || frame.Height != 1080) throw new InvalidDataException("Expected normalized capture");
            WorldPoint? point = vision.LocateMinimap(mini, frame, prior) is { } fit
                ? SeatMapFeatures.WorldPosition(fit.ToMap(SeatVision.MiniMap.Width / 2d, SeatVision.MiniMap.Height / 2d), 2048) : null;
            Console.WriteLine(JsonSerializer.Serialize(new { route = m.Groups[1].Value, node = m.Groups[2].Value,
                time = Path.GetFileName(path)[..10], delta = point?.DistanceTo(prior) }));
        }
        return 0;
    }
}
#endif
