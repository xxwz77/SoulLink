using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using Face = SoulLink.CoopSeat.NavFace;

namespace SoulLink.CoopSeat;

// Offline only. Input is the entire composed placement set for one scene
// state. Keep raw indices in exposure.bin even for omitted interior faces.
// Exposure is permission to test a support at a point, never permission to
// traverse a face without the exact local clearance and sweep checks.
internal sealed partial class NavSpaceMap
{
    internal readonly record struct Stats(int Faces, int Supports, int Vertices, int Columns, int ConnectedGaps,
        int OmittedInterior, int Trimmed);
    private readonly record struct Point(double X, double Y, double Z);
    private readonly record struct Hit(double Low, double High, double Centre, int Face, Point Interior, Point Crest);
    private readonly record struct Gap(double Bottom, double Top, int Component, bool Walkable);

    private readonly Face[] faces;
    private readonly float radius, height, minNormal;
    private readonly double soleRise;
    private readonly sbyte[] kinds; // -1 underside, 0 wall, 1 upward contact candidate
    private readonly byte[] flags;
    private readonly List<int> parents = [0]; // component zero is open sky
    // An air passage does not imply an entrance for ordinary ground travel.
    // Keep the two floods separate, including when both lead outdoors.
    private readonly List<int> groundParents = [0];
    private readonly List<(int Face, int Component)> claims = [];
    private readonly List<(int X, int Y, Gap Gap)> shelters = [];
    private int columns, connected;

    internal static Stats Build(Stream raw, Stream output, Stream exposure,
        IEnumerable<Vector3>? verifiedEntrances = null, float halfWidth = .24f,
        float height = 1.7f, float minNormalZ = NavSurface.ReferenceNormal, CancellationToken ct = default,
        bool[]? heightfield = null, Stream? cuts = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!raw.CanSeek || ReferenceEquals(raw, output) || ReferenceEquals(output, exposure) ||
            ReferenceEquals(raw, exposure) || !output.CanWrite || !exposure.CanWrite)
            throw new InvalidDataException("需要独立的原始几何、外表面和来源标识流。");
        if (!(halfWidth > 0 && height > 0 && minNormalZ > 0 && minNormalZ <= 1) ||
            !float.IsFinite(height + halfWidth) ||
            halfWidth * NavSurface.SoleGrade + .00025 >= height)
            throw new InvalidDataException("外表面角色参数无效。");
        Span<byte> magic = stackalloc byte[4];
        raw.ReadExactly(magic);
        long size = raw.Length - raw.Position;
        if (!magic.SequenceEqual("SLM1"u8) || !BitConverter.IsLittleEndian ||
            size % 36 != 0 || size / 36 is <= 0 or > 12_000_000)
            throw new InvalidDataException("完整场景必须为 SLM1 三角面数据。");
        var faces = new Face[size / 36];
        raw.ReadExactly(MemoryMarshal.AsBytes(faces.AsSpan()));
        var map = new NavSpaceMap(faces, halfWidth, height, minNormalZ);
        if (heightfield != null && heightfield.Length != faces.Length)
            throw new InvalidDataException("地形来源与原始面数量不一致。");
        var entrances = (verifiedEntrances ?? []).ToArray();
        if (heightfield != null) map.IndexTerrain(heightfield);
        map.Classify(entrances, ct);
        if (heightfield != null) map.ExcludeBuried(heightfield, entrances, ct);
        map.ExtractShell(heightfield, ct);
        int vertices = map.Pack(output, cuts, ct);
        exposure.Write(map.flags);
        return new(faces.Length, map.flags.Count(x => x == 2), vertices, map.columns, map.connected,
            map.flags.Count(x => x == 0), map.trimmed.Count);
    }

    private NavSpaceMap(Face[] source, float radius, float height, float minNormal)
    {
        (faces, this.radius, this.height, this.minNormal) = (source, radius, height, minNormal);
        soleRise = radius * NavSurface.SoleGrade;
        kinds = new sbyte[faces.Length];
        flags = new byte[faces.Length];
        Array.Fill(flags, (byte)1);
    }

    // Adjacent square footprints overlap, and their union contains the swept
    // footprint of an axis-aligned move. No diagonal corner or cropped-edge links.
    private int Cell(float x)
    {
        double index = Math.Floor(x / (double)radius);
        if (Math.Abs(index) > int.MaxValue / 2 || !double.IsFinite(index))
            throw new InvalidDataException("外表面坐标超出可处理范围。");
        return (int)index;
    }

    private void Classify(IEnumerable<Vector3> entrances, CancellationToken ct)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        for (int i = 0; i < faces.Length; i++)
        {
            var f = faces[i];
            var lo = Vector3.Min(f.A, Vector3.Min(f.B, f.C));
            var hi = Vector3.Max(f.A, Vector3.Max(f.B, f.C));
            if (!float.IsFinite(f.A.LengthSquared() + f.B.LengthSquared() + f.C.LengthSquared()))
                throw new InvalidDataException("原始三角面坐标无效。");
            x0 = Math.Min(x0, Cell(lo.X)); x1 = Math.Max(x1, Cell(hi.X));
            y0 = Math.Min(y0, Cell(lo.Y)); y1 = Math.Max(y1, Cell(hi.Y));
            var n = Vector3.Cross(f.B - f.A, f.C - f.A);
            if (n.Z < 0) kinds[i] = -1;
            // Preserve exposed contact independently of the gait being
            // evaluated. NavSurface still rejects unsupported inclinations.
            else if (n.Z > 0) kinds[i] = 1;
        }
        int width = x1 - x0 + 1, rows = y1 - y0 + 1;
        if ((long)width * rows > 100_000_000 || width > 100_000 || rows > 100_000)
            throw new NotSupportedException("场景跨度超出离线预处理容量，不能用裁边作为入口。");
        // Keep just two rows of live spans. Only components and support
        // witnesses outlive a row, so the map need not be cut into islands.
        List<int>?[] starts = new List<int>?[rows];
        for (int i = 0; i < faces.Length; i++)
        {
            var f = faces[i];
            int begin = Math.Max(0, Cell(Math.Min(f.A.Y, Math.Min(f.B.Y, f.C.Y))) - y0 - 1);
            (starts[begin] ??= []).Add(i);
        }
        var seeds = CheckEntrances(entrances, ct).ToLookup(p => (Cell(p.X), Cell(p.Y)));
        List<int> active = [];
        var hits = Enumerable.Range(0, width).Select(_ => new List<Hit>()).ToArray();
        var above = Enumerable.Range(0, width).Select(_ => new List<Gap>()).ToArray();
        var row = Enumerable.Range(0, width).Select(_ => new List<Gap>()).ToArray();
        for (int j = 0; j < rows; j++)
        {
            ct.ThrowIfCancellationRequested();
            if (starts[j] is { } add) active.AddRange(add);
            starts[j] = null;
            double y = (y0 + j + .5) * radius;
            int next = 0;
            for (int k = 0; k < active.Count; k++)
            {
                int id = active[k];
                var f = faces[id];
                if (Math.Max(f.A.Y, Math.Max(f.B.Y, f.C.Y)) < y - radius) continue;
                active[next++] = id;
                Rasterize(id, f, y, x0, hits);
            }
            active.RemoveRange(next, active.Count - next);
            for (int x = 0; x < width; x++)
            {
                row[x].Clear();
                if (hits[x].Count == 0) continue;
                var key = (x + x0, y0 + j);
                Fill(hits[x], row[x], seeds.Contains(key) ? seeds[key] : null);
                foreach (var gap in row[x])
                {
                    if (double.IsFinite(gap.Top)) shelters.Add((x+x0, y0+j, gap));
                    if (terrain != null) RecordPassage((x + x0 + .5) * radius, y, gap);
                }
                hits[x].Clear();
                Link(row[x], above[x]);
                if (x > 0) Link(row[x], row[x - 1]);
            }
            (above, row) = (row, above);
        }
        for (int i = 1; i < parents.Count; i++)
            if (Root(i) == 0) connected++;
        // A sealed-room witness wins over an outdoor witness on that face.
        // A separate baked mask bounds the reachable parts of lower surfaces.
        foreach (var (face, id) in claims)
            if (Root(id) == 0) flags[face] = 2;
        foreach (var (face, id) in claims)
            if (Root(id) != 0) flags[face] = 1;
    }

    private int Root(int i) => Find(parents, i);
    private static int Find(List<int> forest, int i)
    {
        while (i != forest[i]) i = forest[i] = forest[forest[i]];
        return i;
    }

    private void Link(List<Gap> a, List<Gap> b)
    {
        int i = 0, j = 0;
        while (i < a.Count && j < b.Count)
        {
            var p = a[i];
            var q = b[j];
            if (Math.Min(p.Top, q.Top) - Math.Max(p.Bottom, q.Bottom) > height)
            {
                int u = Root(p.Component), v = Root(q.Component);
                parents[Math.Max(u, v)] = Math.Min(u, v);
                // Adjacent footprints overlap, but their free air can still
                // meet above a cliff. This is only an upper bound for an
                // ordinary step. The exact tread/sweep tests still apply.
                if (p.Walkable && q.Walkable && Math.Abs(p.Bottom-q.Bottom) <= NavSurface.StepLimit)
                {
                    int a1 = Find(groundParents,p.Component), b1 = Find(groundParents,q.Component);
                    groundParents[Math.Max(a1,b1)] = Math.Min(a1,b1);
                }
            }
            if (p.Top <= q.Top) i++;
            if (q.Top <= p.Top) j++;
        }
    }

    private void Fill(List<Hit> hits, List<Gap> gaps, IEnumerable<Vector3>? seeds)
    {
        // No evidence about free space beyond a map edge or below the
        // lowest intersected sheet. Neither can seed an interior.
        if (!hits.Exists(h => double.IsFinite(h.Centre))) return;
        columns++;
        hits.Sort(static (a, b) => a.Low.CompareTo(b.Low));
        for (int first = 0, next; first < hits.Count; first = next)
        {
            double top = hits[first].High;
            next = first + 1;
            while (next < hits.Count && hits[next].Low <= top)
                top = Math.Max(top, hits[next++].High);
            bool sky = next == hits.Count;
            double roof = sky ? double.PositiveInfinity : hits[next].Low;
            if (roof - top <= height) continue;
            double centre = double.NegativeInfinity;
            for (int k = first; k < next; k++)
                if (hits[k].Centre > centre) centre = hits[k].Centre;
            if (!double.IsFinite(centre)) continue;
            // A downward face is the bottom of a solid. The region immediately
            // above it cannot connect two otherwise disjoint cavities.
            bool onTop = false, walkable = false;
            for (int k = first; k < next; k++)
                if (hits[k].Centre == centre && kinds[hits[k].Face] > 0)
                {
                    onTop = true;
                    var f = faces[hits[k].Face];
                    var normal = Vector3.Cross(f.B-f.A, f.C-f.A);
                    walkable |= normal.Z >= minNormal * normal.Length() && top-centre <= soleRise;
                }
            if (!onTop) continue;
            // Two upward sheets alone give no evidence for a tunnel inside
            // solid terrain. A vertical lintel can bound a real open doorway.
            // Consider equal-distance contacts together, independent of input order.
            if (!sky)
            {
                bool underside = false, cover = false;
                for (int k = next; k < hits.Count && hits[k].Low == roof; k++)
                {
                    underside |= kinds[hits[k].Face] < 0;
                    cover |= kinds[hits[k].Face] > 0;
                }
                if (cover && !underside) continue;
            }
            int component = 0;
            if (sky) connected++;
            else
            {
                component = parents.Count;
                parents.Add(component);
                groundParents.Add(component);
                if (seeds != null && seeds.Any(p => p.Z >= hits[first].Low && p.Z <= top))
                    groundParents[component] = parents[component] = 0;
            }
            gaps.Add(new(top, roof, component, walkable));
            // A small sloping patch may occupy only the corner of the
            // footprint. Its centre sample might belong to a different
            // triangle. Demand an actual clear vertical ray into this gap
            // from the clipped polygon, never from a neighbouring column.
            for (int k = next - 1; k >= 0; k--)
            {
                var h = hits[k];
                if (h.Low < top - height && k < first) break;
                if (kinds[h.Face] != 1 || h.High < top - soleRise) continue;
                if (!(h.Centre == centre && k >= first) &&
                    !Visible(h.Interior, h.Face, hits, next) && !Visible(h.Crest, h.Face, hits, next)) continue;
                if (sky) flags[h.Face] = 2;
                else claims.Add((h.Face, component));
            }
        }
    }

    private bool Visible(Point p, int id, List<Hit> hits, int end)
    {
        for (int k = end - 1; k >= 0; k--)
        {
            var h = hits[k];
            if (h.Face == id || h.High <= p.Z) continue;
            var f = faces[h.Face];
            double bx = (double)f.B.X - f.A.X, by = (double)f.B.Y - f.A.Y;
            double cx = (double)f.C.X - f.A.X, cy = (double)f.C.Y - f.A.Y;
            double area = bx * cy - by * cx;
            if (area == 0) continue;
            double u = ((p.X - f.A.X) * cy - (p.Y - f.A.Y) * cx) / area;
            double v = ((p.Y - f.A.Y) * bx - (p.X - f.A.X) * by) / area;
            if (u >= 0 && v >= 0 && u + v <= 1 &&
                f.A.Z + u * ((double)f.B.Z - f.A.Z) + v * ((double)f.C.Z - f.A.Z) > p.Z + 1e-8)
                return false;
        }
        return true;
    }

    // Entrances are independently verified foot points, not marker positions.
    // Recheck at the true XY (the column centre can be half a cell away) and
    // require a continuous support to the representative sample before seeding.
    private IEnumerable<Vector3> CheckEntrances(IEnumerable<Vector3> entrances, CancellationToken ct)
    {
        NavSurface? local = null;
        foreach (var p in entrances)
        {
            ct.ThrowIfCancellationRequested();
            local ??= new NavSurface(Array.ConvertAll(faces, f => new NavSurface.Triangle(f.A, f.B, f.C)),
                radius, height, minNormal);
            var xy = new Vector2((float)((Cell(p.X) + .5) * radius), (float)((Cell(p.Y) + .5) * radius));
            Vector3 centre;
            try { centre = local.Trace(p, xy)[^1]; }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or NavCollisionException)
            { continue; }
            yield return centre;
        }
    }

    private static int Clip(ReadOnlySpan<Point> input, Span<Point> output, bool horizontal, double bound, bool lower)
    {
        if (input.Length == 0) return 0;
        int count = 0;
        var a = input[^1];
        double u = horizontal ? a.X : a.Y;
        foreach (var b in input)
        {
            double v = horizontal ? b.X : b.Y;
            bool inside = lower ? v >= bound : v <= bound;
            if ((lower ? u >= bound : u <= bound) != inside)
            {
                double t = (bound - u) / (v - u);
                output[count++] = new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);
            }
            if (inside) output[count++] = b;
            a = b; u = v;
        }
        return count;
    }

    private void Rasterize(int id, Face f, double y, int origin, List<Hit>[] hits)
    {
        Span<Point> a = stackalloc Point[10];
        Span<Point> b = stackalloc Point[10];
        Span<Point> strip = stackalloc Point[10];
        a[0] = new(f.A.X, f.A.Y, f.A.Z);
        a[1] = new(f.B.X, f.B.Y, f.B.Z);
        a[2] = new(f.C.X, f.C.Y, f.C.Z);
        int n = Clip(a[..3], b, false, y - radius, true);
        n = Clip(b[..n], strip, false, y + radius, false);
        if (n == 0) return;
        double left = strip[0].X, right = left;
        for (int j = 1; j < n; j++)
        {
            left = Math.Min(left, strip[j].X);
            right = Math.Max(right, strip[j].X);
        }
        int start = Math.Max(0, (int)Math.Ceiling(left / radius - 1.5) - origin);
        int end = Math.Min(hits.Length - 1, (int)Math.Floor(right / radius + .5) - origin);
        double bx = (double)f.B.X - f.A.X, by = (double)f.B.Y - f.A.Y;
        double cx = (double)f.C.X - f.A.X, cy = (double)f.C.Y - f.A.Y;
        double area = bx * cy - by * cx;
        for (int i = start; i <= end; i++)
        {
            double x = (origin + i + .5) * radius;
            int m = Clip(strip[..n], a, true, x - radius, true);
            m = Clip(a[..m], b, true, x + radius, false);
            if (m == 0) continue;
            double low = b[0].Z, high = low;
            Point sum = b[0], peak = b[0];
            for (int j = 1; j < m; j++)
            {
                low = Math.Min(low, b[j].Z);
                if (b[j].Z > high) { high = b[j].Z; peak = b[j]; }
                sum = new(sum.X + b[j].X, sum.Y + b[j].Y, sum.Z + b[j].Z);
            }
            double z = double.NaN;
            if (area != 0)
            {
                double u = ((x - f.A.X) * cy - (y - f.A.Y) * cx) / area;
                double v = ((y - f.A.Y) * bx - (x - f.A.X) * by) / area;
                if (u >= 0 && v >= 0 && u + v <= 1)
                    z = f.A.Z + u * ((double)f.B.Z - f.A.Z) + v * ((double)f.C.Z - f.A.Z);
            }
            Point mid = new(sum.X / m, sum.Y / m, sum.Z / m);
            Point crest = new((peak.X * 3 + mid.X) / 4, (peak.Y * 3 + mid.Y) / 4, (peak.Z * 3 + mid.Z) / 4);
            hits[i].Add(new(low, high, z, id, mid, crest));
        }
    }

    private IEnumerable<(Face Face, bool Support)> Export(CancellationToken ct)
    {
        for (int i = 0; i < faces.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (flags[i] == 0) continue;
            if (trimmed.TryGetValue(i, out var cut))
            {
                yield return (cut.First, flags[i] == 2);
                if (cut.Second is { } second) yield return (second, flags[i] == 2);
            }
            else yield return (faces[i], flags[i] == 2);
        }
    }

    private int Pack(Stream output, Stream? cuts, CancellationToken ct)
    {
        if (cuts != null)
        {
            using var data = new BinaryWriter(cuts, System.Text.Encoding.UTF8, leaveOpen: true);
            foreach (var (index, cut) in trimmed)
            {
                data.Write(index);
                data.Write(cut.Level);
            }
        }
        Dictionary<Vector3, int> ids = [];
        int retained = 0;
        foreach (var (f, _) in Export(ct))
        {
            retained++;
            ids.TryAdd(f.A, ids.Count);
            ids.TryAdd(f.B, ids.Count);
            ids.TryAdd(f.C, ids.Count);
        }
        if (ids.Count > 12_000_000 || retained > 12_000_000)
            throw new NotSupportedException("场景网格超出 SLM2 容量。");
        output.Write("SLM3"u8);
        using var zip = new BrotliStream(output, CompressionLevel.Fastest, true);
        using var writer = new BinaryWriter(new BufferedStream(zip, 256 * 1024));
        writer.Write(ids.Count);
        writer.Write(retained);
        foreach (var v in ids.Keys)
        {
            writer.Write(v.X); writer.Write(v.Y); writer.Write(v.Z);
        }
        foreach (var (f, support) in Export(ct))
        {
            writer.Write(ids[f.A]); writer.Write(ids[f.B]); writer.Write(ids[f.C]);
            writer.Write((byte)(support ? 1 : 0));
        }
        shell!.Write(writer);
        return ids.Count;
    }
}
