using System.Numerics;

namespace SoulLink.CoopSeat;

internal sealed partial class NavSurface
{
    internal readonly record struct GripSpan(Vector3 Low, Vector3 High, NavFace Face,
        bool MayGrip, float Clearance, bool StaticGrip, bool Back, bool Support, float FrontPadding);

    internal float GripHeight => .75f * height;
    internal float GripBodyHeight => height;
    internal float GripReach => .33f * height;
    internal float GripRadius => halfWidth;
    internal float LedgeDepth => halfWidth + .02f;

    // Intersect the original vertical plane with the actual triangle edges.
    // Canonical ordering gives identical endpoints on a shared mesh edge.
    // Winding matters: the wall normal must oppose the approach. A horizontal
    // underside, a back face or a traversable ramp cannot witness a grip.
    internal List<GripSpan> GripSection(Vector3 start, Vector2 target)
    {
        Vector2 origin = new(start.X, start.Y), delta = target - origin;
        var direction = Vector2.Normalize(delta);
        List<GripSpan> result = [];
        Visit(new(Vector2.Min(origin, target), float.NegativeInfinity),
            new(Vector2.Max(origin, target), float.PositiveInfinity), f =>
        {
            var n = Normal(f);
            double horizontal = double.Hypot(n.X, n.Y);
            double facing = -(n.X * direction.X + n.Y * direction.Y);
            bool grip = !f.Support && horizontal > 0 && facing >= .55 * horizontal &&
                n.Z >= -1e-6 * horizontal && n.Z <= .45 * horizontal;
            double Side(Vector3 p) => delta.X * ((double)p.Y - start.Y) - delta.Y * ((double)p.X - start.X);
            Vector3? first = null, second = null;
            void Edge(Vector3 a, Vector3 b)
            {
                double u = Side(a), v = Side(b);
                if (u > v) { (u, v) = (v, u); (a, b) = (b, a); }
                if (u > 0 || v < 0 || u == v) return;
                double t = u / (u - v);
                var d = V.Delta(b, a);
                var p = new Vector3((float)(a.X + d.X * t), (float)(a.Y + d.Y * t), (float)(a.Z + d.Z * t));
                if (first == null) first = p;
                else if (p != first) second = p;
            }
            Edge(f.A, f.B);
            Edge(f.B, f.C);
            Edge(f.C, f.A);
            if (first is not { } a || second is not { } b) return;
            if (a.Z > b.Z) (a, b) = (b, a);
            bool back = !f.Support && horizontal > 0 && -facing >= .55 * horizontal &&
                Math.Abs(n.Z) < 1e-6 * horizontal;
            // Same rotation-independent radius as Contact. The projection
            // along an oblique approach is longer than the normal radius.
            float clearance = grip || back ? (float)(halfWidth * horizontal / Math.Abs(facing)) : 0;
            // A fixed hand can rest on a nominally vertical cut whose
            // horizontal drift is unresolved in the stored float XY. Never
            // extend that allowance to a sloping overhang or to the sweep.
            static double Ulp(float v) => MathF.BitIncrement(v) - (double)v;
            double resolution = Math.Abs(direction.X) * Math.Max(Ulp(a.X), Ulp(b.X)) +
                                Math.Abs(direction.Y) * Math.Max(Ulp(a.Y), Ulp(b.Y));
            bool plumb = !f.Support && horizontal > 0 && facing >= .55 * horizontal &&
                Math.Abs(n.Z) * (b.Z - a.Z) <= resolution * facing && b.Z - a.Z > resolution;
            float padding = horizontal > 0 && facing >= .55 * horizontal && !f.Support
                ? (float)(halfWidth * horizontal / facing) : 0;
            result.Add(new(a, b, new(f.A, f.B, f.C), grip && a.Z < b.Z, clearance,
                (grip || plumb) && a.Z < b.Z, back && a.Z < b.Z, f.Support, padding));
        });
        return result;
    }

    internal bool GripEntry(Vector3 foot, Vector2 direction, NavFace hit) =>
        double.IsFinite(Contact(new(hit.A, hit.B, hit.C, false), foot, foot + new Vector3(direction * .04f, 0), 0, false));

    // The edge must join actual upward-facing support. Do not snap a hanging
    // wall to a disconnected slab, even when both heights are within reach.
    internal Vector3 GripLanding(Vector3 lip, Vector2 xy, GripSpan? adjoiningTop = null, NavFace? facingWall = null)
    {
        // The supporting sheet may be tessellated. Trace the union from
        // the actual lip, excluding discontinuities and competing planes.
        double Level(Vector3 start, Vector2 end, GripSpan? adjoining = null)
        {
            double z = start.Z;
            var floors = Floors(start, end, float.NegativeInfinity, float.PositiveInfinity);
            // If float rounding placed the rim just outside its own face,
            // the first exposed interval must start at that triangle's
            // geometric edge, not at an occlusion cut. Subsequent triangles
            // still have to join exactly, even on a tessellated top.
            if (adjoining is { Support: true } top && (top.Low == start || top.High == start))
            {
                double cell = double.Hypot(MathF.BitIncrement(start.X) - start.X,
                    MathF.BitIncrement(start.Y) - start.Y);
                for (int i = 0; i < floors.Count; i++)
                {
                    var s = floors[i];
                    if (s.From > 0 && s.To > s.From && s.Source == new Triangle(top.Face.A, top.Face.B, top.Face.C) &&
                        s.From * Vector2.Distance(new(start.X, start.Y), end) <= cell && Math.Abs(s.Z - start.Z) <= FootError &&
                        ProjectedFaces(start, end, float.NegativeInfinity, float.PositiveInfinity)
                            .Any(raw => raw.Source == s.Source && raw.From == s.From))
                        floors[i] = s with { From = 0 };
                }
                floors.Sort((a, b) => a.From.CompareTo(b.From));
            }
            foreach (var (left, right, active) in Slices(floors))
            {
                double? exit = null;
                foreach (var s in active)
                {
                    if (Math.Abs(s.At(left) - z) > (left == 0 ? FootError : 1e-8)) continue;
                    if (exit.HasValue && Math.Abs(exit.Value - s.At(right)) > 1e-8)
                        throw new NotSupportedException($"抓边点 {lip} 的平台高度不唯一。");
                    exit = s.At(right);
                }
                z = exit ?? throw new NotSupportedException($"抓边点 {lip} 缺少连续站立平台。");
            }
            return z;
        }
        var stand = new Vector3(xy, (float)Level(lip, xy, adjoiningTop));
        CheckGround(stand, stand);
        // Require room on both sides for a stable stance, even when the
        // original projection happens to follow the tip of a thin fin.
        var side = Vector2.Normalize(new Vector2(lip.Y - xy.Y, xy.X - lip.X)) * (halfWidth * .5f);
        if (facingWall is { } front)
        {
            var n = Normal(new(front.A, front.B, front.C, false));
            side = Vector2.Normalize(new((float)-n.Y, (float)n.X)) * (halfWidth * .5f);
        }
        Level(stand, xy - side);
        Level(stand, xy + side);
        return stand;
    }

    // While crossing the edge the airborne sole is a disk, not the
    // standing body's tapered contact point. On the actual landing plane
    // the maximum rise over this disk is radius * |gradient|. Never use a
    // blocking face to choose a higher arc. All sweeps remain mandatory.
    internal float GripCrest(Vector3 start, Vector3 lip, Vector3 stand)
    {
        double crest = Math.Max(lip.Z, stand.Z);
        foreach (var floor in Floors(stand, new(stand.X, stand.Y),
            stand.Z - (float)FootError, stand.Z + (float)FootError))
        {
            if (Math.Abs(floor.Z - stand.Z) > FootError) continue;
            double rise = halfWidth * double.Hypot(floor.GradeX, floor.GradeY);
            // The disk centre travels from the hanging position across
            // the lip. The supporting plane is affine, so its maximum on
            // this swept disk is attained at one of the two end disks.
            var delta = V.Delta(start, stand);
            double behind = delta.X * floor.GradeX + delta.Y * floor.GradeY;
            crest = Math.Max(crest, floor.Z + Math.Max(0, behind) + rise);
        }
        return (float)crest;
    }

    // Retain the same foot-shaped lower envelope as CheckGround on takeoff
    // and touchdown only. At all other times even a sole contact is blocking.
    internal void GripSweep(Vector3 start, Vector3 end, bool atFloor)
    {
        RequireFinite(start);
        RequireFinite(end);
        Sweep(start, end, 0, grounded: atFloor);
    }
}
