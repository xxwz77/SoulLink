using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoulLink.CoopSeat;

// A portable route keeps role-dependent action text until the seat is known.
// Guide vertices are steering references, never implicit actions or stops.
internal sealed record SoulRoute(string Format, int Version, string Name, SoulRoute.MapSpec Map,
    SoulRoute.SourceSpec? Source, SoulRoute.Step[] Steps, SoulRoute.Leg[] Legs)
{
    internal sealed record MapSpec(string Name, WorldPoint Min, WorldPoint Max);
    internal sealed record SourceSpec(string Sha256, JsonElement Info);
    internal sealed record Step(int Id, WorldPoint At, string Kind, string Move, string Action, string Arguments, string Sync)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? PointExtension { get; init; }
    }
    internal sealed record Vertex(int StepId, WorldPoint At, string Marker, string Pace, double RunAt, double PreciseAt)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Pulse { get; init; } // v1 only
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Steering { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SprintMode { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Landing? Plunge { get; init; }
        internal string AtDistance(double distance) =>
            PreciseAt > 0 && distance <= PreciseAt ? "precise" :
            Pace == "sprint" && distance <= RunAt ? "run" : Pace;
        internal string MotionAt(double distance) => Pulse && distance > RunAt ? "dash" : AtDistance(distance);
    }
    internal sealed record Landing(WorldPoint Center, double Radius, WorldPoint Avoid,
        double Clearance, double MinY, int WindowMs, double MaxDrift)
    {
        public bool Contains(WorldPoint here) => here.DistanceTo(Center) <= Radius &&
            here.DistanceTo(Avoid) >= Clearance && here.Y >= MinY;
        public bool Stable(WorldPoint last,WorldPoint current) =>
            Contains(last) && Contains(current) && last.DistanceTo(current) <= MaxDrift;
    }
    internal sealed record Corridor(WorldPoint[] Path, double Tolerance, double Limit, double Ahead);
    internal sealed record Leg(int TeleportId, Vertex[] Line, Corridor[] Corridors);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.BasicLatin,System.Text.Unicode.UnicodeRanges.CjkUnifiedIdeographs),
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };
    private static readonly string[] Roles = ["万叶","那维莱特","尼可","茜特菈莉"];
    // Only a signed worker resource bound to the independently checked BGI
    // payload can supply a live route. Never search user-controlled paths.
    internal static SoulRoute Bundled(string input)
    {
        using var original = File.OpenRead(input);
        string hash = Convert.ToHexString(SHA256.HashData(original));
        var id = PotRoutes.Hashes.Single(x => x.Value == hash).Key;
        using var stream = typeof(SoulRoute).Assembly.GetManifestResourceStream($"SoulLink.Route.{id}.slroute.json")
            ?? throw new InvalidDataException("缺少内置路线");
        using var data = new MemoryStream();
        stream.CopyTo(data);
        var file = Parse(data.ToArray());
        if (file.Source?.Sha256 != hash) throw new InvalidDataException("内置路线来源不一致");
        return file;
    }
    internal static SoulRoute Parse(byte[] bytes)
    {
        var route = JsonSerializer.Deserialize<SoulRoute>(bytes, Json) ?? throw new InvalidDataException("路线为空");
        if (route.Format != "SoulLink.Route" || route.Version is not (1 or 2) || route.Map.Name != "Teyvat" ||
            route.Steps.Length == 0 || route.Steps.Any(s => s == null) || route.Legs.Any(l => l == null) ||
            !route.Steps.Where(s => s.Kind == "teleport").Select(s => s.Id).SequenceEqual(route.Legs.Select(l => l.TeleportId)))
            throw new InvalidDataException("路线版本、地图或传送段无效");
        bool Within(WorldPoint p) => p.X >= route.Map.Min.X && p.X <= route.Map.Max.X &&
            p.Y >= route.Map.Min.Y && p.Y <= route.Map.Max.Y;
        if (route.Steps.Any(s => !Within(s.At))) throw new InvalidDataException("节点超出地图范围");
        int index = 0;
        foreach (var leg in route.Legs)
        {
            var ids = new HashSet<int>();
            do { ids.Add(route.Steps[index++].Id); }
            while (index < route.Steps.Length && route.Steps[index].Kind != "teleport");
            foreach (var v in leg.Line)
                if (v == null || !ids.Contains(v.StepId) || !Within(v.At) ||
                    v.Plunge is { } landing && (route.Version<2 || v.Marker!="strategy" ||
                        !route.Steps.Any(s=>s.Id==v.StepId && s.Action=="stop_flying" && s.Move=="fly") ||
                        !Within(landing.Center) || !Within(landing.Avoid) || !landing.Contains(v.At) ||
                        landing.Radius is <=0 or >4 || landing.Clearance is <=0 or >30 ||
                        landing.WindowMs is <240 or >3000 || landing.MaxDrift is <=0 or >1.5) ||
                    route.Version == 2 && (v.Pulse || v.Steering is not ("straight" or "guided" or "strategy") ||
                        (v.Pace == "sprint" ? v.SprintMode is not ("tap" or "hold") : v.SprintMode != null)) ||
                    route.Version == 1 && (v.Steering != null || v.SprintMode != null) ||
                    v.Pulse && (v.Pace != "sprint" || v.RunAt != 17.5) || v.Pace is not ("sprint" or "run" or "precise") || v.RunAt is < 0 or > 60 ||
                    v.PreciseAt is < 0 or > 20 || v.Pace == "sprint" && v.PreciseAt > v.RunAt ||
                    v.Marker is not ("none" or "turn" or "strategy" or "pickup" or "finish"))
                    throw new InvalidDataException("引导点或标记无效");
            foreach (var c in leg.Corridors)
                if (c == null || c.Path.Length < 2 || !c.Path.All(Within) ||
                    !(c.Tolerance > 0 && c.Tolerance < c.Limit && c.Limit <= 20 && c.Ahead is > 0 and <= 60))
                    throw new InvalidDataException("纠偏范围无效");
        }
        return route;
    }

    internal SeatWaypoint[] Compile(string avatar)
    {
        // Both formats go through the same motion, script and synchronization checks.
        var root = JsonSerializer.SerializeToElement(new {
            info = new { map_name = Map.Name, name = Name },
            positions = Steps.Select(s => new { id=s.Id,x=s.At.X,y=s.At.Y,type=s.Kind,move_mode=s.Move,
                action=s.Action,action_params=s.Arguments,sync_point_id=s.Sync,point_ext_params=s.PointExtension })
        });
        return SeatRoute.ReadBgi(root,avatar,[],file:true);
    }

    internal static byte[] FromBgi(byte[] bytes)
    {
        using var doc = SeatRoute.Document(bytes);
        var root = doc.RootElement;
        var info = root.GetProperty("info");
        static string Text(JsonElement e, string key) => e.TryGetProperty(key,out var p) ? p.GetString() ?? "" : "";
        var nodes = SeatRoute.WithPotMeetings(SeatRoute.ReadBgi(root,Roles[0],bytes), bytes);
        var positions = root.GetProperty("positions").EnumerateArray().ToArray();
        if (nodes.Length != positions.Length || nodes.Any(n => n.DirectGlide))
            throw new NotSupportedException("该路线有专用传送或滑翔语义，无法无损转换");
        foreach (var x in positions)
            foreach (var field in x.EnumerateObject())
                if (field.Name is not ("id" or "x" or "y" or "type" or "move_mode" or "action" or "action_params" or "sync_point_id" or "locked" or "point_ext_params"))
                    throw new NotSupportedException("未识别的 BGI 节点字段 " + field.Name);
        var steps = nodes.Select((n,j) => new Step(n.Id,n.Point,n.Type,n.Mode,n.Action,Text(positions[j],"action_params"),n.SyncPoint)
            { PointExtension = positions[j].TryGetProperty("point_ext_params", out var ext) ? ext : null }).ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var legs = SeatNavigation.BuildLegs(nodes,reviewed:false);
        var bounds = steps.Select(s => s.At).Concat(legs.SelectMany(l => l.Line.Select(v => v.At)))
            .Concat(legs.SelectMany(l => l.Corridors.SelectMany(c => c.Path))).ToArray();
        var map = new MapSpec("Teyvat",new(bounds.Min(p=>p.X)-64,bounds.Min(p=>p.Y)-64),
            new(bounds.Max(p=>p.X)+64,bounds.Max(p=>p.Y)+64));
        var file = new SoulRoute("SoulLink.Route",2,Text(info,"name"),map,new(hash,info),steps,legs);
        var output = JsonSerializer.SerializeToUtf8Bytes(file,Json);
        var read = Parse(output);
        foreach (var actor in Roles)
        {
            var expected = SeatRoute.WithPotMeetings(SeatRoute.ReadBgi(root,actor,bytes,file:true), bytes);
            var actual = read.Compile(actor);
            if (actual.Length != expected.Length || expected.Where((n,i) =>
                (n with { Commands = actual[i].Commands }) != actual[i] || !n.Commands.SequenceEqual(actual[i].Commands)).Any())
                throw new InvalidDataException("转换后动作与原路线不一致");
        }
        return output;
    }

    internal static int ConvertFile(string source,string destination)
    {
        try
        {
            if (!Path.IsPathFullyQualified(source) || !Path.IsPathFullyQualified(destination) ||
                !destination.EndsWith(".slroute.json",StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(source).Length > 8*1024*1024) return 2;
            var data = FromBgi(File.ReadAllBytes(source));
            using var output = new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            output.Write(data);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("路线转换失败 " + e.Message);
            return 1;
        }
    }
}

internal sealed partial class SeatNavigation
{
    // The historical offline export and its compatibility fixtures are
    // isolated from playback. The executor only consumes source waypoints.
    private static readonly WorldPoint SnowLaunch = new(3061, 9402);
    private static readonly WorldPoint SnowGlide = new(3041.11, 9391.18);

    // One continuously measured diagonal from the actual spawn to the lip.
    // Keep custom scripts, all flight commands and both rendezvous intact.
    private static SeatWaypoint[] SimplifySnowApproach(SeatWaypoint[] nodes)
    {
        if (nodes.Length < 16 || nodes[10] is not { Id: 11, Type: "teleport" } ||
            nodes[10].Point.DistanceTo(new(3056.45,9414.49)) >= .1 ||
            nodes[11] is not { Id: 12, Type: "path", Mode: "dash", Action: "" } ||
            !Transit(nodes[11]) || nodes[11].Point.DistanceTo(new(3059.31,9416.48)) >= .1 ||
            nodes[12] is not { Id: 13, Type: "orientation", Mode: "walk", Action: "combat_script", SyncPoint: "" } ||
            nodes[12].Point.DistanceTo(new(3063.35,9397.88)) >= .1 ||
            !nodes[12].Commands.SequenceEqual(SeatRoute.Compile(
                "keydown(w),wait(0.3),dash,wait(0.4),dash,wait(1),dash,keyup(w),wait(0.7)", "")) ||
            nodes[13] is not { Id: 14, Mode: "fly", Type: "path", Action: "combat_script", SyncPoint: "" } ||
            nodes[13].Point.DistanceTo(SnowGlide) >= .1 ||
            !nodes[13].Commands.SequenceEqual(SeatRoute.Compile("wait(0.4),j,wait(1.2),j", "")) ||
            nodes[14] is not { Id: 15, Mode: "fly", Action: "stop_flying" })
            return nodes;
        return [..nodes[..11], nodes[11] with { Point = SnowLaunch }, ..nodes[13..]];
    }

    private static readonly WorldPoint RackTop = new(2686.4, 9324.0);
    private static readonly WorldPoint RackAisle = new(2682.0, 9329.2);
    private static readonly WorldPoint IceBend = new(2684.0, 9397.4);

    // Reviewed right-hand passage around the ice. A diagonal from the old
    // start clips the ice, but going too far east runs off the platform.
    private static WorldPoint IcePassAim(WorldPoint here, WorldPoint goal)
    {
        double eastLimit = 2687.4 + Math.Max(0, 9396.3 - here.Y);
        if (here.X >= eastLimit - .25)
            return new(here.X - .9, here.Y - 2.8);
        if (here.X < 2686 && here.Y > 9394.5) return new(2686.7, 9396.0);
        if (here.X < 2689 && here.Y > 9392.5) return new(2689.7, 9393.5);
        return goal;
    }

    // Keep the turn on the open street side of the lamp and the railing.
    // Do not move action, synchronization or takeoff points.
    private static void ApplyStreetGuides(SeatWaypoint[] nodes)
    {
        if (nodes.Length >= 6 && WestLedge(nodes[3], nodes[4]) &&
            nodes[2] is { Type: "orientation", Commands: [{ Name: "keydown", Key: "W" },
                { Name: "wait" }, { Name: "click", Key: "right" }, { Name: "keyup", Key: "W" }, { Name: "wait" }] })
        {
            // Drop onto the lower deck with a bounded walk. The old climb
            // point lay past the pot and aimed directly at the outside rail.
            nodes[2] = nodes[2] with { Commands = [new("keydown","W"), new("wait", A: 620),
                new("keyup","W"), new("wait", A: 1000)] };
            nodes[4] = nodes[4] with { Mode = "walk" };
            if (WaitAtSamePot(nodes[4], nodes[5])) nodes[5] = nodes[5] with { Mode = "walk" };
        }
        // 07: square up to the low wall between the buttress and ice.
        if (nodes.Length >= 10 && WestBoulderRoute(nodes[6], nodes[7]) &&
            nodes[8] is { Id: 9, Mode: "jump", Action: "" } && Transit(nodes[8]) &&
            nodes[8].Point.DistanceTo(new(2764.34, 9410.79)) < 0.1 &&
            nodes[9].Point.DistanceTo(new(2765.60, 9403.01)) < 0.1)
            {
            nodes[7] = nodes[7] with { Point = WestRunUp };
            nodes[8] = nodes[8] with { Point = WestRail };
        }

        if (nodes.Length > 7 && IsIceGate(nodes[4], nodes[5]) &&
            nodes[6] is { Id: 7, Type: "path", Mode: "dash", Action: "", SyncPoint: "", Commands.Count: 0 } &&
            nodes[6].Point.DistanceTo(new(2661.71, 9454.07)) < 0.1 &&
            nodes[7].Point.DistanceTo(new(2665.95, 9440.75)) < 0.1)
            nodes[6] = nodes[6] with { Point = new(2666.6, 9454.2) };

        if (nodes.Length > 10 && IsIceGate(nodes[4], nodes[5]) &&
            nodes[9] is { Id: 10, Type: "path", Mode: "dash", Action: "", SyncPoint: "", Commands.Count: 0 } &&
            nodes[9].Point.DistanceTo(new(2648.26, 9458.00)) < 0.1 &&
            nodes[10].Point.DistanceTo(new(2650.89, 9440.04)) < 0.1)
        {
            // The original stair base is inside the two posts.
            if (Transit(nodes[10])) nodes[10] = nodes[10] with { Point = new(2649.2, 9440.04) };
        }

        if (nodes.Length >= 23 && IsIceGate(nodes[4], nodes[5]) &&
            nodes[20] is { Id: 21, Mode: "dash" } && Transit(nodes[20]) &&
            nodes[20].Point.DistanceTo(new(2684.26, 9395.89)) < .1 &&
            nodes[21] is { Id: 22, Mode: "jump" } && Transit(nodes[21]) &&
            nodes[21].Point.DistanceTo(new(2694.03, 9388.98)) < .1 &&
            nodes[22].Point.DistanceTo(new(2695.67, 9386.13)) < .1)
            nodes[20] = nodes[20] with { Point = IceBend };

        // The pot is on top of the wooden stand. Approach from the
        // crate side, climb the face and step onto the platform.
        if (nodes.Length >= 30 && IsIceGate(nodes[4], nodes[5]) &&
            nodes[27] is { Id: 28, Mode: "walk", Action: "" } && Transit(nodes[27]) &&
            nodes[28] is { Id: 29, Mode: "jump", Action: "" } && Transit(nodes[28]) &&
            nodes[27].Point.DistanceTo(new(2692.87, 9324.99)) < 0.1 &&
            nodes[28].Point.DistanceTo(new(2686.83, 9323.70)) < 0.1 &&
            nodes[29].Point.DistanceTo(new(2682.94, 9324.75)) < 0.1)
        {
            nodes[27] = nodes[27] with { Point = new(2692.3, 9324.6) };
            nodes[28] = nodes[28] with { Point = RackTop };
        }

        // Leave the glider above the open snow. The old point can put
        // the actor under the west overhang, facing into the rock.
        if (nodes.Length >= 16 && nodes[14] is { Id: 15, Mode: "fly", Action: "stop_flying" } &&
            nodes[13].Point.DistanceTo(new(3041.11,9391.18)) < .1 &&
            nodes[14].Point.DistanceTo(new(3025.75,9384.50)) < .1 &&
            nodes[15].Point.DistanceTo(new(3028.24,9377.12)) < .1)
            nodes[14] = nodes[14] with { Point = SnowGlideAim };

        // Turn over the gap before the opposite wall catches the glider.
        if (nodes.Length > 16 && IsIceGate(nodes[4], nodes[5]) &&
            nodes[15] is { Id: 16, Mode: "fly", Action: "" } && Transit(nodes[15]) &&
            nodes[16] is { Id: 17, Mode: "fly" } && Transit(nodes[16]) &&
            nodes[15].Point.DistanceTo(new(2686.36, 9446.03)) < 0.1 &&
            nodes[16].Point.DistanceTo(new(2675.66, 9440.67)) < 0.1)
        {
            nodes[15] = nodes[15] with { Point = new(2682.7, 9452.2) };
            nodes[16] = nodes[16] with { Point = new(2682.5, 9440.7) };
        }
    }

    // 08: the east gate's ice spur catches the runner at (2725, 9477)
    // if forward is held while turning out of the first fight.
    private static bool IsIceGate(SeatWaypoint? from, SeatWaypoint to) =>
        from is { Id: 5, Type: "path", Mode: "dash" } && to is { Id: 6, Type: "path", Mode: "dash" } &&
        from.Point.DistanceTo(new(2736.07, 9487.57)) < 0.1 && to.Point.DistanceTo(new(2671.76, 9461.88)) < 0.1;

    private static bool DoorJumpAligned(WorldPoint entry, WorldPoint exit, WorldPoint point, double? arrow) =>
        arrow is double moving && point.DistanceTo(exit) <= entry.DistanceTo(exit) + 1 &&
        (Math.Abs(SeatVision.AngleDifference(TargetHeading(entry, exit), moving)) <= 23 ||
         Math.Abs(SeatVision.AngleDifference(TargetHeading(point, exit), moving)) <= 25);

    // 07 crosses a ridge immediately before the first pot. The rail is
    // only one running step beyond the target.
    private static bool WestLedge(SeatWaypoint? from, SeatWaypoint to) =>
        from is { Id: 4, Type: "path", Mode: "climb" } && from.Point.DistanceTo(new(2803.67, 9461.35)) < 0.1 &&
        to is { Id: 5, Type: "target", SyncPoint: "fight_1" } && to.Point.DistanceTo(new(2801.74, 9463.41)) < 0.1;

    private static readonly WorldPoint StairOpening = new(2654.6,9452.15);
    // Hold the open strip until past the stair post. Turning directly to
    // the foot from the lip makes the wall catch the character mid-jump.
    private static WorldPoint StairApproachAim(WorldPoint here) =>
        here.X > 2656 ? StairOpening :
        here.X > 2651.9 ? new(2651.0,9452.2) : EastStairEntry;
    private static readonly WorldPoint EastLampPass = new(2753,9474.2);
    private static readonly WorldPoint SnowDoor = new(2971.2,9402.55);
    private static readonly WorldPoint RailExit = new(2666.6, 9458.8);
    private static readonly WorldPoint WestRunUp = new(2761.9, 9417.7);
    private static readonly WorldPoint WestRail = new(2764.7, 9411.5);
    private static readonly WorldPoint WestPass = new(2771.3, 9428.3);
    private static bool WestBoulder(SeatWaypoint? from, SeatWaypoint to, WorldPoint? here) =>
        (WestBoulderRoute(from, to) || (to.Point == WestRunUp || to.Point == WestApproach) && from is { Id: 7, Type: "teleport" }) && here is { X: > 2770, Y: > 9432.5 };

    private static bool WestBoulderRoute(SeatWaypoint? from, SeatWaypoint to) =>
        from is { Id: 7, Type: "teleport" } && from.Point.DistanceTo(new(2763.76, 9453.85)) < 0.1 &&
        to is { Id: 8, Mode: "dash" } && Transit(to) && to.Point.DistanceTo(new(2760.33, 9417.90)) < 0.1;

    private static bool IsNarrowDoor(SeatWaypoint? from, SeatWaypoint? to) =>
        from is { Id: 6, Type: "target", Mode: "walk" } && to is { Id: 7, Type: "path", Mode: "jump" } &&
        from.Point.DistanceTo(new(2966.94, 9402.73)) < 0.1 && to.Point.DistanceTo(new(2972.59, 9400.14)) < 0.1;

    // 09: the straight line from the near edge of the arrival circle
    // clips the pillar. Use the observed open side until the runner clears it.
    private static bool IsPillarExit(SeatWaypoint? from, SeatWaypoint? to) =>
        from is { Type: "path", Mode: "jump", Id: 6 } && to is { Type: "path", Mode: "dash", Id: 7 } &&
        from.Point.DistanceTo(new(2436.29, 9253.18)) < 0.1 && to.Point.DistanceTo(new(2470.21, 9279.65)) < 0.1;

    private static bool CanStepAroundPot(SeatWaypoint node, SeatMotion motion, double distance) =>
        node is { Type: "target", Mode: "dash" or "run" or "walk", Action: "combat_script" } &&
        node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal) && motion == SeatMotion.Normal && distance > 4;

    private static WorldPoint StairBearingPoint(SeatWaypoint node, WorldPoint here) =>
        node.Id == 12 && here.X < 2658.5 ? new(2659.5, 9439.8) :
        node.Id == 13 && here.Y < 9449.0 ? new(2660.3, 9451.5) : node.Point;

    private static double EscapeHeading(SeatWaypoint node, WorldPoint here, double? normal, int attempt)
    {
        // Fixed lanes recorded from the route, never inferred from scenery.
        if (node.Id == 30 && node.Point.DistanceTo(new(2682.94, 9324.75)) < 0.1)
            return here.X > 2686 ? 0 : 270;
        if (node.Id == 11 && node.Point.DistanceTo(new(2649.2, 9440.04)) < 0.1)
            return here.X > 2650 ? 0 : 90;
        if (node.Id == 12 && node.Point.DistanceTo(new(2663.04, 9442.36)) < 0.1)
            return here.Y > 9442 ? 90 : 180;
        if (node.Point == RailExit) return 270;
        double goal = TargetHeading(here, node.Point);
        if (normal is not double face) return goal + (attempt % 2 == 1 ? 90 : -90);
        double diff = SeatVision.AngleDifference(goal, face);
        if (Math.Abs(diff) > 115) return goal;
        int side = diff >= 0 ? 1 : -1;
        return face + side * (attempt % 2 == 1 ? 110 : -110);
    }

    private static bool PreciseApproach(SeatWaypoint node, SeatWaypoint? next) =>
        node.Type == "target" && node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal) ||
        Transit(node) && node.Mode == "dash" && next is { Type: "path", Mode: "walk" or "fly" };

    // A second barrier at the same pot keeps its script and loot rendezvous.
    // It does not require a second precision approach during the skill animation.
    private static bool WaitAtSamePot(SeatWaypoint? previous, SeatWaypoint node) =>
        previous is { Type: "target", Action: "combat_script" } &&
        node is { Type: "target", Action: "combat_script", Commands: [{ Name: "wait" }] } &&
        previous.Point == node.Point && previous.SyncPoint.StartsWith("fight_", StringComparison.Ordinal) &&
        node.SyncPoint.StartsWith("fight_", StringComparison.Ordinal);

    internal static SoulRoute.Leg[] BuildLegs(SeatWaypoint[] nodes,bool reviewed)
    {
        if (reviewed)
        {
            ApplyStreetGuides(nodes);
            nodes = SimplifySnowApproach(nodes);
            ApplyInspectionGuides(nodes);
        }
        var legs = new List<SoulRoute.Leg>();
        for (int j=0;j<nodes.Length;++j)
            if (nodes[j].Type == "teleport")
                legs.Add(new RouteProjection(nodes,j+1,reviewed && WestDescent(nodes),reviewed:reviewed).Export(nodes,j,reviewed));
        return legs.ToArray();
    }
}
