using System.Numerics;

namespace SoulLink.CoopSeat;

internal static class NavAnchorSupport
{
    // A catalogue entry is a spawn reference. The first saved pose is the
    // supported pose, never a line drawn from a potentially embedded reference.
    internal static Vector3 Resolve(NavSurface map, Vector3 arrival, float measurementTolerance) =>
        map.ResolveSpawn(arrival, measurementTolerance);
}

internal sealed partial class NavSurface
{
    internal Vector3 ResolveSpawn(Vector3 arrival, float tolerance)
    {
        RequireFinite(arrival);
        if (!(tolerance >= 0 && tolerance < height))
            throw new InvalidDataException("传送高度误差范围无效。");
        var xy = new Vector2(arrival.X, arrival.Y);
        var levels = ProjectedFaces(arrival, xy, arrival.Z - tolerance, arrival.Z + tolerance);
        // Do not bypass a blocked or ambiguous direct match by trying a different layer.
        var foot = tolerance == 0 || levels.Any(l => !l.CollisionOnly && Math.Abs((double)(float)l.Z - arrival.Z) <= tolerance)
            ? Anchor(arrival, tolerance)
            : TerrainSpawn(arrival, tolerance);

        if (arrival.Z > foot.Z)
        {
            // The complete settling movement must be clear, including the head
            // at the spawn reference. Stop on the first contact.
            Sweep(arrival, foot, 0, grounded: true);
        }
        else if (arrival.Z < foot.Z) CheckSpawnSheet(arrival, foot);
        return foot;
    }

    // A nominal reference can be slightly inside the landing slope. Only
    // the actual contact face and its edge-connected continuation may touch
    // the correction. Do not exempt every nearby upward-facing triangle.
    private void CheckSpawnSheet(Vector3 arrival, Vector3 foot)
    {
        List<Triangle> sheet = [], contacts = [];
        var radius = new Vector3(halfWidth, halfWidth, 0);
        Visit(arrival - radius, foot + radius + Vector3.UnitZ * (float)FootError, f =>
        {
            var n = Normal(f);
            bool Inside(Vector3 a, Vector3 b) => V.Delta(b, a).Cross(V.Delta(foot, a)).Z >= 0;
            if (f.Support && Math.Abs(n.Dot(V.Delta(f.A, foot))) <= FootError * n.Z &&
                Inside(f.A, f.B) && Inside(f.B, f.C) && Inside(f.C, f.A))
                sheet.Add(f);
            else if (double.IsFinite(Contact(f, arrival, foot, 0, f.Support)))
                contacts.Add(f);
        });
        foreach (var f in contacts)
        {
            bool Reversed(Vector3 a, Vector3 b) =>
                f.A == b && f.B == a || f.B == b && f.C == a || f.C == b && f.A == a;
            if (!f.Support || !sheet.Any(s => Reversed(s.A, s.B) || Reversed(s.B, s.C) || Reversed(s.C, s.A)))
                throw new NotSupportedException($"传送落点 {arrival} 与支撑之间存在阻挡。");
        }
    }

    // The BigWorld height field stores 513 samples across a 1024 m tile.
    // Permit a sub-cell disagreement only inside the actual elevation range
    // of ONE complete cell. No extrapolation to unconnected faces or flat
    // platforms. Match the two 3D endpoints of its shared diagonal exactly.
    private Vector3 TerrainSpawn(Vector3 arrival, float tolerance)
    {
        const float pitch = 1024f / (513 - 1);
        float x = MathF.Floor(arrival.X / pitch) * pitch;
        float y = MathF.Floor(arrival.Y / pitch) * pitch;
        Vector2 sw = new(x, y), se = new(x + pitch, y), nw = new(x, y + pitch), ne = new(x + pitch, y + pitch);
        List<(Vector3 SE, Vector3 NW, Vector3 Corner)> halves = [];
        Visit(new(sw, arrival.Z - height), new(ne, arrival.Z + height), f =>
        {
            if (!f.Support) return;
            Vector3? east = null, west = null, corner = null;
            foreach (var p in new[] { f.A, f.B, f.C })
            {
                var xy = new Vector2(p.X, p.Y);
                if (xy == se) east = p;
                if (xy == nw) west = p;
                if (xy == sw || xy == ne) corner = p;
            }
            if (east.HasValue && west.HasValue && corner.HasValue)
                halves.Add((east.Value, west.Value, corner.Value));
        });
        Vector3? result = null;
        foreach (var (east, west, a) in halves)
        foreach (var (otherEast, otherWest, b) in halves)
        {
            if (east != otherEast || west != otherWest || a.X != x || b.X != x + pitch) continue;
            float low = Math.Min(Math.Min(a.Z, b.Z), Math.Min(east.Z, west.Z));
            float high = Math.Max(Math.Max(a.Z, b.Z), Math.Max(east.Z, west.Z));
            if (arrival.Z < low || arrival.Z > high) continue;
            var triangle = (arrival.X - x) + (arrival.Y - y) <= pitch
                ? new Triangle(a, east, west) : new Triangle(b, west, east);
            var n = Normal(triangle);
            var foot = arrival with { Z = (float)(arrival.Z + n.Dot(V.Delta(triangle.A, arrival)) / n.Z) };
            // A large cell on a hillside can span several metres. Beyond the
            // measurement interval only the contact end of the body's ground
            // profile can account for a discrepancy. A larger drop needs its
            // own airborne evidence; it cannot be folded into the anchor.
            double error = Math.Abs((double)foot.Z - arrival.Z);
            if (error >= height || error - tolerance > SoleRise) continue;
            if (foot.Z > arrival.Z)
            {
                // Never lift onto a different slab. The SAME slope must also
                // explain the reference within the character's own footprint.
                var downhill = new Vector2((float)n.X, (float)n.Y);
                if (downhill == Vector2.Zero) continue;
                var xy = new Vector2(foot.X, foot.Y) + Vector2.Normalize(downhill) * halfWidth;
                var edge = new Vector3(xy, foot.Z);
                edge.Z += (float)(n.Dot(V.Delta(triangle.A, edge)) / n.Z);
                if (edge.Z > arrival.Z + tolerance) continue;
                CheckGround(foot, edge);
            }
            CheckGround(foot, foot);
            if (result.HasValue && result.Value != foot)
                throw new NotSupportedException($"传送落点 {arrival} 存在多层高度场。");
            result = foot;
        }
        return result ?? throw new NotSupportedException($"传送落点 {arrival} 缺少已确认支撑或连续高度场。");
    }
}
