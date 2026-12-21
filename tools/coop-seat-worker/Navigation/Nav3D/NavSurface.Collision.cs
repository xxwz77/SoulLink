using System.Numerics;

namespace SoulLink.CoopSeat;

internal sealed partial class NavSurface
{
    // Do separating-axis arithmetic in double, relative to the initial foot.
    private readonly record struct V(double X, double Y, double Z)
    {
        internal static V Delta(Vector3 to, Vector3 from) =>
            new((double)to.X - from.X, (double)to.Y - from.Y, (double)to.Z - from.Z);
        internal double Dot(V p) => X * p.X + Y * p.Y + Z * p.Z;
        internal V Cross(V p) => new(Y * p.Z - Z * p.Y, Z * p.X - X * p.Z, X * p.Y - Y * p.X);
    }

    private static V Normal(Triangle face) => V.Delta(face.B, face.A).Cross(V.Delta(face.C, face.A));

    // Standing body with a tapered lower leg and a point of sole contact.
    // The same body applies to every face, even a buried non-supporting
    // triangle bordering a walkable slope. In air the same horizontal
    // radius extends all the way to the sole unless support is proven.
    private double SoleRise => FootError + halfWidth * SoleGrade;

    // A disk on a single supporting plane. The inradius about the landing
    // point proves support everywhere, including every radial connection.
    // The SAT below enlarges the body to cover the entire translated disk.
    internal float VerifiedLandingRadius(Vector3 foot, float requested)
    {
        if (!float.IsFinite(requested) || requested < 0)
            throw new InvalidDataException("落地区域半径无效。");
        CheckGround(foot, foot);
        if (requested == 0) return 0;
        float verified = 0;
        var dz = Vector3.UnitZ * (float)FootError;
        Visit(foot - dz, foot + dz, f =>
        {
            if (!f.Support) return;
            var n = Normal(f);
            double offset = n.Dot(V.Delta(f.A, foot)) / n.Z;
            if (Math.Abs(offset) > FootError) return;
            double Clearance(Vector3 a, Vector3 b)
            {
                var edge = V.Delta(b, a);
                return edge.Cross(V.Delta(foot, a)).Z / double.Hypot(edge.X, edge.Y);
            }
            double room = Math.Min(Clearance(f.A, f.B), Math.Min(Clearance(f.B, f.C), Clearance(f.C, f.A)));
            if (!(room > verified)) return;
            float radius = Math.Min(requested, MathF.BitDecrement((float)room));
            while (radius > verified)
            {
                var area = new LandingDisk(radius, -n.X / n.Z, -n.Y / n.Z, offset);
                float width = MathF.BitIncrement(halfWidth + radius);
                float rise = MathF.BitIncrement((float)(maxGrade * radius + FootError));
                var extent = new Vector3(width, width, rise);
                bool blocked = false;
                Visit(foot - extent, foot + extent + Vector3.UnitZ * height, other =>
                {
                    if (!blocked && double.IsFinite(Contact(other, foot, foot, 0, true, area)))
                        blocked = true;
                });
                if (!blocked) { verified = radius; break; }
                radius *= .5f;
            }
        });
        return verified;
    }

    private readonly record struct LandingDisk(double Radius, double GradeX, double GradeY, double Offset)
    {
        // Translate (dx, dy, GradeX*dx + GradeY*dy), with hypot(dx,dy) <= Radius.
        internal double Pad(V axis) => Radius == 0 ? 0 :
            Radius * double.Hypot(axis.X + GradeX * axis.Z, axis.Y + GradeY * axis.Z);
    }

    // Closed swept volume. Caller must establish coverage and handle takeoff /
    // landing contacts separately. Margin bounds deviation from a straight chord.
    internal void CheckAir(Vector3 start, Vector3 end, float margin)
    {
        RequireFinite(start);
        RequireFinite(end);
        if (!float.IsFinite(margin) || margin < 0) throw new InvalidDataException("空中曲线误差范围无效。");
        Sweep(start, end, margin, grounded: false);
    }

    private void Sweep(Vector3 start, Vector3 end, float margin, bool grounded)
    {
        var radius = new Vector3(halfWidth + margin, halfWidth + margin, margin);
        double first = double.PositiveInfinity;
        Triangle obstacle = default;
        Visit(Vector3.Min(start, end) - radius,
            Vector3.Max(start, end) + radius + Vector3.UnitZ * height, face =>
        {
            double t = Contact(face, start, end, margin, grounded);
            if (t >= first) return;
            first = t;
            obstacle = face;
        });
        if (double.IsFinite(first))
            throw new NavCollisionException(new(Vector3.Lerp(start, end, (float)first),
                new(obstacle.A, obstacle.B, obstacle.C)));
        CheckOutside(start);
        if (start != end) CheckOutside(end);
        CheckOutsideChord(start,end);
    }

    // Intersect time intervals on every face normal and every edge cross
    // product. A zero-thickness barrier is still detected between endpoints.
    private double Contact(Triangle face, Vector3 start, Vector3 end, double margin, bool taper,
        LandingDisk area = default, LandingDisk? endArea = null)
    {
        var a = V.Delta(face.A, start);
        var b = V.Delta(face.B, start);
        var c = V.Delta(face.C, start);
        var move = V.Delta(end, start);
        double enter = 0, leave = 1;
        double baseZ = taper ? SoleRise : 0;
        bool Overlap(V axis)
        {
            double x = axis.Dot(a), y = axis.Dot(b), z = axis.Dot(c);
            double lateral = Math.Abs(axis.X) + Math.Abs(axis.Y);
            double pad = margin * (lateral + Math.Abs(axis.Z)) + area.Pad(axis);
            // Rotation-independent radius in every pose. The box's diagonal
            // corners add 41% to the radius and snag on adjacent rock faces.
            // Every tested projection must still separate the entire swept
            // solid. A missing separating axis can only cause rejection.
            double r = halfWidth * double.Hypot(axis.X, axis.Y);
            double min = Math.Min(baseZ * axis.Z, height * axis.Z) - r;
            double max = Math.Max(baseZ * axis.Z, height * axis.Z) + r;
            if (taper)
            {
                min = Math.Min(min, FootError * axis.Z);
                max = Math.Max(max, FootError * axis.Z);
            }
            double lo = Math.Min(x, Math.Min(y, z)) - max - pad - axis.Z * area.Offset;
            double hi = Math.Max(x, Math.Max(y, z)) - min + pad - axis.Z * area.Offset;
            double speed = axis.Dot(move);
            if (endArea is { } final)
            {
                // The enclosing support function varies linearly on this
                // chord. Solve the lower and upper inequalities separately.
                speed += axis.Z * (final.Offset - area.Offset);
                double change = final.Pad(axis) - area.Pad(axis);
                double lowRate = speed + change, highRate = speed - change;
                if (lowRate > 0) enter = Math.Max(enter, lo / lowRate);
                else if (lowRate < 0) leave = Math.Min(leave, lo / lowRate);
                else if (lo > 0) return false;
                if (highRate < 0) enter = Math.Max(enter, hi / highRate);
                else if (highRate > 0) leave = Math.Min(leave, hi / highRate);
                else if (hi < 0) return false;
                return enter <= leave;
            }
            if (speed == 0) return lo <= 0 && hi >= 0;
            if (speed < 0) (lo, hi) = (hi, lo);
            enter = Math.Max(enter, lo / speed);
            leave = Math.Min(leave, hi / speed);
            return enter <= leave;
        }

        double w = halfWidth, h = baseZ - FootError;
        // Test the two cone tangent planes parallel to this edge. Restricting
        // the lower leg to axis-aligned separating planes falsely blocks the
        // same tread when the staircase is rotated in the scene.
        bool Tangents(V v)
        {
            double length = double.Hypot(v.X, v.Y);
            if (length == 0 || h == 0) return true;
            double q = -v.Z * w / (length * h);
            if (Math.Abs(q) > 1) return true;
            double side = Math.Sqrt(Math.Max(0, 1 - q * q));
            double x = h * v.X / length, y = h * v.Y / length;
            return Overlap(new(q * x - side * y, q * y + side * x, w)) &&
                   Overlap(new(q * x + side * y, q * y - side * x, w));
        }
        // A sloping rim swept past a round sole has a common normal
        // perpendicular to the rim and the translation. Coordinate-axis
        // crosses alone miss this separating plane on oblique approaches.
        // Overlap still projects the complete body and both error bounds.
        bool Edge(V v) =>
            Overlap(v.Cross(move)) &&
            Overlap(new(0, v.Z, -v.Y)) && Overlap(new(-v.Z, 0, v.X)) && Overlap(new(v.Y, -v.X, 0)) &&
            (!taper || (Tangents(v) && Overlap(v.Cross(new(w, w, h))) && Overlap(v.Cross(new(w, -w, h))) &&
                        Overlap(v.Cross(new(-w, w, h))) && Overlap(v.Cross(new(-w, -w, h)))));

        // A corner may approach from between two edge normals. Include the
        // radial separating planes of the cylinder and cone at both ends
        // and the tangent planes parallel to the sweep between them.
        bool Radial(double x, double y)
        {
            double length = double.Hypot(x, y);
            return length == 0 || (Overlap(new(x, y, 0)) && (!taper || Overlap(new(x * h, y * h, -length * w))));
        }
        bool Vertex(V p) => Radial(p.X, p.Y) && Radial(p.X - move.X, p.Y - move.Y);

        bool hit = Overlap(new(1, 0, 0)) && Overlap(new(0, 1, 0)) && Overlap(new(0, 0, 1)) &&
                   Overlap(Normal(face)) &&
                   (!taper || (Overlap(new(h, 0, w)) && Overlap(new(-h, 0, w)) &&
                               Overlap(new(0, h, w)) && Overlap(new(0, -h, w)))) &&
                   Edge(V.Delta(face.B, face.A)) && Edge(V.Delta(face.C, face.B)) && Edge(V.Delta(face.A, face.C)) &&
                   Overlap(new(move.Y, -move.X, 0)) && (!taper || Tangents(move)) &&
                   Vertex(a) && Vertex(b) && Vertex(c);
        return hit ? enter : double.PositiveInfinity;
    }
}
