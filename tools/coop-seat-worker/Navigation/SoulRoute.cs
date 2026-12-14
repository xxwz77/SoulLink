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
    internal sealed record Step(int Id, WorldPoint At, string Kind, string Move, string Action, string Arguments, string Sync);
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
            info = new { map_name = Map.Name },
            positions = Steps.Select(s => new { id=s.Id,x=s.At.X,y=s.At.Y,type=s.Kind,move_mode=s.Move,
                action=s.Action,action_params=s.Arguments,sync_point_id=s.Sync })
        });
        return SeatRoute.ReadBgi(root,avatar,[]);
    }

    internal static byte[] FromBgi(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = doc.RootElement;
        var info = root.GetProperty("info");
        static string Text(JsonElement e, string key) => e.TryGetProperty(key,out var p) ? p.GetString() ?? "" : "";
        var nodes = SeatRoute.ReadBgi(root,Roles[0],bytes);
        var positions = root.GetProperty("positions").EnumerateArray().ToArray();
        if (nodes.Length != positions.Length || nodes.Any(n => n.DirectGlide))
            throw new NotSupportedException("该路线有专用传送或滑翔语义，无法无损转换");
        foreach (var x in positions)
            foreach (var field in x.EnumerateObject())
                if (field.Name is not ("id" or "x" or "y" or "type" or "move_mode" or "action" or "action_params" or "sync_point_id" or "locked"))
                    throw new NotSupportedException("未识别的 BGI 节点字段 " + field.Name);
        var steps = nodes.Select((n,j) => new Step(n.Id,n.Point,n.Type,n.Mode,n.Action,Text(positions[j],"action_params"),n.SyncPoint)).ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var legs = SeatNavigation.BuildLegs(nodes,PotRoutes.Hashes.ContainsValue(hash));
        var bounds = steps.Select(s => s.At).Concat(legs.SelectMany(l => l.Line.Select(v => v.At)))
            .Concat(legs.SelectMany(l => l.Corridors.SelectMany(c => c.Path))).ToArray();
        var map = new MapSpec("Teyvat",new(bounds.Min(p=>p.X)-64,bounds.Min(p=>p.Y)-64),
            new(bounds.Max(p=>p.X)+64,bounds.Max(p=>p.Y)+64));
        var file = new SoulRoute("SoulLink.Route",2,Text(info,"name"),map,new(hash,info),steps,legs);
        var output = JsonSerializer.SerializeToUtf8Bytes(file,Json);
        var read = Parse(output);
        foreach (var actor in Roles)
        {
            var expected = SeatRoute.ReadBgi(root,actor,bytes);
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
                legs.Add(new PotRouteMap(nodes,j+1,reviewed && WestDescent(nodes),reviewed:reviewed).Export(nodes,j,reviewed));
        return legs.ToArray();
    }
}
