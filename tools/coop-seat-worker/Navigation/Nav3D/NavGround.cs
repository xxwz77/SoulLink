using System.Collections.Immutable;
using System.Numerics;

namespace SoulLink.CoopSeat;

internal static class NavGround
{
    internal const string StepWarning = "踏面与净空已按参考体型复核，跨步高度及重心转移距离尚未逐角色标定。";
    internal static IReadOnlyList<NavLeg> Build(NavSurface map, int nodeId, Vector3 from, Vector2 target) =>
        map.BuildGround(nodeId, from, target);

    internal static void Check(NavSurface map, NavLeg leg)
    {
        if (leg.Points.IsDefaultOrEmpty || leg.Points.Length < 2)
            throw new InvalidDataException("地面动作缺少轨迹。");
        if (leg.Motion == NavMotion.Step)
        {
            if (leg.Command == null && leg.ActionIndex == null && leg.Uncertainty != StepWarning)
                throw new InvalidDataException("踏步缺少参考步态说明。");
            map.CheckStep(leg.Points);
            return;
        }
        if (leg.Motion != NavMotion.Ground) throw new InvalidDataException("地面段的动作类型错误。");
        for (int i = 1; i < leg.Points.Length; i++)
            map.CheckGround(leg.Points[i - 1], leg.Points[i]);
    }
}

internal sealed partial class NavSurface
{
    // Resolve a rounded curve vertex against the same sheet. In large world
    // coordinates one float Y ulp can approach a millimetre. Do not increase
    // the permitted Z residual or turn this into a nearest-floor lookup.
    private Vector3 ContactVertex(Vector3 start, Vector2 end, double t, double z)
    {
        var p = AtXY(start, end, t, z);
        double ex = start.X + ((double)end.X - start.X) * t - p.X;
        double ey = start.Y + ((double)end.Y - start.Y) * t - p.Y;
        double error = maxGrade * double.Hypot(ex, ey) + FootError;
        var possible = Floors(p, new(p.X, p.Y), (float)(z - error), (float)(z + error));
        double? level = null;
        foreach (var s in possible)
            if (Math.Abs(s.Z - z) <= error && (level == null || s.Z > level.Value)) level = s.Z;
        if (!level.HasValue)
        {
            // Prefer the blocking triangle to a vague precision error when
            // the projected contact is inside a different surface.
            Sweep(p, p, 0, grounded: true);
            throw new NotSupportedException($"地面接触点精度不足 {p}。");
        }
        return p with { Z = (float)level };
    }

    // A tread transfer has one planted foot on each side. Keep the high
    // contact at the lip and give the low leg room to extend along the chord.
    // The bounds below are a reference gait, not a measured avatar animation.
    private const double LowReach = .42, HighReach = .06;

    // Keep the transfer apex on the approach side of the high tread. Rounding
    // it into the higher plane prematurely cuts through the riser before the
    // new foot can plant. Only quantise along the original transfer chord.
    private static Vector3 StepLip(Vector3 from, Vector3 to, double t, double before, double after)
    {
        double dx = (double)to.X - from.X, dy = (double)to.Y - from.Y;
        double x = from.X + dx * t, y = from.Y + dy * t;
        double length = double.Hypot(dx, dy);
        double z = Math.Max(Math.Max(before, after), Math.Max(from.Z, to.Z));
        double sign = Math.Sign(after - before);
        Vector2 end = new(to.X, to.Y);
        for (int i = 0; i <= 16; i++)
        {
            double u = t - sign * i * .0000625 / length;
            if (!(u > 0 && u < 1)) break;
            var p = AtXY(from, end, u, z);
            if (sign * ((p.X - x) * dx + (p.Y - y) * dy) <= 0 &&
                double.Hypot(p.X - x, p.Y - y) <= .001)
                return p;
        }
        throw new NotSupportedException($"踏步边缘无法精确保存 {AtXY(from, end, t, z)}。");
    }

    // Locate a genuine inclined riser between two treads. At the low end it
    // must meet or emerge through the lower tread, at the high end it must
    // meet the higher one. Extend the *reference plane* under the riser only
    // to measure its rise at the high lip. This never grants foot support:
    // both actual plants and ordinary walking edges use clipped Floors.
    private List<Interval> StepProjections(Vector3 start, Vector2 end)
    {
        var facesOnLine = ProjectedFaces(start, end, float.NegativeInfinity, float.PositiveInfinity);
        var treads = facesOnLine.Where(f => !f.CollisionOnly).ToList();
        var starts = treads.ToLookup(f => f.From);
        var ends = treads.ToLookup(f => f.To);
        double length = double.Hypot((double)end.X - start.X, (double)end.Y - start.Y);
        int count = treads.Count;
        // Separately exported panels may share a corner, with the other
        // corner of the rim stored at adjacent floats. Only accept the
        // two real, closed edges as opposite ends of a step. Never widen
        // Floors(), which must continue to reject unplanted foot positions.
        for (int j = 0; j < count; j++)
        {
            var left = treads[j];
            // A triangle boundary in the room below may project exactly
            // onto this edge. Only a neighbouring tread can close it.
            if (left.To == 1 || starts[left.To].Any(t =>
                Math.Abs(t.At(t.From) - left.At(left.To)) <= StepLimit)) continue;
            int lo = j + 1, hi = count;
            while (lo < hi)
            {
                int m = (lo + hi) / 2;
                if (treads[m].From <= left.To) lo = m + 1;
                else hi = m;
            }
            for (int k = lo; k < count; k++)
            {
                var right = treads[k];
                double gap = right.From - left.To;
                if (gap * length >= LowReach) break;
                double z0 = left.At(left.To), z1 = right.At(right.From);
                var p = AtXY(start, end, left.To, z0);
                if (Math.Abs(z0-z1) <= FootError)
                {
                    if (gap * length <= FootError && MatchingRims(left.Source, right.Source, p))
                        treads.Add(right with { From = left.To, To = right.From, RiserSpan = gap, LevelSeam = left.To });
                    continue;
                }
                // On neighbouring closed slabs the leading shin can meet the
                // raised slab while the trailing foot is still on the lower.
                // Require both facing walls at the actual departure / arrival
                // edges. A missing fragment of terrain has no such proof.
                double dz = Math.Abs(z1-z0);
                if (dz > StepLimit || gap * length >= halfWidth) continue;
                var q = AtXY(start, end, right.From, z1);
                if (!(gap * length < dz * halfWidth / SoleRise && OpposingLips(left.Source, right.Source, p, q)) &&
                    !BoardSlot(left, right, p, q, gap * length)) continue;
                var lower = z1 > z0 ? left : right;
                // Only extend a reference plane that keeps its lower rank
                // over the slot. A step must still start at the higher lip.
                if (z1 > z0 ? lower.At(right.From) >= z1 - JoinError : lower.At(left.To) >= z0 - JoinError) continue;
                treads.Add(lower with { From = left.To, To = right.From, RiserSpan = gap });
            }
        }
        var sides = facesOnLine.Where(f => f.CollisionOnly && f.Dz != 0 &&
            double.Hypot(f.GradeX, f.GradeY) > maxGrade).ToArray();
        var byLip = sides.ToLookup(s => s.Dz > 0 ? s.To : s.From);
        static bool JoinedAtVertex(Triangle a, Triangle b, Triangle side)
        {
            static bool Has(Triangle f, Vector3 p) => f.A == p || f.B == p || f.C == p;
            bool Shared(Vector3 p) => Has(b, p) && Has(side, p);
            return Shared(a.A) || Shared(a.B) || Shared(a.C);
        }
        ILookup<double, Interval>? underside = null;
        // An inclined face can finish in a vertical triangle. Its XY
        // projection has zero area, so ProjectedFaces cannot supply it.
        // Require the complete shared edge on each of the two neighbours.
        bool ClosedTip(Interval low, Interval high, double t)
        {
            var p = AtXY(start, end, t, low.At(t));
            var q = AtXY(start, end, t, high.At(t));
            if (q.Z <= p.Z || q.Z - p.Z > StepLimit) return false;
            bool joined = false;
            static bool Contains(Triangle f, Vector3 v) => f.A == v || f.B == v || f.C == v;
            static int Shared(Triangle f, Triangle g) => (Contains(f,g.A) ? 1 : 0)
                + (Contains(f,g.B) ? 1 : 0) + (Contains(f,g.C) ? 1 : 0);
            Visit(p - new Vector3(.001f), q + new Vector3(.001f), wall =>
            {
                if (Normal(wall).Z == 0 && Shared(wall, low.Source) == 2 && Shared(wall, high.Source) == 2 &&
                    (Contains(wall, low.Source.A) && Contains(high.Source, low.Source.A) ||
                     Contains(wall, low.Source.B) && Contains(high.Source, low.Source.B) ||
                     Contains(wall, low.Source.C) && Contains(high.Source, low.Source.C)))
                    joined = true;
            });
            return joined;
        }
        bool FoldedEdge(Interval side, Interval low, double foot, double edge)
        {
            // A bevel can fold back in XY. Demand an actual underside
            // joining both edges in XYZ; the underside never bears weight.
            if (foot == edge) return false;
            underside ??= ProjectedFaces(start, end, float.NegativeInfinity, float.PositiveInfinity,
                undersides: true).ToLookup(s => s.From);
            return underside[Math.Min(foot, edge)].Any(s =>
                s.To == Math.Max(foot, edge) && Math.Abs(s.At(foot) - side.At(foot)) <= JoinError &&
                Math.Abs(s.At(edge) - low.At(edge)) <= JoinError);
        }
        List<(Interval Side, Interval Tread, double Lip)> bevels = [];
        foreach (var upper in sides)
        {
            bool up = upper.Dz > 0;
            double lip = up ? upper.To : upper.From;
            var high = (up ? starts[lip] : ends[lip])
                .Where(h => Math.Abs(h.At(lip) - upper.At(lip)) <= JoinError ||
                    ClosedTip(upper, h, lip)).ToArray();
            if (high.Length == 0) continue;
            // A single riser often consists of several triangles. Trace them
            // down from the upper lip. No hopping over a missing interval.
            Queue<Interval> pending = new();
            HashSet<Interval> visited = [];
            pending.Enqueue(upper);
            while (pending.TryDequeue(out var side))
            {
                if (!visited.Add(side)) continue;
                foreach (var tread in high) bevels.Add((side, tread, lip));
                double foot = up ? side.From : side.To;
                for (int i = 0; i < count; i++)
                {
                    var low = treads[i];
                    double edge = up ? low.To : low.From;
                    if (edge < side.From || edge > side.To || lip == edge || Math.Abs(lip - edge) * length > LowReach)
                        continue;
                    double from = up ? Math.Max(side.From, low.From) : Math.Min(side.To, low.To);
                    // A pair of plates can meet at a welded corner and
                    // diverge slightly at the other end. The high plate's
                    // side must cover the entire projected seam. Require a
                    // real shared XYZ vertex, never an XY snap tolerance.
                    if (side.At(edge) < low.At(edge) - JoinError &&
                        !high.Any(h => JoinedAtVertex(h.Source, low.Source, upper.Source))) continue;
                    if (side.At(from) > low.At(from) + JoinError && !FoldedEdge(side, low, foot, edge))
                        continue;
                    double rise = upper.At(lip) - low.At(lip);
                    if (rise <= JoinError || rise > StepLimit) continue;
                    treads.Add(low with
                    {
                        From = Math.Min(edge, lip), To = Math.Max(edge, lip), RiserSpan = Math.Abs(edge - lip)
                    });
                }
                if (Math.Abs(lip - foot) * length >= LowReach) continue;
                foreach (var lower in byLip[foot])
                    if ((lower.Dz > 0) == up && Math.Abs(lower.At(foot) - side.At(foot)) <= JoinError)
                        pending.Enqueue(lower);
            }
        }
        // Opposing bevels on floor panels can meet below the walkable
        // edges. Both chains must run continuously from a real tread to
        // their common point in XYZ. Even a tiny missing interval breaks
        // this proof. The transfer is still subject to both foot checks.
        var ascending = bevels.Where(v => v.Side.Dz > 0).ToArray();
        foreach (var a in bevels.Where(v => v.Side.Dz < 0))
        foreach (var b in ascending)
        {
            double span = b.Lip - a.Lip;
            if (span <= 0 || span * length >= LowReach) continue;
            double x = Math.Max(a.Side.From, b.Side.From), y = Math.Min(a.Side.To, b.Side.To);
            if (x > y || a.Side.At(x) < b.Side.At(x) - JoinError ||
                b.Side.At(y) < a.Side.At(y) - JoinError) continue;
            double crossing = (a.Side.Z - b.Side.Z) / (b.Side.Dz - a.Side.Dz);
            double valley = a.Side.At(Math.Clamp(crossing, x, y));
            double za = a.Tread.At(a.Lip), zb = b.Tread.At(b.Lip);
            if (Math.Max(za, zb) - valley > StepLimit) continue;
            var low = za < zb ? a.Tread : b.Tread;
            double lip = za < zb ? b.Lip : a.Lip;
            double rise = Math.Max(za, zb) - low.At(lip);
            if (rise < -JoinError || (rise <= JoinError && za < zb)) continue;
            treads.Add(low with { From = a.Lip, To = b.Lip, RiserSpan = span,
                LevelSeam = rise <= JoinError ? a.Lip : 0 });
        }
        if (treads.Count > count) treads.Sort((a, b) => a.From.CompareTo(b.From));
        return treads;
    }

    // Separately modelled boards can leave a slot even when neither shin
    // meets a riser. Require two real opposing sides at the exact tread
    // edges and mapped ground underneath the complete opening. These sides
    // may taper. Their depth must exceed the width being crossed. The
    // reference plane is for a two-plant Step only, never for CheckGround.
    private bool BoardSlot(Interval left, Interval right, Vector3 p, Vector3 q, double width)
    {
        if (!OpposingLips(left.Source, right.Source, p, q, width)) return false;
        var profile = NavAirProfile.Diagnostic;
        double bottom = Math.Max(p.Z, q.Z) - .5 * profile.MaxFallSpeed * profile.MaxFallSpeed / profile.Gravity;
        double covered = 0;
        double level = Math.Min(p.Z, q.Z) - StepLimit;
        foreach (var floor in Floors(p, new(q.X, q.Y), (float)bottom, (float)level))
        {
            if (floor.From > covered) return false;
            if (Math.Max(floor.At(floor.From), floor.At(floor.To)) >= level ||
                Math.Min(floor.At(floor.From), floor.At(floor.To)) < bottom) continue;
            covered = Math.Max(covered, floor.To);
            if (covered == 1) return true;
        }
        return false;
    }

    private bool OpposingLips(Triangle left, Triangle right, Vector3 p, Vector3 q, double? slot = null)
    {
        static bool Has(Triangle f, Vector3 v) => v == f.A || v == f.B || v == f.C;
        Vector2? Side(Triangle top, Vector3 contact)
        {
            Vector2? answer = null;
            var pad = new Vector3(.002f);
            Visit(contact-pad, contact+pad, face =>
            {
                var n = Normal(face);
                if (slot.HasValue ? double.Hypot(n.X, n.Y) <= maxGrade * Math.Abs(n.Z) :
                    n.Z != 0 || n.X == 0 && n.Y == 0) return;
                void Check(Vector3 a, Vector3 b, Vector3 c)
                {
                    if (!Has(top,a) || !Has(top,b)) return;
                    if (slot is { } width ? Math.Min(a.Z, b.Z) - c.Z <= width :
                        !(c.X == a.X && c.Y == a.Y && c.Z < a.Z ||
                          c.X == b.X && c.Y == b.Y && c.Z < b.Z)) return;
                    var axis = b-a;
                    var u = Vector3.Dot(contact-a,axis) / axis.LengthSquared();
                    if (!(u>0 && u<1) || Vector3.Distance(contact,a+u*axis) > .002f) return;
                    answer = Vector2.Normalize(new((float)n.X,(float)n.Y));
                }
                Check(face.A,face.B,face.C); Check(face.B,face.C,face.A); Check(face.C,face.A,face.B);
            });
            return answer;
        }
        var dir = new Vector2(q.X-p.X,q.Y-p.Y);
        return Side(left,p) is {} a && Side(right,q) is {} b &&
            Vector2.Dot(a,b) < -.999f && Vector2.Dot(a,dir)>0 && Vector2.Dot(b,dir)<0;
    }

    private bool MatchingRims(Triangle left, Triangle right, Vector3 edge)
    {
        static bool Adjacent(float x, float y) => x == y || MathF.BitIncrement(Math.Min(x,y)) == Math.Max(x,y);
        static bool Has(Triangle f, Vector3 p) => f.A == p || f.B == p || f.C == p;
        static Vector3[] Corners(Triangle t) => [t.A, t.B, t.C];
        foreach (var common in Corners(left))
        {
            if (!Has(right, common)) continue;
            foreach (var p in Corners(left))
            foreach (var q in Corners(right))
            {
                if (p == common || p == q || p.Z != q.Z || !Adjacent(p.X, q.X) || !Adjacent(p.Y, q.Y)) continue;
                var ab = p - common;
                var u = Vector3.Dot(edge - common, ab) / ab.LengthSquared();
                if (!(u > 0 && u < 1) || Vector3.Distance(edge, common + u * ab) > .002) continue;
                Vector3? first = null, second = null;
                Visit(edge - new Vector3(.002f), edge + new Vector3(.002f), f =>
                {
                    if (!Has(f, common)) return;
                    var normal = Vector3.Cross(f.B - f.A, f.C - f.A);
                    if (normal.Z != 0 || normal == default || f.Low.Z >= Math.Max(common.Z, p.Z)) return;
                    if (Has(f, p)) first = Vector3.Normalize(normal);
                    if (Has(f, q)) second = Vector3.Normalize(normal);
                });
                if (first is {} a && second is {} b && Vector3.Dot(a, b) < -.99999f) return true;
            }
        }
        return false;
    }

    // A sharp crease can fall between two representable float XY pairs.
    // Quantise its parameter *on the original chord*, preferring the pair
    // closest to the actual intersection of the two planes. CheckGround
    // still has to verify both resulting edges without a tolerance change.
    private Vector3 CreaseVertex(Vector3 start, Vector2 end, Interval a, Interval b, double distance)
    {
        double t = a.To, z = a.At(t);
        double x = start.X + ((double)end.X - start.X) * t;
        double y = start.Y + ((double)end.Y - start.Y) * t;
        double residual = double.PositiveInfinity, best = t, level = z;
        double extent = Math.Min(.0008 / distance, Math.Min(t - a.From, b.To - t) / 2);
        for (int i = 0; i <= 16; i++)
        {
            double u = t + (i % 2 == 0 ? i / 2 : -(i + 1) / 2) * extent / 8;
            var p = AtXY(start, end, u, z);
            double dx = p.X - x, dy = p.Y - y;
            double miss = Math.Abs(dx * (a.GradeX - b.GradeX) + dy * (a.GradeY - b.GradeY));
            if (miss >= residual) continue;
            residual = miss;
            best = u;
            level = u < t ? a.At(u) : b.At(u);
            if (miss < FootError / 2) break;
        }
        var q = ContactVertex(start, end, best, level);
        if (residual <= FootError) return q;
        // Both planes meet at this *same* physical edge. If the float point
        // falls just to one side of the crease, minimise worst-case error on
        // both adjacent chords. Never alter the tolerance used for replay.
        double centre = z + ((a.GradeX + b.GradeX) * (q.X - x) + (a.GradeY + b.GradeY) * (q.Y - y)) / 2;
        return Math.Abs(centre - q.Z) <= FootError ? q with { Z = (float)centre } : q;
    }

    internal IReadOnlyList<NavLeg> BuildGround(int nodeId, Vector3 from, Vector2 target)
    {
        RequireFinite(new(target, 0));
        CheckGround(from, from);
        double distance = double.Hypot((double)target.X - from.X, (double)target.Y - from.Y);
        if (distance == 0) return [new(nodeId, NavMotion.Ground, [from, from])];
        var legs = new List<NavLeg>();
        List<Interval> bands = [];
        NotSupportedException? gap = null;
        try
        {
            foreach (var band in WalkBands(from, target, steps: true)) bands.Add(band);
        }
        catch (NotSupportedException ex) when (bands.Count > 0)
        {
            // Audit earlier contacts first. A later missing tread must not
            // hide the actual first wall, ceiling or step failure.
            gap = ex;
        }
        var breaks = Enumerable.Range(1, bands.Count - 1)
            .Where(i => bands[i].StartsTransfer(bands[i - 1].At(bands[i].From)))
            .ToArray();
        var ground = new List<Vector3> { from };
        void Add(Vector3 p)
        {
            if (ground[^1] == p) return;
            CheckGround(ground[^1], p);
            ground.Add(p);
        }
        void Flush()
        {
            if (ground.Count > 1) legs.Add(new(nodeId, NavMotion.Ground, ground.ToImmutableArray()));
        }
        int cursor = 0;
        double SharedPlant(int first, int second)
        {
            // On a short tread the high foot needs only its plant, while
            // the low leg needs room to rise to the next lip. Split by
            // the two directed reaches rather than halving every tread.
            double x = bands[first].From, y = bands[second].From;
            double exit = bands[first].At(x) > bands[first - 1].At(x) ? HighReach : LowReach;
            double enter = bands[second].At(y) > bands[second - 1].At(y) ? LowReach : HighReach;
            if (exit == LowReach && enter == LowReach)
            {
                // A shared low tread can lie between a small downward
                // panel seam and a full upward step. Reserve the extension
                // each leg needs for its own rise and inclined face.
                double Weight(int edge, int low, double t)
                {
                    // The cylinder approaches the edge along its normal.
                    // At a shallow angle the same rise needs more lead on
                    // the chord. Compute the actual crossing direction.
                    var high = edge == low ? bands[edge - 1].ExitFace ?? bands[edge - 1].Source : bands[edge].Source;
                    double dx = (double)target.X - from.X, dy = (double)target.Y - from.Y;
                    double px = from.X + dx * t, py = from.Y + dy * t;
                    double normalSpeed = 1;
                    void Edge(Vector3 a, Vector3 b)
                    {
                        double u = (double)b.X - a.X, v = (double)b.Y - a.Y;
                        double length = double.Hypot(u, v);
                        if (length == 0 || Math.Abs(u * (py - a.Y) - v * (px - a.X)) > length * JoinError) return;
                        double speed = Math.Abs(u * dy - v * dx) / (length * distance);
                        if (speed > 0) normalSpeed = Math.Min(normalSpeed, speed);
                    }
                    Edge(high.A, high.B);
                    Edge(high.B, high.C);
                    Edge(high.C, high.A);
                    double rise = Math.Abs(bands[edge].At(t) - bands[edge - 1].At(t));
                    double clear = rise == 0 ? 0 : Math.Min(halfWidth, rise * halfWidth / (SoleRise - FootError));
                    return Math.Max(bands[low].RiserSpan * distance, clear / normalSpeed) + .001;
                }
                exit = Weight(first, first, x);
                enter = Weight(second, second - 1, y);
            }
            return x + (y - x) * exit / (exit + enter);
        }
        Vector3 Follow(double until)
        {
            while (cursor + 1 < bands.Count && bands[cursor].To < until)
            {
                var part = bands[cursor++];
                Add(CreaseVertex(from, target, part, bands[cursor], distance));
            }
            Vector3 point;
            try { point = ContactVertex(from, target, until, bands[cursor].At(until)); }
            catch (NavCollisionException hit)
            {
                // An occluded endpoint can lie well inside the obstacle.
                // Report the first contact from the last accepted vertex.
                Sweep(ground[^1], hit.Hit.FootAtContact, 0, grounded: true);
                throw;
            }
            Add(point);
            return point;
        }
        for (int j = 0; j < breaks.Length; j++)
        {
            int i = breaks[j];
            double t = bands[i].From;
            double a = bands[i - 1].At(t), b = bands[i].At(t);
            double left = j == 0 ? 0 : SharedPlant(breaks[j - 1], i);
            double right = j + 1 == breaks.Length ? bands[^1].To : SharedPlant(i, breaks[j + 1]);
            // A toe cannot plant in a narrow notch between overlapping slabs.
            // Test one transfer with both feet on real treads, keeping the
            // low-side and high-side reach of a single step. Never bridge
            // over an unobserved interval or step over a raised object.
            if (j + 1 < breaks.Length)
            {
                int last = breaks[j + 1];
                double far = bands[last].From;
                var high = bands[last].At(far);
                double limit = j + 2 == breaks.Length ? bands[^1].To : SharedPlant(last, breaks[j + 2]);
                double clearance = Math.Max(0, a - b) + Math.Max(0, high - bands[last - 1].At(far));
                if ((far - t) * distance < Math.Min(LowReach, halfWidth * clearance / SoleRise) &&
                    Math.Abs(high - a) <= StepLimit)
                {
                    var cross = high > a ? far : t;
                    var begin = Math.Max(left, cross - ((high > a ? LowReach : HighReach) - .002) / distance);
                    var finish = Math.Min(limit, cross + ((high > a ? HighReach : LowReach) - .002) / distance);
                    if (begin < t && finish > far)
                    {
                        int rearIndex = i - 1, frontIndex = last;
                        while (rearIndex > cursor && bands[rearIndex].From > begin) rearIndex--;
                        while (frontIndex+1 < bands.Count && bands[frontIndex].To < finish) frontIndex++;
                        NavLeg? exchange = null;
                        try
                        {
                            var firstFoot = ContactVertex(from, target, begin, bands[rearIndex].At(begin));
                            var lastFoot = ContactVertex(from, target, finish, bands[frontIndex].At(finish));
                            var crown = CompoundTransfer(firstFoot, lastFoot);
                            exchange = new(nodeId, NavMotion.Step, [firstFoot, crown, lastFoot])
                                { Uncertainty = NavGround.StepWarning };
                        }
                        catch (Exception error) when (NavCompiler.IsBreak(error)) { }
                        if (exchange != null)
                        {
                            Follow(begin);
                            Flush();
                            cursor = frontIndex;
                            ground = [exchange.Points[^1]];
                            legs.Add(exchange);
                            j++;
                            continue;
                        }
                    }
                }
            }
            // Prefer a plant on the immediately adjoining plane when it
            // offers enough room to clear the lip. Never interpolate over a
            // convex tread break merely to use a full stride on a small rise.
            double Reach(bool low, Interval tread)
            {
                double amount = (low ? LowReach : HighReach) - .001;
                double available = (tread.To - tread.From) * distance;
                if (available > (low ? Math.Max(Math.Abs(b - a) / maxGrade, tread.RiserSpan * distance) : 0) + .002)
                    amount = Math.Min(amount, available - .001);
                return amount / distance;
            }
            double before = Math.Max(left, t - Reach(b > a, bands[i - 1]));
            double after = Math.Min(right, t + Reach(b <= a, bands[i]));
            var rear = Follow(before);
            Flush();
            cursor = i;
            while (cursor + 1 < bands.Count && bands[cursor].To < after) cursor++;
            var toe = ContactVertex(from, target, after, bands[cursor].At(after));
            // Keep weight on the high planted foot through the lip. On a
            // descending tread the planted heel can be higher than the edge.
            var actualEnd = new Vector2(toe.X, toe.Y);
            var lip = AtXY(from, target, t, Math.Max(Math.Max(a, b), Math.Max(rear.Z, toe.Z)));
            // Quantised feet determine the exact saved transfer chord. Its
            // intersection with an oblique edge may differ from that of the
            // long source chord by more than one XY float cell.
            double? lastZ = null;
            foreach (var piece in WalkBands(rear, actualEnd, steps: true))
            {
                double firstZ = piece.At(piece.From);
                if (lastZ is { } last && piece.StartsTransfer(last))
                {
                    lip = StepLip(rear, toe, piece.From, last, firstZ);
                    break;
                }
                lastZ = piece.At(piece.To);
            }
            NavLeg step = new(nodeId, NavMotion.Step, [rear, lip, toe]) { Uncertainty = NavGround.StepWarning };
            CheckStep(step.Points);
            legs.Add(step);
            ground = [toe];
        }
        if (gap != null)
        {
            Follow(Math.Max(bands[^1].From, bands[^1].To - .001 / distance));
            throw gap;
        }
        Follow(1);
        Flush();
        return legs.AsReadOnly();
    }

    internal void CheckStep(ImmutableArray<Vector3> points)
    {
        if (points.Length != 3) throw new InvalidDataException("踏步应有前后落脚点和高踏面边缘。");
        var a = points[0];
        var lip = points[1];
        var b = points[2];
        RequireFinite(lip);
        CheckGround(a, a);
        CheckGround(b, b);
        var end = new Vector2(b.X, b.Y);
        double length = double.Hypot((double)b.X - a.X, (double)b.Y - a.Y);
        if (length <= 0 || length > LowReach + HighReach + .001 || Math.Abs(b.Z - a.Z) > StepLimit)
            throw new InvalidDataException("跨步距离或高度超出体型限制。");
        // Re-intersect the two saved foot contacts with the map. Require a
        // single actual riser, with supporting surfaces up to both edges.
        bool found = false;
        double? previous = null;
        var checkBands = WalkBands(a, end, steps: true).ToArray();
        if (checkBands.Skip(1).Where((part, i) => part.StartsTransfer(checkBands[i].At(part.From))).Take(2).Count() == 2)
        {
            if (lip != CompoundTransfer(a, b))
                throw new InvalidDataException("凹缝跨步与实际接触不一致。");
            return;
        }
        foreach (var band in checkBands)
        {
            double z = band.At(band.From);
            if (previous is { } last && band.StartsTransfer(last))
            {
                double rear = length * band.From, front = length - rear;
                if (found || Math.Min(rear, front) <= 0 ||
                    rear > (z > last ? LowReach : HighReach) + .001 ||
                    front > (z > last ? HighReach : LowReach) + .001 ||
                    lip != StepLip(a, b, band.From, last, z))
                    throw new InvalidDataException($"步态与实际踏面边缘不符 {lip}，前后跨度 {rear:F5} / {front:F5}，" +
                        $"复核边缘 {AtXY(a, end, band.From, Math.Max(z, last))}。");
                found = true;
            }
            previous = band.At(band.To);
        }
        if (!found || Math.Abs(previous!.Value - b.Z) > FootError)
            throw new InvalidDataException($"踏步没有连续的两侧支撑 {lip}。");
        Sweep(a, lip, 0, grounded: true);
        Sweep(lip, b, 0, grounded: true);
    }

    private Vector3 CompoundTransfer(Vector3 a, Vector3 b)
    {
        static InvalidDataException Reject() => new("凹缝缺少可达的两侧落脚面。");
        CheckGround(a, a);
        CheckGround(b, b);
        Vector2 end = new(b.X, b.Y);
        double length = double.Hypot((double)b.X - a.X, (double)b.Y - a.Y);
        if (length <= 0 || length > LowReach + HighReach || Math.Abs(b.Z - a.Z) > StepLimit) throw Reject();
        var changes = new List<(double T, double Before, double After)>();
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        double? previous = null;
        foreach (var part in WalkBands(a, end, steps: true))
        {
            if (part.LevelSeam != 0) throw Reject();
            var start = part.At(part.From);
            if (previous is {} z && part.StartsTransfer(z)) changes.Add((part.From, z, start));
            // The intermediate tread may not itself be a virtual bevel.
            // The outer contacts are checked on the actual planted feet.
            if (part.RiserSpan != 0 && changes.Count == 1) throw Reject();
            var finish = part.At(part.To);
            min = Math.Min(min, Math.Min(start, finish));
            max = Math.Max(max, Math.Max(start, finish));
            previous = finish;
        }
        if (changes.Count != 2 || previous == null || Math.Abs(previous.Value - b.Z) > FootError ||
            max - min > StepLimit)
            throw Reject();
        // A narrow slit leading to a lower slab is not a tread. Prove
        // continuous exposure at the bottom along the actual chord.
        if ((changes[1].T - changes[0].T) * length >= halfWidth *
            (Math.Max(0, changes[0].Before - changes[0].After) +
             Math.Max(0, changes[1].After - changes[1].Before)) / SoleRise)
            throw Reject();
        var span = changes[0].T;
        var exposed = Floors(a, end, (float)min - (float)FootError, (float)max + (float)FootError);
        // In a notch, a bevel on the way down can hide the beginning of
        // the low sheet. Require the *real*, descending face to meet the
        // high lip and intersect the sheet exactly where it is exposed.
        if (changes[0].Before > changes[0].After)
        {
            foreach (var s in ProjectedFaces(a, end, (float)min - (float)FootError, (float)max + (float)FootError))
            {
                if (!s.CollisionOnly || s.From != changes[0].T || s.Dz >= 0 ||
                    Math.Abs(s.At(s.From) - changes[0].Before) > JoinError) continue;
                foreach (var floor in exposed)
                    if (floor.From > span && floor.From < changes[1].T && floor.From <= s.To &&
                        Math.Abs(floor.At(floor.From) - s.At(floor.From)) <= JoinError &&
                        Math.Abs(floor.At(s.From) - changes[0].After) <= JoinError)
                        span = floor.From;
            }
        }
        foreach (var floor in exposed)
        {
            if (floor.From > span || floor.To <= span) continue;
            double at = floor.At(span);
            if (at < min - FootError || at > max + FootError) continue;
            span = floor.To;
        }
        if (span < changes[1].T) throw Reject();
        bool up = changes[1].After > changes[0].Before;
        var edge = changes[up ? 1 : 0];
        if (length * edge.T > (up ? LowReach : HighReach) ||
            length * (1 - edge.T) > (up ? HighReach : LowReach)) throw Reject();
        var lip = StepLip(a, b, edge.T, edge.Before, edge.After);
        Sweep(a, lip, 0, grounded: true);
        Sweep(lip, b, 0, grounded: true);
        return lip;
    }
}
