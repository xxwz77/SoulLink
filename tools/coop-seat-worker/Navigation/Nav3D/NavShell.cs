using System.Numerics;

namespace SoulLink.CoopSeat;

// The ordinary case has just one outside. Only a space actually reached
// under a roof during extraction can have another outside underneath it.
// The index is a permission mask, not a sampled heightmap. Exact contact
// is always computed on the source plane.
internal sealed class NavShell(float pitch, float height)
{
    private readonly record struct Band(float Bottom, float Top, bool Ground);
    private readonly Dictionary<(int X, int Y), List<Band>> cells = [];
    private int Cell(float x) => (int)Math.Floor((double)x / pitch);

    internal void Add(int x, int y, float low, float high, bool ground)
    {
        if (!cells.TryGetValue((x,y), out var bands)) cells[(x,y)] = bands = [];
        bands.Add(new(low, high, ground));
    }

    // The proof footprint is two cells wide. Query adjoining footprints
    // near a boundary, without extending their actual certified extent.
    internal bool Sheltered(Vector3 p, bool ground)
    {
        int x = Cell(p.X), y = Cell(p.Y);
        double u = (double)p.X / pitch, v = (double)p.Y / pitch;
        for (int j = y-1; j <= y+1; j++)
        for (int i = x-1; i <= x+1; i++)
        {
            if (Math.Abs(i+.5-u) > 1 || Math.Abs(j+.5-v) > 1 ||
                !cells.TryGetValue((i,j), out var bands)) continue;
            foreach (var b in bands)
                if ((!ground || b.Ground) && p.Z >= b.Bottom && p.Z + height <= b.Top) return true;
        }
        return false;
    }

    internal bool NearPassage(Vector3 lo, Vector3 hi)
    {
        int x0=Cell(lo.X)-2, x1=Cell(hi.X)+2, y0=Cell(lo.Y)-2, y1=Cell(hi.Y)+2;
        if ((long)(x1-x0+1)*(y1-y0+1) > 1024) return true;
        for (int j=y0; j<=y1; j++)
        for (int i=x0; i<=x1; i++)
            if (cells.TryGetValue((i,j), out var bands))
                foreach (var b in bands)
                    if (lo.Z <= b.Top + pitch && hi.Z >= b.Bottom - pitch) return true;
        return false;
    }

    // Intersect the centre line with the certified footprint prisms. A
    // single covered endpoint does not license traversing a sealed middle.
    internal bool Covers(Vector3 a, Vector3 b, double first, double last)
    {
        double dx=(double)b.X-a.X, dy=(double)b.Y-a.Y, dz=(double)b.Z-a.Z;
        for (double at=first; at<last;)
        {
            double end=at;
            int x=(int)Math.Floor((a.X+at*dx)/pitch), y=(int)Math.Floor((a.Y+at*dy)/pitch);
            for (int j=y-1;j<=y+1;j++)
            for (int i=x-1;i<=x+1;i++)
            {
                if (!cells.TryGetValue((i,j),out var bands)) continue;
                foreach (var band in bands)
                {
                    double l=first, r=last;
                    bool Include(double p, double d, double low, double high)
                    {
                        if (d==0) return low<=p && p<=high;
                        double t1=(low-p)/d, t2=(high-p)/d;
                        l=Math.Max(l,Math.Min(t1,t2)); r=Math.Min(r,Math.Max(t1,t2));
                        return l<=at && r>at;
                    }
                    if (Include(a.X,dx,(i-.5)*pitch,(i+1.5)*pitch) &&
                        Include(a.Y,dy,(j-.5)*pitch,(j+1.5)*pitch) &&
                        Include(a.Z,dz,band.Bottom,(double)band.Top-height)) end=Math.Max(end,r);
                }
            }
            if (end<=at) return false;
            at=end;
        }
        return true;
    }

    internal void Write(BinaryWriter writer)
    {
        writer.Write(pitch);
        writer.Write(height);
        writer.Write(cells.Sum(pair => pair.Value.Count));
        foreach (var ((x,y),bands) in cells)
        foreach (var b in bands)
        {
            writer.Write(x); writer.Write(y);
            writer.Write(b.Bottom); writer.Write(b.Top);
            writer.Write(b.Ground);
        }
    }

    internal static NavShell Read(BinaryReader reader, float radius, float body)
    {
        if (reader.ReadSingle() != radius || reader.ReadSingle() != body)
            throw new InvalidDataException("外表面与角色体积不一致，须重新制图。");
        int count = reader.ReadInt32();
        if (count is < 0 or > 12_000_000) throw new InvalidDataException("外表面开口数量异常。");
        var shell = new NavShell(radius, body);
        for (int k=0; k<count; k++)
        {
            int x=reader.ReadInt32(), y=reader.ReadInt32();
            float lo=reader.ReadSingle(), hi=reader.ReadSingle();
            if (!float.IsFinite(lo) || !float.IsFinite(hi) || hi-lo < body)
                throw new InvalidDataException("外表面开口无效。");
            bool ground = reader.ReadByte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException("入口标记无效。") };
            shell.Add(x,y,lo,hi,ground);
        }
        return shell;
    }
}

internal sealed partial class NavSpaceMap
{
    private NavShell? shell;

    private void ExtractShell(bool[]? heightfield, CancellationToken ct)
    {
        shell = new(radius, height);
        foreach (var (x,y,gap) in shelters)
            if (Root(gap.Component) == 0)
                shell.Add(x, y, MathF.BitDecrement((float)(gap.Bottom-soleRise)),
                    MathF.BitIncrement((float)gap.Top), gap.Walkable && Find(groundParents,gap.Component) == 0);
        shelters.Clear();
        // An incomplete source grid cannot prove that an overlapping
        // structure is embedded. Keep the original collision boundaries.
        if (heightfield != null && heightfield.Any(f => f) &&
            (terrain == null || terrain.Values.Any(tile => !tile.Complete))) return;
        // Unreachable surfaces used to be emitted as ordinary collision
        // triangles. Remove only when a complete, exposed sheet covers
        // the whole projection. Keep any wall bordering an accessible space.
        var roof = new List<NavSurface.Triangle>();
        for (int i=0; i<faces.Length; i++)
        {
            if (flags[i] != 2) continue;
            var f = faces[i];
            if (heightfield?[i] == true)
            {
                var xy = Vector3.Min(f.A,Vector3.Min(f.B,f.C));
                if (terrain == null || !terrain.TryGetValue((Tile(xy.X), Tile(xy.Y)), out var tile)
                    || !tile.Complete) continue;
            }
            roof.Add(new(f.A,f.B,f.C));
        }
        if (roof.Count == 0) return;
        var skin = new NavSurface(roof.ToArray(), radius, height, minNormal);
        for (int i=0; i<faces.Length; i++)
        {
            if ((i & 4095)==0) ct.ThrowIfCancellationRequested();
            if (flags[i] != 1 || kinds[i] <= 0) continue;
            var f = faces[i];
            // An overhead projection cannot prove a wall or an underside
            // buried. Keep obstructions, including non-walkable risers.
            var normal = Vector3.Cross(f.B-f.A,f.C-f.A);
            if (normal.Z < minNormal*normal.Length()) continue;
            var lo = Vector3.Min(f.A,Vector3.Min(f.B,f.C));
            var hi = Vector3.Max(f.A,Vector3.Max(f.B,f.C));
            if (shell.NearPassage(lo,hi) || !skin.Buried(f,lo,hi)) continue;
            flags[i] = 0;
            trimmed.Remove(i);
        }
    }
}

internal sealed partial class NavSurface
{
    private NavShell? shell;

    // Prove coverage by one upward face or a pair sharing a complete edge.
    // For a coplanar convex union, containment of all vertices suffices.
    // A hole, an unpaired edge or a crossing plane invalidates the proof.
    internal bool Buried(NavFace f, Vector3 lo, Vector3 hi)
    {
        bool covered = false;
        List<Triangle>? possible = null;
        static double Side(Vector3 a, Vector3 b, Vector3 p) =>
            ((double)b.X-a.X)*(p.Y-(double)a.Y) - ((double)b.Y-a.Y)*(p.X-(double)a.X);
        bool Inside(Vector3 a, Vector3 b) => Side(a,b,f.A)>=0 && Side(a,b,f.B)>=0 && Side(a,b,f.C)>=0;
        bool Pair(Vector3 a, Vector3 b, Vector3 c, Vector3 d) =>
            Side(c,a,d) >= 0 && Side(d,b,c) >= 0 && Inside(b,c) && Inside(c,a) && Inside(a,d) && Inside(d,b);
        bool Joins(Vector3 a, Vector3 b, Vector3 c, Triangle t) =>
            (t.A==b && t.B==a && Pair(a,b,c,t.C)) || (t.B==b && t.C==a && Pair(a,b,c,t.A)) ||
            (t.C==b && t.A==a && Pair(a,b,c,t.B));
        Visit(lo with {Z=hi.Z}, hi with {Z=float.PositiveInfinity}, t =>
        {
            if (covered) return;
            var n = Normal(t);
            if (n.Z<=0 || n.Dot(V.Delta(t.A,f.A)) <= FootError*n.Z ||
                n.Dot(V.Delta(t.A,f.B)) <= FootError*n.Z || n.Dot(V.Delta(t.A,f.C)) <= FootError*n.Z) return;
            if (Inside(t.A,t.B) && Inside(t.B,t.C) && Inside(t.C,t.A)) { covered=true; return; }
            possible ??= [];
            foreach (var q in possible)
                if (Joins(t.A,t.B,t.C,q) || Joins(t.B,t.C,t.A,q) || Joins(t.C,t.A,t.B,q))
                { covered=true; return; }
            if (possible.Count<32) possible.Add(t);
        });
        return covered;
    }

    // Sweeping against a skin alone misses a motion starting wholly
    // inside it. Reject that state even when no triangle is crossed.
    private void CheckOutside(Vector3 p, bool groundEntry = false)
    {
        if (shell == null) return;
        bool under = false;
        Visit(p,p with {Z=float.PositiveInfinity}, t =>
        {
            if (under || !t.Support && !t.Transit) return;
            var n=Normal(t);
            if (n.Z <= 0 || n.Dot(V.Delta(t.A,p)) <= FootError*n.Z) return;
            static double Side(Vector3 a, Vector3 b, Vector3 point) =>
                (b.X-(double)a.X)*(point.Y-(double)a.Y)-(b.Y-(double)a.Y)*(point.X-(double)a.X);
            under = Side(t.A,t.B,p)>=0 && Side(t.B,t.C,p)>=0 && Side(t.C,t.A,p)>=0;
        });
        if (under && !shell.Sheltered(p,groundEntry)) throw new InvalidDataException($"位置位于实体内部或下层没有已连通入口 {p}。");
    }

    private void CheckOutsideChord(Vector3 a, Vector3 b)
    {
        if (shell == null || a == b) return;
        // The swept body already rejects direct hits. Any remaining
        // overhead skin must be above the head for its entire overlap.
        float low = MathF.BitDecrement(Math.Min(a.Z,b.Z)+height);
        foreach (var s in ProjectedFaces(a, new(b.X,b.Y),low,float.PositiveInfinity))
        {
            if (!s.Source.Support && !s.Source.Transit) continue;
            double mid=(s.From+s.To)*.5;
            if (s.At(mid) <= a.Z + (b.Z-(double)a.Z)*mid + FootError) continue;
            if (!shell.Covers(a,b,s.From,s.To))
                throw new InvalidDataException($"移动中间进入无连通入口的内部空间 {Vector3.Lerp(a,b,(float)mid)}。");
        }
    }
}
