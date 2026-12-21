using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace SoulLink.CoopSeat;

// Only the offline build can export a presentation. Re-read the original
// instructions and re-check both kinds of geometry before serialising them.
// A viewing file is neither a navigation cache nor an executor input.
internal static class NavExhibit
{
    internal static int Write(string report, string catalogPath, string meshPath,
        string output, string[] originals)
    {
        if (originals.Length == 0) throw new InvalidDataException("缺少原始路线。");
        var inputs = originals.ToDictionary(f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
        var bytes = File.ReadAllBytes(catalogPath);
        var catalog = new NavAnchorCatalog(bytes);
        var catalogHash = Convert.ToHexString(SHA256.HashData(bytes));
        using var source = File.OpenRead(meshPath);
        var meshHash = Convert.ToHexString(SHA256.HashData(source));
        source.Position = 0;
        var map = NavSurface.Read(source);
        List<object> routes = [];
        bool complete = true;
        foreach (string line in File.ReadLines(report))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            var id = row.GetProperty("Source").GetString()!;
            var profile = row.GetProperty("Profile");
            if (!inputs.Remove(id, out var file) ||
                profile.GetProperty("Format").GetString() != "Nav3D.RouteAudit.2" ||
                profile.GetProperty("Catalog").GetString() != catalogHash ||
                profile.GetProperty("Exterior").GetString() != meshHash)
                throw new InvalidDataException("路线、传送目录或外表面摘要不一致。");
            var data = File.ReadAllBytes(file);
            if (Convert.ToHexString(SHA256.HashData(data)) != id) throw new InvalidDataException("原文件读取时发生变更。");
            var nodes = SeatRoute.ParseNavFile(data, out _, null, out var retries);
            using var sourceDoc = JsonDocument.Parse(data.AsMemory(data.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var title = sourceDoc.RootElement.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
            var index = nodes.ToDictionary(n => n.Id);
            var route = row.GetProperty("Route").Deserialize<NavRoute>(NavOffline.Json)!;
            NavVerifier.CheckPrefixes(route, nodes, catalog, map, profile.GetProperty("AnchorToleranceMetres").GetSingle());
            var approaches = row.GetProperty("ApproachDiagnostics").Deserialize<NavApproach.Result[]>(NavOffline.Json)!;
            List<object> sections = [];
            int first = 0;
            complete &= route.GroundGeometryComplete;
            foreach (var sec in route.Sections)
            {
                int end = first + 1;
                while (end < nodes.Length && nodes[end].Type != "teleport") end++;
                var original = sec.Geometry?.Legs.ToArray() ?? [];
                var selected = sec.Diagnostic?.Legs.ToArray() ?? original;
                var trial = approaches.SingleOrDefault(c => c.Teleport == sec.TeleportNodeId);
                var anchor = sec.Geometry?.Anchor;
                NavLeg[] approach = [];
                HashSet<int> transit = [];
                List<object> slopeTests = [];
                const string pending = "已按原动作试算至段末，尚未完成运动标定及整段验收。";
                int? blocked = sec.DiagnosticBreak?.EncounteredAt ?? (sec.Diagnostic == null ? sec.Failure?.EncounteredAt : null);
                string? reason = sec.DiagnosticBreak?.Reason ?? (sec.Failure == null ? null : sec.Diagnostic == null ? sec.Failure.Reason : pending);
                var obstruction = (sec.DiagnosticBreak ?? (sec.Diagnostic == null ? sec.Failure : null))?.Collision;
                if (trial != null && anchor.HasValue && sec.Failure != null)
                {
                    int stop = trial.Chain.Length == 0 ? first + 1 :
                        Array.FindIndex(nodes, first + 1, end - first - 1, n => n.Id == trial.Chain[^1].Last) + 1;
                    if (stop <= first || (stop == end) != (trial.BlockedAt == null))
                        throw new InvalidDataException("候选终点与首断不一致。");
                    NavApproach.Check(trial.Chain, nodes, first, end, stop, anchor.Value, map);
                    var alt = trial.Chain.SelectMany(s => s.Legs).ToArray();
                    int advantage = alt.Select(l => l.NodeId).Distinct().Count() - selected.Select(l => l.NodeId).Distinct().Count();
                    if (advantage > 0 || advantage == 0 && trial.Unfinished.Length > 0)
                    {
                        selected = alt;
                        transit = trial.Chain.Where(s => s.TransitTrial).Select(s => s.First).ToHashSet();
                        foreach (var step in trial.Chain.Where(s => s.TransitTrial))
                        {
                            int at = Array.FindIndex(nodes, first + 1, end - first - 1, n => n.Id == step.First);
                            // Replay the same saved curve, never regenerate endpoints
                            // or select an unrelated solution at a different grade.
                            var degrees = Math.Acos(NavSurface.ReferenceNormal) * 180 / Math.PI;
                            var upper = Math.Atan(NavSurface.SoleGrade) * 180 / Math.PI;
                            var tests = new List<object>();
                            foreach (var limit in Enumerable.Range((int)Math.Ceiling(degrees * 10),
                                (int)Math.Floor(upper * 10) - (int)Math.Ceiling(degrees * 10) + 1)
                                .Select(k => k / 10d).Prepend(degrees).Append(upper))
                            {
                                string? error = null;
                                try
                                {
                                    var test = limit == degrees ? map : limit == upper ? map.TransitTrial : map.TrialThrough(limit);
                                    NavVerifier.CheckGroup(test, step.Legs[0].Points[0], [nodes[at]],
                                        at + 1 < end ? nodes[at+1] : null, step.Legs, step.Contact, step.FirstContact);
                                }
                                catch (Exception e) when (NavCompiler.IsBreak(e)) { error = e.Message; }
                                tests.Add(new { limit, error });
                            }
                            slopeTests.Add(new { node = step.First, tests });
                        }
                        blocked = trial.BlockedAt;
                        reason = trial.Reason ?? pending;
                        obstruction = trial.Collision;
                        if (trial.Unfinished.Length != 0)
                        {
                            if (stop >= end || blocked != nodes[stop].Id) throw new InvalidDataException("未完成段节点不符。");
                            var at = alt.Length == 0 ? anchor.Value : alt[^1].Points[^1];
                            approach = NavApproach.BeforeContact(map, nodes[stop], at, out var strike);
                            if (strike?.Hit != obstruction || !JsonSerializer.SerializeToUtf8Bytes(approach, NavOffline.Json)
                                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(trial.Unfinished, NavOffline.Json)))
                                throw new InvalidDataException("未完成段或首次碰撞不能复现。");
                        }
                    }
                }
                int verified = 0;
                while (verified < original.Length && verified < selected.Length &&
                    original[verified].NodeId == selected[verified].NodeId &&
                    original[verified].Motion == selected[verified].Motion &&
                    original[verified].Points.SequenceEqual(selected[verified].Points) &&
                    original[verified].Command == selected[verified].Command &&
                    original[verified].DurationMs == selected[verified].DurationMs &&
                    !transit.Contains(selected[verified].NodeId) && selected[verified].Uncertainty == null) verified++;
                var visible = selected.Concat(approach).ToArray();
                var legs = visible.Select((l,i) =>
                {
                    var node = index[l.NodeId];
                    double length = 0;
                    for (int k = 1; k < l.Points.Length; k++)
                        length += Vector3.Distance(l.Points[k-1], l.Points[k]);
                    // Unscripted ground playback is a viewing speed. It never
                    // participates in feasibility, pose matching or input.
                    double duration = l.Air?.Seconds ?? (l.DurationMs is int ms ? ms * .001 :
                        length / (node.Mode == "dash" ? 8.15 : 5.72));
                    return new { node = l.NodeId, motion = l.Motion.ToString(), points = l.Points.Select(Point),
                        duration, mode = node.Mode, action = node.Action, transitTrial = transit.Contains(l.NodeId),
                        partial = i >= selected.Length, command = l.Command, authorXY = new[] { node.Point.X, node.Point.Y },
                        air = l.Air == null ? null : new { entry = l.Air.Entry.ToString(), exit = l.Air.Exit.ToString(),
                            key = l.Air.Space.ToString(), cause = l.Air.Trigger },
                        note = (transit.Contains(l.NodeId) ? "连续坡面接触试算，坡度能力未标定。 " : "") +
                            (retries.Contains(l.NodeId) ? "按定位成功分支回放。 " : "") +
                            (l.Uncertainty ?? (l.AvatarBranchOnly ? "具名策略由原执行器负责" : "")) };
                }).ToArray();
                var centres = visible.SelectMany(l => l.Points).Prepend(anchor ?? default);
                var mesh = anchor.HasValue ? map.ExhibitMesh(centres) : [];
                var reached = selected.Select(l => l.NodeId).ToHashSet();
                // Each missing target gets an independent column query.
                // Sort by height for inspection, never infer a connection
                // or pick the closest floor. Never draw an actor here.
                var detached = nodes[(first+1)..end].Where(n => !reached.Contains(n.Id))
                    .Select(n =>
                    {
                        var xy = NavCompiler.Target(n);
                        var supports = map.LocalSupports(xy).OrderByDescending(p => p.Z);
                        return new { node = n.Id, mode = n.Mode, action = n.Action, xy = new[] {xy.X,xy.Y},
                            layers = supports.Select(p => new { z = p.Z, mesh = map.ExhibitMesh([p], 5) }).ToArray() };
                    }).ToArray();
                sections.Add(new { teleport = sec.TeleportNodeId, anchor = anchor is {} a ? Point(a) : null,
                    legs, verifiedLegs = verified, blocked, reason, mesh, certified = sec.Failure == null,
                    count = end - first - 1, reached = reached.Count, detached, slopeTests,
                    impact = obstruction is {} hit ? Point(hit.FootAtContact) : null,
                    impactFace = obstruction?.Face is {} face ? new[] { Point(face.A), Point(face.B), Point(face.C) } : null });
                Console.WriteLine($"{Path.GetFileName(file)} · 传送 {sec.TeleportNodeId} · 复验前缀 {verified} 动作段 · " +
                    $"预览 {selected.Select(l=>l.NodeId).Distinct().Count()}/{end-first-1} 个原节点 · " +
                    $"局部三角面 {mesh.Length / 40} · {reason ?? "通过"}");
                first = end;
            }
            routes.Add(new { name = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(file) : title,
                source = id, recognitionRetryNodes = retries, sections });
        }
        if (inputs.Count != 0) throw new InvalidDataException("报告遗漏输入路线。");
        using var destination = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(destination, new { routes, meshHash, catalogHash, referenceNormalZ = NavSurface.ReferenceNormal });
        return complete ? 0 : 1;
    }
    private static float[] Point(Vector3 p) => [p.X, p.Y, p.Z];
}

internal sealed partial class NavSurface
{
    // Presentation-only crop from the same BVH. Preserve world coordinates
    // and expose each triangle once; never use cropped geometry in the solver.
    internal byte[] ExhibitMesh(IEnumerable<Vector3> centres, float radius = 10)
    {
        HashSet<Triangle> emitted = [];
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        void Vertex(Vector3 p) { writer.Write(p.X); writer.Write(p.Y); writer.Write(p.Z); }
        void Append(Triangle face)
        {
            if (!emitted.Add(face)) return;
            Vertex(face.A); Vertex(face.B); Vertex(face.C);
            writer.Write(face.Support ? 1f : face.Transit ? 2f : 0f);
        }
        var padding = new Vector3(radius, radius, 8);
        Vector3? previous = null;
        foreach (var point in centres)
        {
            var a = previous ?? point;
            int count = Math.Max(1, (int)Math.Ceiling(Vector3.Distance(a, point) / 4));
            if (previous.HasValue && Vector3.DistanceSquared(a, point) < 4) continue;
            for (int i = 1; i <= count; i++)
            {
                var p = Vector3.Lerp(a, point, (float)i / count);
                Visit(p - padding, p + padding, Append);
            }
            previous = point;
        }
        return memory.ToArray();
    }
}
