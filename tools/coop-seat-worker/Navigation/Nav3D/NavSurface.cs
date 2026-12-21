using System.IO.Compression;
using System.Numerics;

namespace SoulLink.CoopSeat;

// Queries a pre-extracted exterior in BGI XY + metres above datum. This does
// not classify raw meshes, infer map coverage or grant permission to fly.
internal sealed partial class NavSurface
{
    internal readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C, bool Support = true)
    {
        internal bool Transit { get; init; }
        internal Vector3 Low => Vector3.Min(A, Vector3.Min(B, C));
        internal Vector3 High => Vector3.Max(A, Vector3.Max(B, C));
    }

    // Contact roundoff at a saved float foot point, not a step or XY gap allowance.
    private const double FootError = .00025;
    private readonly Triangle[] faces;
    private readonly Branch root;
    private readonly float halfWidth, height;
    private readonly double maxGrade;
    private readonly double transitGrade;
    private readonly Lazy<NavSurface> transit;
    internal NavSurface TransitTrial => transit.Value;

    // A separate read-only view for the diagnostic chain. Geometry,
    // body, BVH, ground policy and the certified route are immutable.
    private NavSurface(NavSurface source, double grade)
    {
        (faces, root, halfWidth, height, maxGrade) =
            (source.faces, source.root, source.halfWidth, source.height, source.maxGrade);
        transitGrade = grade;
        shell = source.shell;
        transit = source.transit;
    }

    // Counterfactual for a saved segment only. Change no triangle, anchor,
    // clearance dimension, transfer rule or normal standing surface.
    internal NavSurface TrialThrough(double degrees)
    {
        if (!(degrees >= 0 && degrees < 90)) throw new ArgumentOutOfRangeException(nameof(degrees));
        return new(this, Math.Tan(degrees * Math.PI / 180));
    }

    // The legacy slope policy and lower-leg dimensions used to share a
    // parameter. Changing a walking hypothesis must never shrink the body.
    internal const float ReferenceNormal = .66f;
    internal static readonly double SoleGrade = Math.Sqrt(2) *
        Math.Sqrt(1 / ((double)ReferenceNormal * ReferenceNormal) - 1);
    internal NavSurface(Triangle[] triangles, float halfWidth = .24f, float height = 1.7f,
        float minNormalZ = ReferenceNormal) : this(halfWidth, height, minNormalZ, triangles.ToArray()) { }

    private NavSurface(float halfWidth, float height, float minNormalZ, Triangle[] triangles)
    {
        if (triangles.Length == 0 || !float.IsFinite(halfWidth) || halfWidth <= 0 ||
            !float.IsFinite(height) || height <= 0 || !(minNormalZ > 0 && minNormalZ <= 1))
            throw new InvalidDataException("导航外表面或角色参数无效。");
        this.halfWidth = halfWidth;
        this.height = height;
        maxGrade = Math.Sqrt(1 / ((double)minNormalZ * minNormalZ) - 1);
        if (SoleRise >= height)
            throw new NotSupportedException("角色体型与支撑坡度不兼容。");
        faces = triangles;
        for (int i = 0; i < faces.Length; i++)
        {
            var f = faces[i];
            RequireFinite(f.A);
            RequireFinite(f.B);
            RequireFinite(f.C);
            var n = Normal(f);
            double rise = double.Hypot(n.X, n.Y);
            if (n.Z <= 0 || rise > n.Z * maxGrade)
                faces[i] = f with { Support = false, Transit = f.Support && n.Z > 0 && rise < n.Z * SoleGrade };
        }
        root = Build(0, faces.Length);
        transit = new(() => new(this, SoleGrade));
    }

    internal static NavSurface Read(Stream source, float halfWidth = .24f, float height = 1.7f,
        float minNormalZ = ReferenceNormal)
    {
        try
        {
            Span<byte> magic = stackalloc byte[4];
            source.ReadExactly(magic);
            if (magic.SequenceEqual("SLM1"u8))
                throw new NotSupportedException("SLM1 原始几何缺少外表面分类。");
            bool baked = magic.SequenceEqual("SLM3"u8);
            if (!baked && !magic.SequenceEqual("SLM2"u8))
                throw new InvalidDataException("无法识别三维外表面文件。");
            using var zip = new BrotliStream(source, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new BinaryReader(new BufferedStream(zip));
            int vertices = reader.ReadInt32(), count = reader.ReadInt32();
            if (vertices is <= 0 or > 12_000_000 || count is <= 0 or > 12_000_000)
                throw new InvalidDataException("外表面网格尺寸无效。");
            var points = new Vector3[vertices];
            for (int i = 0; i < vertices; i++)
            {
                points[i] = new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                RequireFinite(points[i]);
            }
            Vector3 Next()
            {
                int index = reader.ReadInt32();
                if ((uint)index >= vertices) throw new InvalidDataException("外表面顶点索引越界。");
                return points[index];
            }
            var mesh = new Triangle[count];
            for (int i = 0; i < count; i++)
                mesh[i] = new(Next(), Next(), Next(), reader.ReadByte() switch
                {
                    0 => false, 1 => true, _ => throw new InvalidDataException("外表面支撑标识无效。")
                });
            var shell = baked ? NavShell.Read(reader, halfWidth, height) : null;
            if (reader.BaseStream.ReadByte() != -1) throw new InvalidDataException("外表面包含额外数据。");
            return new(halfWidth, height, minNormalZ, mesh) { shell = shell };
        }
        catch (EndOfStreamException ex) { throw new InvalidDataException("外表面文件不完整。", ex); }
        catch (InvalidOperationException ex) { throw new InvalidDataException("外表面压缩数据无效。", ex); }
    }

    private static void RequireFinite(Vector3 p)
    {
        if (!float.IsFinite(p.LengthSquared())) throw new InvalidDataException("三维坐标无效。");
    }

    // A single hierarchy serves support interval queries and swept-body broad phase.
    private sealed record Branch(Vector3 Low, Vector3 High, int Begin, int End,
        Branch? Left = null, Branch? Right = null);

    private Branch Build(int begin, int end)
    {
        var lo = faces[begin].Low;
        var hi = faces[begin].High;
        for (int i = begin + 1; i < end; i++)
        {
            lo = Vector3.Min(lo, faces[i].Low);
            hi = Vector3.Max(hi, faces[i].High);
        }
        if (end - begin <= 16) return new(lo, hi, begin, end);
        Vector3 size = hi - lo;
        int axis = size.X >= size.Y ? 0 : 1;
        if (size.Z > size[axis]) axis = 2;
        float cut = (lo[axis] + hi[axis]) * 1.5f;
        int mid = begin;
        for (int i = begin; i < end; i++)
        {
            var f = faces[i];
            if (f.A[axis] + f.B[axis] + f.C[axis] >= cut) continue;
            (faces[mid], faces[i]) = (faces[i], faces[mid]);
            mid++;
        }
        if (Math.Min(mid - begin, end - mid) < (end - begin) / 8)
            mid = (begin + end) / 2;
        return new(lo, hi, begin, end, Build(begin, mid), Build(mid, end));
    }

    private void Visit(Vector3 low, Vector3 high, Action<Triangle> query)
    {
        bool Outside(Vector3 a, Vector3 b) => a.X > high.X || a.Y > high.Y || a.Z > high.Z ||
                                              b.X < low.X || b.Y < low.Y || b.Z < low.Z;
        void Search(Branch node)
        {
            if (Outside(node.Low, node.High)) return;
            if (node.Left != null)
            {
                Search(node.Left);
                Search(node.Right!);
                return;
            }
            for (int i = node.Begin; i < node.End; i++)
                if (!Outside(faces[i].Low, faces[i].High)) query(faces[i]);
        }
        Search(root);
    }

    private readonly record struct Interval(double From, double To, double Z, double Dz)
    {
        internal bool CollisionOnly { get; init; }
        internal double RiserSpan { get; init; }
        internal double LevelSeam { get; init; }
        internal bool StartsTransfer(double previous) =>
            (LevelSeam > 0 && LevelSeam == From) || Math.Abs(At(From) - previous) > JoinError;
        internal Triangle Source { get; init; }
        internal Triangle? ExitFace { get; init; }
        internal double GradeX { get; init; }
        internal double GradeY { get; init; }
        internal double At(double t) => Z + Dz * t;
    }

    // Clip the entire XY segment against each projected triangle. This retains
    // every discontinuity, including unsupported slivers between nearby faces.
    private List<Interval> Floors(Vector3 start, Vector2 target, float bottom, float top)
        => ClipExterior(ProjectedFaces(start, target, bottom, top));

    private List<Interval> ProjectedFaces(Vector3 start, Vector2 target, float bottom, float top,
        bool undersides = false)
    {
        var origin = new Vector2(start.X, start.Y);
        List<Interval> spans = [];
        Visit(new(Vector2.Min(origin, target), bottom),
            new(Vector2.Max(origin, target), MathF.BitIncrement(top + height)), f =>
        {
            var n = Normal(f);
            if (undersides ? n.Z >= 0 : n.Z <= 0) return;
            double left = 0, right = 1;
            bool Clip(Vector3 a, Vector3 b)
            {
                // Identical arithmetic on either side of a shared edge.
                bool flip = a.X > b.X || (a.X == b.X && a.Y > b.Y);
                if (flip) (a, b) = (b, a);
                double Side(Vector2 p) => ((double)b.X - a.X) * ((double)p.Y - a.Y)
                                         - ((double)b.Y - a.Y) * ((double)p.X - a.X);
                double u = Side(origin), v = Side(target);
                if (flip != undersides) (u, v) = (-u, -v);
                if (u < 0 && v < 0) return false;
                if (u < 0) left = Math.Max(left, u / (u - v));
                if (v < 0) right = Math.Min(right, u / (u - v));
                return left < right;
            }
            if (!Clip(f.A, f.B) || !Clip(f.B, f.C) || !Clip(f.C, f.A)) return;
            double Z(Vector2 p) => f.A.Z - (n.X * ((double)p.X - f.A.X) + n.Y * ((double)p.Y - f.A.Y)) / n.Z;
            double z = Z(origin);
            spans.Add(new(left, right, z, Z(target) - z)
            {
                GradeX = -n.X / n.Z, GradeY = -n.Y / n.Z,
                CollisionOnly = !(f.Support || f.Transit && transitGrade > 0 &&
                    double.Hypot(n.X, n.Y) <= n.Z * transitGrade) || f.Low.Z > top,
                Source = f
            });
        });
        spans.Sort((a, b) => a.From.CompareTo(b.From));
        return spans;
    }

    internal Vector3 Anchor(Vector3 arrival, float tolerance)
    {
        RequireFinite(arrival);
        if (!float.IsFinite(tolerance) || tolerance < 0)
            throw new InvalidDataException("传送高度误差范围无效。");
        var hits = Floors(arrival, new(arrival.X, arrival.Y), arrival.Z - tolerance, arrival.Z + tolerance);
        Vector3? result = null;
        Exception? blocked = null;
        HashSet<float> levels = [];
        foreach (var hit in hits)
        {
            float z = (float)hit.Z;
            if (Math.Abs((double)z - arrival.Z) > tolerance || !levels.Add(z)) continue;
            var foot = new Vector3(arrival.X, arrival.Y, z);
            // An upward face below a solid road or a low ceiling may be
            // marked exposed elsewhere. Only count locally standable floors.
            try { CheckGround(foot, foot); }
            catch (Exception ex) when (ex is NavCollisionException or InvalidDataException)
            {
                blocked ??= ex;
                continue;
            }
            if (result.HasValue) throw new NotSupportedException($"传送落点 {arrival} 支撑层不唯一。");
            result = foot;
        }
        if (result.HasValue) return result.Value;
        if (blocked != null) throw blocked;
        throw new NotSupportedException($"传送落点 {arrival} 缺少已确认支撑。");
    }

    internal IReadOnlyList<Vector3> Trace(Vector3 start, Vector2 target)
    {
        RequireFinite(start);
        RequireFinite(new(target, 0));
        if (new Vector2(start.X, start.Y) == target)
        {
            CheckGround(start, start);
            return [start];
        }
        List<Vector3> path = [start];
        foreach (var band in WalkBands(start, target, steps: false))
        {
            var next = AtXY(start, target, band.To, band.At(band.To));
            CheckGround(path[^1], next);
            if (path[^1] != next) path.Add(next);
        }
        return path.AsReadOnly();
    }

    private static Vector3 AtXY(Vector3 from, Vector2 end, double t, double z) => new(
        (float)(from.X + ((double)end.X - from.X) * t),
        (float)(from.Y + ((double)end.Y - from.Y) * t), (float)z);

    // Crossings matter even when neither triangle ends there. Within each
    // open interval the vertical order of the active support planes is fixed.
    private static IEnumerable<(double Left, double Right, List<Interval> Active)> Slices(List<Interval> spans)
    {
        var cuts = new SortedSet<double> { 0, 1 };
        for (int i = 0; i < spans.Count; i++)
        {
            var a = spans[i];
            cuts.Add(a.From);
            cuts.Add(a.To);
            for (int j = i + 1; j < spans.Count && spans[j].From < a.To; j++)
            {
                var b = spans[j];
                if (a.Dz == b.Dz) continue;
                double x = (b.Z - a.Z) / (a.Dz - b.Dz);
                if (x > b.From && x < Math.Min(a.To, b.To)) cuts.Add(x);
            }
        }
        int next = 0;
        double prev = 0;
        List<Interval> active = [];
        foreach (var cut in cuts)
        {
            if (cut == 0) continue;
            while (next < spans.Count && spans[next].From <= prev) active.Add(spans[next++]);
            active.RemoveAll(s => s.To <= prev);
            yield return (prev, cut, active);
            prev = cut;
        }
    }

    private const double JoinError = 1e-8; // double plane evaluation, in metres
    internal const double StepLimit = .49;   // reference body, metres

    private IEnumerable<Interval> WalkBands(Vector3 start, Vector2 target, bool steps)
    {
        // A sloping riser occupies space above the *extension* of the low
        // tread. Find the edge on these projections before clipping. This
        // only proposes the transfer. CheckStep verifies both actual contacts
        // on the clipped exterior and sweeps all intervening geometry.
        var spans = steps
            ? StepProjections(start, target)
            : Floors(start, target, float.NegativeInfinity, float.PositiveInfinity);
        double z = start.Z;
        Interval? last = null;
        foreach (var (left, right, active) in Slices(spans))
        {
            Interval? top = null;
            double mid = (left + right) / 2;
            foreach (var s in active)
            {
                // At a terrain intersection the lower sheet is buried. Another
                // floor beyond step reach cannot take over the current level.
                double delta = Math.Abs(s.At(left) - z);
                if (delta > (left == 0 ? FootError : steps ? StepLimit : JoinError)) continue;
                if (top == null || s.At(mid) > top.Value.At(mid)) top = s;
            }
            if (top is not { } current)
            {
                if (last.HasValue) yield return last.Value;
                throw new NotSupportedException($"地面支撑中断或存在未建模的台阶 {AtXY(start, target, left, z)}。");
            }
            z = current.At(right);
            if (last is { } previous && previous.Z == current.Z && previous.Dz == current.Dz &&
                (current.LevelSeam == 0 || left != current.LevelSeam))
                last = previous with { To = right, RiserSpan = Math.Max(previous.RiserSpan, current.RiserSpan),
                    ExitFace = current.Source };
            else
            {
                if (last.HasValue) yield return last.Value;
                last = current with { From = left, To = right };
            }
        }
        if (last.HasValue) yield return last.Value;
    }

    // Verify the supplied XYZ line itself, independently of Trace's choices.
    // Error against a supporting plane is affine, so both extrema occur at
    // clipped endpoints. The union of admissible intervals must cover [0,1].
    internal void CheckGround(Vector3 start, Vector3 end)
    {
        RequireFinite(start);
        RequireFinite(end);
        if (start.X == end.X && start.Y == end.Y && start.Z != end.Z)
            throw new InvalidDataException("地面段不能垂直换层。");
        var spans = Floors(start, new(end.X, end.Y), Math.Min(start.Z, end.Z) - (float)FootError,
            Math.Max(start.Z, end.Z) + (float)FootError);
        double? previousZ = null;
        foreach (var (a, b, active) in Slices(spans))
        {
            double Expected(double t) => start.Z + ((double)end.Z - start.Z) * t;
            double? nextZ = null;
            foreach (var s in active)
            {
                if (previousZ.HasValue && Math.Abs(s.At(a) - previousZ.Value) > JoinError) continue;
                if (Math.Abs(s.At(a) - Expected(a)) > FootError || Math.Abs(s.At(b) - Expected(b)) > FootError)
                    continue;
                nextZ = Math.Max(nextZ ?? double.NegativeInfinity, s.At(b));
            }
            previousZ = nextZ ?? throw new InvalidDataException($"地面段缺少连续支撑 {Vector3.Lerp(start, end, (float)a)}。");
        }
        Sweep(start, end, 0, grounded: true);
    }
}
