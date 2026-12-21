using System.Numerics;
using Face = SoulLink.CoopSeat.NavFace;

namespace SoulLink.CoopSeat;

internal sealed partial class NavSpaceMap
{
    private Dictionary<(int X, int Y), Lid>? terrain;
    internal readonly record struct Cut(float Level, Face First, Face? Second);
    private readonly Dictionary<int, Cut> trimmed = [];
    private readonly List<(Lid Tile, Gap Span)> lowerPassages = [];
    private double pitch;
    private int Tile(double v) => (int)Math.Floor(v / pitch);

    // A solid terrain cell needs two upward triangles sharing the same XYZ
    // diagonal. A sampled height or an arbitrary overhead mesh is not a lid.
    private sealed class Lid
    {
        private int count;
        private Vector3 p, q;
        private int first;
        internal float Low = float.PositiveInfinity;
        internal double PassageFloor = double.PositiveInfinity;
        internal double PassageRoof = double.NegativeInfinity;
        internal bool Complete { get; private set; }

        internal void Add(Face f, Vector2 lo, Vector2 hi)
        {
            count++;
            Complete = false;
            if (count > 2 || Vector3.Cross(f.B - f.A, f.C - f.A).Z <= 0) return;
            int Corner(Vector3 v) => (v.X == lo.X ? 0 : v.X == hi.X ? 1 : 4) |
                (v.Y == lo.Y ? 0 : v.Y == hi.Y ? 2 : 4);
            var a = f.A; var b = f.B; var c = f.C;
            int mask = (1 << Corner(a)) | (1 << Corner(b)) | (1 << Corner(c));
            if (mask > 15 || BitOperations.PopCount((uint)mask) != 3) return;
            if ((Corner(a) ^ Corner(b)) != 3)
            {
                if ((Corner(b) ^ Corner(c)) == 3) a = c;
                else b = c;
            }
            Low = Math.Min(Low, Math.Min(f.A.Z, Math.Min(f.B.Z, f.C.Z)));
            if (count == 1) (first, p, q) = (mask, a, b);
            else Complete = first != 0 && (first | mask) == 15 &&
                (p == a && q == b || p == b && q == a);
        }
    }

    private void IndexTerrain(bool[] heightfield)
    {
        var tiles = new Dictionary<(int X, int Y), Lid>();
        for (int i = 0; i < faces.Length; i++)
        {
            if (!heightfield[i]) continue;
            var f = faces[i];
            var lo = Vector3.Min(f.A, Vector3.Min(f.B, f.C));
            var hi = Vector3.Max(f.A, Vector3.Max(f.B, f.C));
            if (pitch == 0) pitch = (double)hi.X - lo.X;
            // Irregular grids, ambiguous seams or non-integral cell origins
            // require another proof. Never infer coverage across a map hole.
            if (!(pitch > 0) || hi.X - (double)lo.X != pitch || hi.Y - (double)lo.Y != pitch ||
                Tile(lo.X) * pitch != lo.X || Tile(lo.Y) * pitch != lo.Y) return;
            var key = (Tile(lo.X), Tile(lo.Y));
            if (!tiles.TryGetValue(key, out var lid)) tiles[key] = lid = new();
            lid.Add(f, new(lo.X, lo.Y), new(hi.X, hi.Y));
        }
        if (tiles.Count > 0 && pitch >= radius) terrain = tiles;
    }

    // A wall can occupy the full height of its own column. Preserve possible
    // contacts from nearby free columns too, including between sample centres.
    private void RecordPassage(double x, double y, Gap gap)
    {
        double reach = 2 * radius;
        for (int j = Tile(y - reach); j <= Tile(y + reach); j++)
        for (int i = Tile(x - reach); i <= Tile(x + reach); i++)
            if (terrain!.TryGetValue((i, j), out var lid) && lid.Complete && gap.Bottom < lid.Low)
                lowerPassages.Add((lid, gap));
    }

    private void ExcludeBuried(bool[] heightfield, Vector3[] entrances, CancellationToken ct)
    {
        if (terrain == null) return;
        foreach (var (lid, gap) in lowerPassages)
        {
            if (Root(gap.Component) != 0) continue;
            lid.PassageFloor = Math.Min(lid.PassageFloor, gap.Bottom - soleRise);
            lid.PassageRoof = Math.Max(lid.PassageRoof, gap.Top);
        }

        // Only cut below a lower bound valid everywhere on the footprint.
        for (int i = 0; i < faces.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (heightfield[i]) continue;
            var f = faces[i];
            var lo = Vector3.Min(f.A, Vector3.Min(f.B, f.C));
            var hi = Vector3.Max(f.A, Vector3.Max(f.B, f.C));
            if (!float.IsFinite(lo.LengthSquared() + hi.LengthSquared())) continue;
            int left = Tile(lo.X), bottom = Tile(lo.Y), right = Tile(hi.X), top = Tile(hi.Y);
            if (right == int.MaxValue || top == int.MaxValue) continue;
            bool inside = true;
            float level = float.PositiveInfinity;
            for (int y = bottom; y <= top && inside; y++)
            for (int x = left; x <= right; x++)
            {
                if (!terrain.TryGetValue((x, y), out var lid) || !lid.Complete || lo.Z >= lid.Low ||
                    hi.Z >= lid.PassageFloor && lo.Z <= lid.PassageRoof)
                {
                    inside = false;
                    break;
                }
                level = Math.Min(level, lid.Low);
            }
            if (!inside) continue;
            foreach (var p in entrances)
                if (p.X >= lo.X - radius && p.X <= hi.X + radius &&
                    p.Y >= lo.Y - radius && p.Y <= hi.Y + radius) { inside = false; break; }
            if (!inside) continue;
            if (hi.Z < level && flags[i] == 1) flags[i] = 0;
            else if (hi.Z > level && TryTrim(f, level, out var cut)) trimmed.Add(i, cut);
        }
    }

    // SLM2 stores float vertices. Never move a seam, rotate a support or
    // narrow an obstruction to round an unrepresentable intersection.
    internal static bool TryTrim(Face face, float level, out Cut cut)
    {
        cut = default;
        Span<Vector3> points = stackalloc Vector3[4];
        int count = 0, uncut = 0;
        var previous = face.C;
        foreach (var current in (ReadOnlySpan<Vector3>)[face.A, face.B, face.C])
        {
            var (a, b) = previous.Z < current.Z ? (previous, current) : (current, previous);
            if (a.Z < level && level < b.Z)
            {
                double dz = (double)b.Z - a.Z, rise = (double)level - a.Z;
                double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
                var p = new Vector3((float)(a.X + dx * rise / dz), (float)(a.Y + dy * rise / dz), level);
                if (((double)p.X - a.X) * dz != dx * rise || ((double)p.Y - a.Y) * dz != dy * rise)
                {
                    // At world coordinates most plane crossings are not exact
                    // floats. Retain a little more of the edge below ground:
                    // use an exact point on a binary subdivision of that edge.
                    p = a;
                    for (int n = 1 << 24; n >= 2; n >>= 1)
                    {
                        double t = Math.Floor(rise / dz * n) / n;
                        if (t <= 0) break;
                        double x = a.X + dx * t, y = a.Y + dy * t, z = a.Z + dz * t;
                        if ((float)x != x || (float)y != y || (float)z != z || z > level) continue;
                        p = new((float)x, (float)y, (float)z);
                        break;
                    }
                    if (p == a) uncut++;
                }
                points[count++] = p;
            }
            if (current.Z >= level) points[count++] = current;
            previous = current;
        }
        // With a single buried vertex both incident edges must shorten.
        if (count < 3 || uncut != 0 && (count == 4 || uncut == 2 ||
            face.A.Z == level || face.B.Z == level || face.C.Z == level) ||
            Math.Min(face.A.Z, Math.Min(face.B.Z, face.C.Z)) >= level) return false;
        cut = new(level, new(points[0], points[1], points[2]),
            count == 4 ? new(points[0], points[2], points[3]) : null);
        return true;
    }
}
