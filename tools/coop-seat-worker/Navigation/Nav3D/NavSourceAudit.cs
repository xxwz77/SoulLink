using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace SoulLink.CoopSeat;

// Post-conversion diagnostic only. Bind the exact triangle, including all
// duplicate placements. A declared state is a lead, not an instruction to
// remove an obstacle. Neither the compiler nor the matcher reads this report.
internal static class NavSourceAudit
{
    private sealed record Origin(int TriangleIndex, byte Exposure, string Kind, string State,
        string? Source, int? Index, int? Row, string? Block, string? Name, int? Original, int? Collision);

    internal static int Run(string report, string folder, string? compiled = null)
    {
        using var mesh = File.OpenRead(Path.Combine(compiled ?? folder, "map", "exterior.slm"));
        var hash = Convert.ToHexString(SHA256.HashData(mesh));
        List<(string File, string Scope, int TeleportNodeId, int NodeId, int EncounteredAt,
            NavCollision Hit)> conflicts = [];
        foreach (var line in File.ReadLines(report))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            if (!row.TryGetProperty("Route", out var route)) continue;
            if (row.GetProperty("Profile").GetProperty("Exterior").GetString() != hash)
                throw new InvalidDataException("原始数据对应的外表面与报告不一致。");
            string file = row.GetProperty("File").GetString() ?? "";
            void Add(string scope, NavBreak failure) =>
                conflicts.Add((file, scope, failure.TeleportNodeId, failure.NodeId, failure.EncounteredAt,
                    failure.Collision!));
            foreach (var section in route.GetProperty("Sections").EnumerateArray())
            {
                if (section.GetProperty("Failure").Deserialize<NavBreak>(NavOffline.Json)
                    is { Collision: not null } failure)
                    Add("Geometry", failure);
                if (section.TryGetProperty("DiagnosticBreak", out var extra) &&
                    extra.Deserialize<NavBreak>(NavOffline.Json) is { Collision: not null } diagnostic)
                    Add("Diagnostic", diagnostic);
            }
            // Later BGI actions are still useful to inspect after an earlier
            // break. Never attribute a local probe to a reachable TP prefix.
            if (row.TryGetProperty("ApproachDiagnostics", out var approaches))
            foreach (var x in approaches.EnumerateArray())
            {
                if (x.GetProperty("BlockedAt").ValueKind == JsonValueKind.Number &&
                    x.GetProperty("Collision").Deserialize<NavCollision>(NavOffline.Json) is { } hit)
                {
                    int at = x.GetProperty("BlockedAt").GetInt32();
                    conflicts.Add((file, "Approach", x.GetProperty("Teleport").GetInt32(), at, at, hit));
                }
            }
            if (row.TryGetProperty("IsolatedDiagnostics", out var isolated))
            foreach (var x in isolated.EnumerateArray())
            {
                if (x.GetProperty("Collision").Deserialize<NavCollision>(NavOffline.Json) is not { } hit) continue;
                int id = x.GetProperty("NodeIds")[0].GetInt32();
                int at = x.TryGetProperty("EncounteredAt", out var atNode) ? atNode.GetInt32() : id;
                if (x.TryGetProperty("TeleportNodeId", out var spawn))
                    conflicts.Add((file, "Isolated", spawn.GetInt32(), id, at, hit));
            }
        }
        if (conflicts.Count == 0) return 0;
        var sources = conflicts.Select(c => c.Hit.Face).Distinct()
            .ToDictionary(f => f, _ => new List<Origin>());
        using var raw = File.OpenRead(Path.Combine(folder, "source.bin"));
        using var exposure = File.OpenRead(Path.Combine(compiled ?? folder, "exposure.bin"));
        using var manifest = File.OpenRead(Path.Combine(folder, "map", "placements.json.gz"));
        Dictionary<int, float> cuts = [];
        if (compiled != null || File.Exists(Path.Combine(folder, "scene.json")))
        {
            using var scene = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(compiled ?? folder, "scene.json")));
            var id = scene.RootElement;
            int version = id.GetProperty("Version").GetInt32();
            if (version is not (1 or 2) || id.GetProperty("Exterior").GetString() != hash ||
                id.GetProperty("Exposure").GetString() != NavMapBuild.Digest(exposure) ||
                id.GetProperty("Raw").GetString() != NavMapBuild.Digest(raw) ||
                id.GetProperty("Placements").GetString() != NavMapBuild.Digest(manifest))
                throw new InvalidDataException("地图制作输入或外表面已变更。");
            if (version == 2)
            {
                using var file = File.OpenRead(Path.Combine(compiled ?? folder, "cuts.bin"));
                if (id.GetProperty("Cuts").GetString() != NavMapBuild.Digest(file) ||
                    file.Length % 8 != 0 || file.Length / 8 > exposure.Length)
                    throw new InvalidDataException("外表面裁切记录已变更。");
                using var reader = new BinaryReader(file);
                while (file.Position < file.Length)
                {
                    int index = reader.ReadInt32();
                    float level = reader.ReadSingle();
                    if (index < 0 || index >= exposure.Length || !float.IsFinite(level) || !cuts.TryAdd(index, level))
                        throw new InvalidDataException("外表面裁切记录无效。");
                }
            }
        }
        using var gzip = new GZipStream(manifest, CompressionMode.Decompress);
        using var records = JsonDocument.Parse(gzip);
        Collect(raw, exposure, records.RootElement, sources, cuts);
        foreach (var c in conflicts)
        {
            var hit = c.Hit;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                c.File, c.Scope, c.TeleportNodeId, c.NodeId, c.EncounteredAt, hit.FootAtContact,
                Exterior = hash, Candidates = sources[hit.Face], RequiresSceneConfirmation = true
            }, NavOffline.Json));
        }
        return sources.Values.Any(s => s.Count != 1) ? 1 : 0;
    }

    private static void Collect(Stream raw, Stream exposure, JsonElement records, Dictionary<NavFace, List<Origin>> sources,
        Dictionary<int, float>? cuts = null)
    {
        using var faces = new BinaryReader(new BufferedStream(raw));
        using var flags = new BufferedStream(exposure);
        if (!faces.ReadBytes(4).AsSpan().SequenceEqual("SLM1"u8) || exposure.Length * 36 + 4 != raw.Length)
            throw new InvalidDataException("源三角面与外表面分类数量不符。");
        Vector3 Point() => new(faces.ReadSingle(), faces.ReadSingle(), faces.ReadSingle());
        int cursor = 0;
        foreach (var item in records.EnumerateArray())
        {
            int count = item.GetProperty("count").GetInt32();
            if (cursor != item.GetProperty("start").GetInt32() || count < 0 || count > exposure.Length - cursor)
                throw new InvalidDataException("摆位区间不连续或越界。");
            for (int i = 0; i < count; i++, cursor++)
            {
                var face = new NavFace(Point(), Point(), Point());
                int flag = flags.ReadByte();
                if (flag is < 0 or > 2) throw new InvalidDataException("外表面分类无效。");
                if (cuts != null && cuts.TryGetValue(cursor, out var level))
                {
                    if (flag == 0 || !NavSpaceMap.TryTrim(face, level, out var cut))
                        throw new InvalidDataException("无法复原外表面裁切记录。");
                    Match(cut.First);
                    if (cut.Second is { } other) Match(other);
                }
                else if (flag != 0) Match(face);

                void Match(NavFace candidate)
                {
                    if (!sources.TryGetValue(candidate, out var matches)) return;
                    string? Text(string key) => item.TryGetProperty(key, out var field) ? field.GetString() : null;
                    int? Id(string key) => item.TryGetProperty(key, out var field) ? field.GetInt32() : null;
                    matches.Add(new(cursor, (byte)flag, Text("kind") ?? "unknown", Text("state") ?? "unknown",
                        Text("source"), Id("index"), Id("row"), Text("block"), Text("name"), Id("original"), Id("collision")));
                }
            }
        }
        if (cursor != exposure.Length) throw new InvalidDataException("摆位未覆盖所有源三角面。");
    }

    internal static void Verify()
    {
        var triangle = new NavFace(Vector3.Zero, Vector3.UnitY, Vector3.UnitZ);
        using var manifest = JsonDocument.Parse("""
            [{"start":0,"count":1,"state":"event","row":4},
             {"start":1,"count":1,"state":"mutable","row":5},
             {"start":2,"count":1,"state":"permanent","row":6}]
            """);
        byte[] Data()
        {
            using var output = new MemoryStream();
            using var writer = new BinaryWriter(output);
            writer.Write("SLM1"u8);
            for (int i = 0; i < 3; i++)
                foreach (var p in new[] { triangle.A, triangle.B, triangle.C })
                {
                    writer.Write(p.X);
                    writer.Write(p.Y);
                    writer.Write(p.Z);
                }
            return output.ToArray();
        }
        var found = new Dictionary<NavFace, List<Origin>> { [triangle] = [] };
        Collect(new MemoryStream(Data()), new MemoryStream([0, 1, 2]), manifest.RootElement, found);
        if (found[triangle] is not [{ Row: 5, State: "mutable" }, { Row: 6, State: "permanent" }])
            throw new InvalidDataException("碰撞追溯误选了未暴露面或丢失重复摆位。");
        if (!NavSpaceMap.TryTrim(triangle, .5f, out var part))
            throw new InvalidDataException("裁切交线丢失。");
        found[part.First] = [];
        found[triangle].Clear();
        Collect(new MemoryStream(Data()), new MemoryStream([0, 1, 2]), manifest.RootElement, found, new() { [1] = .5f });
        if (found[triangle] is not [{ Row: 6 }] || found[part.First] is not [{ Row: 5, TriangleIndex: 1 }])
            throw new InvalidDataException("裁切面未追溯至原始摆位。");
        try { Collect(new MemoryStream(Data()), new MemoryStream([1, 1]), manifest.RootElement, found); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("源面数量冲突未被识别。");
    }
}
