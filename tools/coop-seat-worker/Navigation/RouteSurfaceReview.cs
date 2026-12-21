using V3 = System.Numerics.Vector3;

namespace SoulLink.CoopSeat;

// Review-only. Bind the exported exterior to the active command before playback.
// The solver and input controller never consume this estimate. A sloping surface
// may change Z continuously, but an overlapping roof is not a new route level.
internal sealed class RouteSurfaceReview
{
    internal sealed record Leg(int Node, V3[] Points, string Mode);
    private readonly record struct Patch(V3 A, V3 B, V3 C)
    {
        internal double? At(WorldPoint p)
        {
            var b = B - A; var c = C - A;
            double x = p.X - A.X, y = p.Y - A.Y;
            double determinant = (double)b.X * c.Y - (double)b.Y * c.X;
            if (Math.Abs(determinant) < 1e-9) return null;
            var u = (x * c.Y - y * c.X) / determinant;
            var v = (y * b.X - x * b.Y) / determinant;
            return u >= -1e-6 && v >= -1e-6 && u + v <= 1.000001 ? A.Z + u * b.Z + v * c.Z : null;
        }
    }

    private readonly record struct Edge(V3 A, V3 B, bool Ground);
    private readonly Dictionary<int, List<Edge>> commands = [];
    private readonly Dictionary<(int Node, int X, int Y), List<Patch>> surface = [];
    private const double Width = 8.5;
    private const double Step = .49;
    private static int Bin(double x) => checked((int)Math.Floor(x / 4));

    internal RouteSurfaceReview(float[] mesh, Leg[] legs)
    {
        foreach (var leg in legs)
        {
            if (!commands.TryGetValue(leg.Node, out var spans)) commands[leg.Node] = spans = [];
            if (leg.Points.Any(p => !float.IsFinite(p.LengthSquared()))) throw new InvalidDataException("无效的路线坐标。");
            for (int i = 1; i < leg.Points.Length; i++)
                spans.Add(new(leg.Points[i - 1], leg.Points[i], leg.Mode is "Ground" or "Step" or "Wait"));
        }
        var cells = new Dictionary<(int, int), Dictionary<int, (double Low, double High)>>();
        foreach (var (node, spans) in commands)
        foreach (var e in spans)
        {
            if (!e.Ground) continue;
            var lo = V3.Min(e.A, e.B); var hi = V3.Max(e.A, e.B);
            if (hi.X - lo.X > 1024 || hi.Y - lo.Y > 1024) throw new InvalidDataException("异常的地面段范围。");
            for (int x = Bin(lo.X - Width); x <= Bin(hi.X + Width); ++x)
            for (int y = Bin(lo.Y - Width); y <= Bin(hi.Y + Width); ++y)
            {
                if (!cells.TryGetValue((x,y), out var nodes)) cells[(x,y)] = nodes = [];
                var z = nodes.GetValueOrDefault(node, (Low: (double)lo.Z, High: (double)hi.Z));
                nodes[node] = (Math.Min(z.Low, lo.Z), Math.Max(z.High, hi.Z));
            }
        }
        V3 Vertex(int i) => new(mesh[i], mesh[i + 1], mesh[i + 2]);
        for (int i = 0; i < mesh.Length; i += 10)
        {
            if (mesh[i + 9] != 1) continue;
            var patch = new Patch(Vertex(i), Vertex(i + 3), Vertex(i + 6));
            var lo = V3.Min(patch.A, V3.Min(patch.B, patch.C));
            var hi = V3.Max(patch.A, V3.Max(patch.B, patch.C));
            if (hi.X - lo.X > 1024 || hi.Y - lo.Y > 1024) throw new InvalidDataException("异常的支撑面范围。");
            for (int x = Bin(lo.X); x <= Bin(hi.X); ++x)
            for (int y = Bin(lo.Y); y <= Bin(hi.Y); ++y)
            {
                if (!cells.TryGetValue((x,y), out var nodes)) continue;
                foreach (var (node, z) in nodes)
                {
                    if (hi.Z < z.Low - Step || lo.Z > z.High + Step) continue;
                    if (!surface.TryGetValue((node,x,y), out var list)) surface[(node,x,y)] = list = [];
                    list.Add(patch);
                }
            }
        }
    }

    internal double? GroundZ(int node, WorldPoint xy, SeatMotion motion)
    {
        if (motion != SeatMotion.Normal || !double.IsFinite(xy.X) || !double.IsFinite(xy.Y) ||
            !commands.TryGetValue(node, out var spans) ||
            !surface.TryGetValue((node, Bin(xy.X), Bin(xy.Y)), out var patches)) return null;
        double error = double.PositiveInfinity, reference = 0;
        bool ground = false;
        foreach (var e in spans)
        {
            var d = e.B - e.A;
            double q = d.X * d.X + d.Y * d.Y;
            double t = q < 1e-8 ? 0 : Math.Clamp(((xy.X-e.A.X)*d.X + (xy.Y-e.A.Y)*d.Y) / q, 0, 1);
            var foot = e.A + d * (float)t;
            double gap = xy.DistanceTo(new(foot.X, foot.Y));
            if (gap > error + .001) continue;
            if (Math.Abs(gap - error) <= .001)
            {
                if (Math.Abs(foot.Z - reference) > Step || !e.Ground) ground = false;
                continue;
            }
            error = gap; reference = foot.Z; ground = e.Ground;
        }
        if (!ground || error > Width) return null;
        double? result = null;
        foreach (var patch in patches)
        {
            if (patch.At(xy) is not double z || Math.Abs(z - reference) > Step) continue;
            // Overlapping coplanar triangles and coatings belong to the same floor.
            result = result.HasValue ? Math.Max(result.Value, z) : z;
        }
        return result;
    }
}
