using System.Text.Json;

namespace SoulLink.CoopSeat;

// Incoming cubic on the original destination. Offsets follow their respective
// endpoints, including the actual spawn when a teleport starts the segment.
internal sealed record CurveBend(WorldPoint At, WorldPoint In, WorldPoint Out);
internal sealed record CurveHandles(WorldPoint FromStart, WorldPoint FromEnd, CurveBend[] Bends)
{
    internal static CurveHandles? Parse(JsonElement curve, JsonElement bends, WorldPoint start, WorldPoint end, int id)
    {
        bool multi = bends.ValueKind != JsonValueKind.Undefined;
        if (curve.ValueKind == JsonValueKind.Undefined)
        {
            if (multi) throw new InvalidDataException($"节点 {id} 缺少曲线手柄。");
            return null;
        }
        if (curve.ValueKind != JsonValueKind.Array || curve.GetArrayLength() != 2)
            throw new InvalidDataException($"节点 {id} 需要两个曲线手柄。");
        WorldPoint Offset(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty("x", out var x) || !value.TryGetProperty("y", out var y) ||
                x.ValueKind != JsonValueKind.Number || y.ValueKind != JsonValueKind.Number ||
                !x.TryGetDouble(out var dx) || !y.TryGetDouble(out var dy) ||
                !double.IsFinite(dx) || !double.IsFinite(dy) || Math.Abs(dx) > 100000 || Math.Abs(dy) > 100000)
                throw new InvalidDataException($"节点 {id} 的曲线手柄无效。");
            return new(dx, dy);
        }
        var knots = new List<CurveBend>();
        if (multi)
        {
            if (bends.ValueKind != JsonValueKind.Array || bends.GetArrayLength() > 128)
                throw new InvalidDataException($"节点 {id} 弯点格式或数量无效。");
            foreach (var knot in bends.EnumerateArray())
            {
                var at = Offset(knot);
                if (!knot.TryGetProperty("in", out var incoming) || !knot.TryGetProperty("out", out var outgoing))
                    throw new InvalidDataException($"节点 {id} 弯点缺少手柄。");
                knots.Add(new(at, Offset(incoming), Offset(outgoing)));
            }
        }
        var handles = new CurveHandles(Offset(curve[0]), Offset(curve[1]), knots.ToArray());
        handles.Check(start, end);
        return handles;
    }

    internal void Check(WorldPoint start, WorldPoint end)
    {
        var chord = start.DistanceTo(end);
        double extent = FromStart.DistanceTo(default) + FromEnd.DistanceTo(default);
        foreach (var knot in Bends)
            extent += knot.In.DistanceTo(default) + knot.Out.DistanceTo(default);
        if (chord <= 1.35 || extent > 8192)
            throw new InvalidDataException("曲线端点已在到达半径内或手柄总长超过 8192。");
    }
}

// Arc-length lookup is private geometry, never passed to the waypoint,
// command, collection, synchronization or arrival pipelines.
internal sealed class AuthoredCurve
{
    private readonly WorldPoint[] samples;
    private readonly double[] arc;
    internal double Length => arc[^1];
    internal IReadOnlyList<WorldPoint> Samples => samples;

    internal AuthoredCurve(WorldPoint start, WorldPoint end, CurveHandles handles)
        : this(FlattenHandles(start, end, handles)) { }

    private static WorldPoint[] FlattenHandles(WorldPoint start, WorldPoint end, CurveHandles handles)
    {
        handles.Check(start, end);
        var path = new List<WorldPoint> { start };
        var outgoing = handles.FromStart;
        foreach (var knot in handles.Bends)
        {
            Append(path, outgoing, knot.At, knot.In);
            outgoing = knot.Out;
        }
        Append(path, outgoing, end, handles.FromEnd);
        return path.ToArray();
    }

    internal AuthoredCurve(WorldPoint[] points)
    {
        if (points.Length < 2) throw new InvalidDataException("导航线缺少可行路段。");
        samples = points;
        arc = new double[samples.Length];
        for (int i = 1; i < samples.Length; ++i)
            arc[i] = arc[i-1] + samples[i].DistanceTo(samples[i-1]);
    }

    // Subdivide on geometric error, not physical distance: a long straight
    // approach needs no extra work. Keep a bounded table for each leg.
    private static void Append(List<WorldPoint> path, WorldPoint outgoing, WorldPoint end, WorldPoint incoming)
    {
        var start = path[^1];
        WorldPoint a = new(start.X + outgoing.X, start.Y + outgoing.Y);
        WorldPoint b = new(end.X + incoming.X, end.Y + incoming.Y);
        Flatten(start, a, b, end, 0);
        void Flatten(WorldPoint p, WorldPoint q, WorldPoint r, WorldPoint s, int depth)
        {
            if (path.Count >= 4096) throw new InvalidDataException("曲线复杂度过高，请缩短手柄。");
            var chord = p.DistanceTo(s);
            double Height(WorldPoint v) => Math.Abs((v.X-p.X)*(s.Y-p.Y) - (v.Y-p.Y)*(s.X-p.X));
            if (depth >= 12 || (p.DistanceTo(q)+q.DistanceTo(r)+r.DistanceTo(s)-chord <= .025 &&
                Math.Max(Height(q),Height(r)) <= .025*chord))
            {
                if (chord > 1e-7) path.Add(s);
                return;
            }
            var x = Mix(p,q,.5);
            var y = Mix(q,r,.5);
            var z = Mix(r,s,.5);
            var u = Mix(x,y,.5);
            var v = Mix(y,z,.5);
            var halfway = Mix(u,v,.5);
            Flatten(p,x,u,halfway,depth+1);
            Flatten(halfway,v,z,s,depth+1);
        }
    }

    private static WorldPoint Mix(WorldPoint a, WorldPoint b, double t) =>
        new(a.X + (b.X-a.X)*t, a.Y + (b.Y-a.Y)*t);

    internal (WorldPoint Foot, double Distance) Project(WorldPoint p, double min = 0, double max = double.PositiveInfinity)
    {
        double best = double.PositiveInfinity, distance = 0;
        var foot = samples[0];
        int first = min > 0 ? Array.BinarySearch(arc, min) : 1;
        if (first < 0) first = ~first;
        for (int i = Math.Max(first, 1); i < samples.Length && arc[i-1] <= max; i++)
        {
            var a = samples[i-1];
            var b = samples[i];
            double x = b.X-a.X, y = b.Y-a.Y, square = x*x + y*y;
            if (square < 1e-14) continue;
            double span = arc[i] - arc[i-1];
            double t = Math.Clamp(((p.X-a.X)*x + (p.Y-a.Y)*y) / square,
                Math.Max(0, (min - arc[i-1])/span), Math.Min(1, (max - arc[i-1])/span));
            var hit = Mix(a,b,t);
            double dx = hit.X-p.X, dy = hit.Y-p.Y, error = dx*dx + dy*dy;
            if (error >= best) continue;
            best = error;
            foot = hit;
            distance = arc[i-1] + span*t;
        }
        return (foot, distance);
    }

    internal WorldPoint At(double distance)
    {
        if (distance <= 0) return samples[0];
        if (distance >= Length) return samples[^1];
        int index = Array.BinarySearch(arc, distance);
        if (index >= 0) return samples[index];
        index = ~index;
        return Mix(samples[index-1], samples[index],
            (distance-arc[index-1]) / (arc[index]-arc[index-1]));
    }
}
