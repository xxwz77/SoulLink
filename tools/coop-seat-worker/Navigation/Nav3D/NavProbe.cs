using System.Numerics;
using System.Text.Json;
using static SoulLink.CoopSeat.NavCompiler;

namespace SoulLink.CoopSeat;

// Run only after a section has failed. Every local trial has its OWN
// unconfirmed start. In particular a node used for facing is never an origin.
// This report is not a NavRoute and cannot be read by the matcher.
internal static class NavProbe
{
    internal sealed record Trial(int[] NodeIds, Vector3? LocalStart, Vector3? End,
        NavMotion[] Motions, string? Unknown, string? Error, NavCollision? Collision)
    {
        public required int TeleportNodeId { get; init; }
        public int EncounteredAt { get; init; } = NodeIds[0];
    }
    internal static IEnumerable<Trial> Inspect(SeatWaypoint[] nodes, NavRoute route, NavSurface map)
    {
        int first = 0;
        foreach (var section in route.Sections)
        {
            int end = first + 1;
            while (end < nodes.Length && nodes[end].Type != "teleport") end++;
            var failure = section.DiagnosticBreak ?? (section.Diagnostic == null ? section.Failure : null);
            bool stopped = failure?.NodeId == nodes[first].Id;
            for (int i = first + 1; i < end;)
            {
                int after = GroupEnd(nodes, i, end);
                if (stopped)
                {
                    int from = i - 1;
                    while (from > first && nodes[from].Type == "orientation") from--;
                    int[] ids = nodes[i..after].Select(n => n.Id).ToArray();
                    var starts = from == first ? Array.Empty<Vector3>() : map.LocalSupports(Target(nodes[from]));
                    if (starts.Length == 0)
                        yield return new(ids, null, null, [], null, "缺少可独立检验的前序支撑。", null)
                            { TeleportNodeId = section.TeleportNodeId };
                    foreach (var start in starts)
                    {
                        var foot = start;
                        List<NavLeg> local = [];
                        Trial result;
                        try
                        {
                            for (int j = from + 1; j <= i; j++)
                            {
                                int stop = j < i ? j + 1 : after;
                                var group = nodes[j..stop];
                                var next = stop < end ? nodes[stop] : null;
                                var built = BuildGroup(map, group, next, foot);
                                var bytes = JsonSerializer.SerializeToUtf8Bytes(built, NavOffline.Json);
                                var saved = JsonSerializer.Deserialize<NavLeg[]>(bytes, NavOffline.Json)!;
                                NavVerifier.CheckGroup(map, foot, group, next, saved);
                                local.AddRange(saved);
                                foot = saved[^1].Points[^1];
                            }
                            result = new(ids, start, foot, local.Select(l => l.Motion).Distinct().ToArray(),
                                local.FirstOrDefault(l => l.Uncertainty != null)?.Uncertainty, null, null)
                                { TeleportNodeId = section.TeleportNodeId };
                        }
                        catch (Exception e) when (IsBreak(e))
                        {
                            result = new(ids, start, null, [], null, e.Message, (e as NavCollisionException)?.Hit)
                            {
                                TeleportNodeId = section.TeleportNodeId,
                                EncounteredAt = e.Data["NavAirNodeId"] is int at ? at : ids[0]
                            };
                        }
                        yield return result;
                    }
                }
                stopped |= failure?.NodeId == nodes[i].Id;
                i = after;
            }
            first = end;
        }
    }
}

internal sealed partial class NavSurface
{
    internal Vector3[] LocalSupports(Vector2 xy)
    {
        List<Vector3> result = [];
        foreach (float z in Floors(new(xy, 0), xy, float.NegativeInfinity, float.PositiveInfinity)
            .Select(s => (float)s.Z).Distinct().Order())
        {
            Vector3 p = new(xy, z);
            try { CheckOutside(p, groundEntry: true); CheckGround(p, p); }
            catch (Exception e) when (IsBreak(e)) { continue; }
            result.Add(p);
        }
        return [.. result];
    }
}
