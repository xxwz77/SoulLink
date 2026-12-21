using System.IO.Compression;
using System.Numerics;
using Triangle = SoulLink.CoopSeat.NavSurface.Triangle;

namespace SoulLink.CoopSeat;

internal static class NavSurfaceTests
{
    private static Triangle[] Road(float left, float right, float z = 0, float? endZ = null, bool support = true)
    {
        Vector3 a = new(left, -2, z), b = new(right, -2, endZ ?? z);
        Vector3 c = new(right, 2, endZ ?? z), d = new(left, 2, z);
        return [new(a, b, c, support), new(c, d, a, support)];
    }

    private static Triangle[] Wall(float y1, float y2, float lo = 0, float hi = 4)
    {
        Vector3 a = new(2, y1, lo), b = new(2, y2, lo), c = new(2, y2, hi), d = new(2, y1, hi);
        return [new(a, b, c), new(c, d, a)];
    }

    private static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (Exception ex) when (ex is NavCollisionException or NotSupportedException or InvalidDataException) { return; }
        throw new InvalidOperationException("NavSurface accepted " + reason);
    }

    internal static void Run()
    {
        var start = Vector3.Zero;
        var end = new Vector3(4, 0, 0);
        var target = new Vector2(4, 0);
        var road = Road(-1, 5);
        NavSurface bridge = new([.. road, .. Road(-1, 5, 3),
            .. Enumerable.Range(1, 60).SelectMany(i => Road(-1, 5, -i / 20f, support: false))]);
        var onBridge = new Vector3(0, 0, 3);
        if (bridge.Anchor(new(0, 0, .05f), .1f) != start || bridge.Anchor(onBridge, .1f) != onBridge ||
            bridge.Trace(start, target)[^1] != end || bridge.Trace(onBridge, target)[^1] != end + onBridge)
            throw new InvalidOperationException("NavSurface lost a road level.");
        Reject(() => bridge.Anchor(new(0, 0, 1.5f), 2), "ambiguous anchor");
        Reject(() => bridge.Anchor(new(0, 0, -2), .1f), "buried support");
        Reject(() => bridge.CheckGround(start, end + onBridge), "straight bridge shortcut");
        Reject(() => bridge.CheckGround(start, onBridge), "vertical switch");
        Reject(() => new NavSurface([.. road, .. Road(-1, 5, 1.6f)]).Anchor(start, 0), "low roof");
        NavSurface buried = new([.. road, .. Road(-1, 5, -.3f)]);
        if (buried.Anchor(start, .35f) != start || buried.Trace(start, target)[^1] != end)
            throw new InvalidOperationException("NavSurface counted a buried floor as a second road.");
        Reject(() => buried.Anchor(new(0, 0, -.3f), 0), "buried anchor without clearance");

        NavSurface ramp = new([.. Road(-1, 1), .. Road(1, 3, 0, 1), .. Road(3, 5, 1)]);
        var raised = end + Vector3.UnitZ;
        var path = ramp.Trace(start, target);
        if (!path.Contains(new(1, 0, 0)) || !path.Contains(new(3, 0, 1)) || path[^1] != raised ||
            ramp.Trace(raised, Vector2.Zero)[^1] != start)
            throw new InvalidOperationException("NavSurface lost a slope break.");
        Reject(() => ramp.CheckGround(start, raised), "smoothed slope");
        Reject(() => new NavSurface(Road(-1, 1, 0, 4)).Anchor(new(0, 0, 2), 0), "steep slope");
        Reject(() => new NavSurface([.. Road(-1, 2), .. Road(2, 5, .15f)]).Trace(start, target), "vertical step");
        // The projected line starts on a road and switches at a true
        // plane/plane intersection, not at either triangle's boundary.
        var crossing = new NavSurface([.. road, .. Road(-1, 5, -1.5f, 1.5f)]);
        var crossed = NavGround.Build(crossing, 1, start, target);
        foreach (var leg in crossed) NavGround.Check(crossing, leg);
        if (crossed.Count != 1 || !crossed[0].Points.Contains(new(2, 0, 0)) || crossed[0].Points[^1] != raised)
            throw new InvalidOperationException("NavSurface lost an interior support crossing.");
        Reject(() => crossing.CheckGround(start, end), "buried road after crossing");

        var stairs = new NavSurface([.. Road(-1, 2), .. Road(2, 5, .2f), .. Wall(-2, 2, 0, .2f)]);
        var top = new Vector3(4, 0, .2f);
        foreach (var legs in new[] { NavGround.Build(stairs, 2, start, target),
                     NavGround.Build(stairs, 3, top, Vector2.Zero) })
        {
            var step = legs.Single(s => s.Motion == NavMotion.Step);
            if (step.Points[1] != new Vector3(2, 0, .2f) ||
                legs[0].Points[^1] != step.Points[0] || legs[^1].Points[0] != step.Points[^1])
                throw new InvalidOperationException("Step did not use the real tread or share contacts.");
            foreach (var leg in legs) NavGround.Check(stairs, leg);
            Reject(() => NavGround.Check(stairs, step with
            {
                Points = step.Points.SetItem(1, step.Points[1] + Vector3.UnitZ)
            }), "inflated step height");
            Reject(() => NavGround.Check(stairs, step with { Uncertainty = null }), "uncalibrated step certification");
            Reject(() => NavGround.Check(new NavSurface(road), step), "phantom step");
        }
        var flightOfStairs = new NavSurface([.. Road(-1, 1), .. Road(1, 1.35f, .17f),
            .. Road(1.35f, 1.7f, .34f), .. Road(1.7f, 5, .51f)]);
        var climbed = NavGround.Build(flightOfStairs, 4, start, target);
        if (climbed.Count(s => s.Motion == NavMotion.Step) != 3 || climbed[^1].Points[^1].Z != .51f)
            throw new InvalidOperationException("NavSurface lost a tread in a flight.");
        foreach (var leg in climbed) NavGround.Check(flightOfStairs, leg);
        // An oblique riser can occupy several projected triangles. It is a
        // continuous boundary, not a missing tread or a walkable ramp.
        var bevel = new NavSurface([.. Road(-1, 2), .. Road(2, 2.02f, 0, .12f), .. Road(2.02f, 5, .12f)]);
        var raisedFoot = end with { Z = .12f };
        foreach (var legs in new[] { NavGround.Build(bevel, 6, start, target),
                     NavGround.Build(bevel, 7, raisedFoot, Vector2.Zero) })
        {
            if (legs.Count(s => s.Motion == NavMotion.Step) != 1)
                throw new InvalidOperationException("Inclined riser was not preserved.");
            foreach (var leg in legs) NavGround.Check(bevel, leg);
        }
        Reject(() => NavGround.Build(new NavSurface([.. Road(-1, 2), .. Road(2.004f, 2.02f, 0, .12f),
            .. Road(2.02f, 5, .12f)]), 6, start, target), "unsupported gap before riser");
        Reject(() => bevel.CheckGround(start, raisedFoot), "ground shortcut through riser");
        NavSurface Trim(float left) => new([.. Road(-1, 5, -.30f), .. Road(-1, 2),
            .. Road(left, 2.014f, 0, .024f), .. Road(2.014f, 2.09f, .024f),
            .. Road(2.09f, 2.104f, .024f, 0), .. Road(2.104f, 5)]);
        var trim = Trim(2);
        var across = NavGround.Build(trim, 8, start, target);
        if (across.Count(s => s.Motion == NavMotion.Step) != 2 ||
            across.SelectMany(s => s.Points).Any(p => p.Z < 0))
            throw new InvalidOperationException("Beveled strip switched to buried support.");
        foreach (var leg in across) NavGround.Check(trim, leg);
        Reject(() => NavGround.Build(Trim(2.002f), 8, start, target), "seam turning into buried support");
        // Two beveled panels must physically meet, even when the step
        // starts and finishes at the same height.
        NavSurface Panels(float join, float z) => new([.. Road(-1, 2), .. Road(2, 2.08f, 0, -.24f),
            .. Road(join, 2.12f, -.24f, z), .. Road(2.12f, 5, z)]);
        foreach (float z in new[] { 0f, .014f })
        {
            var panels = Panels(2.04f, z);
            var far = end with { Z = z };
            foreach (var steps in new[] { NavGround.Build(panels, 9, start, target),
                         NavGround.Build(panels, 9, far, Vector2.Zero) })
            {
                if (steps.Count(s => s.Motion == NavMotion.Step) != 1)
                    throw new InvalidOperationException("Panel transfer lost its two contacts.");
                foreach (var leg in steps) NavGround.Check(panels, leg);
                Reject(() => NavGround.Check(Panels(2.08001f, z), steps.Single(s => s.Motion == NavMotion.Step)),
                    "recorded step over a panel gap");
            }
            Reject(() => panels.CheckGround(start, far), "ground walk through a beveled seam");
            Reject(() => NavGround.Build(Panels(2.08001f, z), 9, start, target), "missing panel bevel");
        }
        // Two separately capped boards over a known floor. The small rise
        // cannot explain the opening as a vertical riser or a flat walk.
        NavSurface DeckSlot(float right = 2.20f, bool closed = true, bool hole = false, bool obstacle = false)
        {
            List<Triangle> pieces = [.. Road(-1, 2), .. Road(right, 5, .055f)];
            pieces.AddRange(Road(-1, hole ? 2.08f : 5, -3));
            if (hole) pieces.AddRange(Road(2.09f, 5, -3));
            pieces.Add(new(new(2, 2, 0), new(2, -2, 0), new(1.98f, -2, -.4f), false));
            if (closed) pieces.Add(new(new(right, -2, .055f), new(right, 2, .055f),
                new(right + .02f, 2, -.34f), false));
            if (obstacle) pieces.AddRange(Road(2.06f, 2.18f, 1, support: false));
            return new(pieces.ToArray());
        }
        var slot = DeckSlot();
        var high = end with { Z = .055f };
        foreach (var sequence in new[] { NavGround.Build(slot, 1, start, target),
                     NavGround.Build(slot, 1, high, Vector2.Zero) })
        {
            var transfer = sequence.Single(s => s.Motion == NavMotion.Step);
            foreach (var leg in sequence) NavGround.Check(slot, leg);
            foreach (var bad in new[] { DeckSlot(closed: false), DeckSlot(hole: true), DeckSlot(obstacle: true), DeckSlot(2.25f) })
            {
                Reject(() => NavGround.Build(bad, 1, start, target), "invalid slot");
                Reject(() => NavGround.Check(bad, transfer), "saved transfer without both rims and clearance");
            }
        }
        Reject(() => slot.CheckGround(start, high), "walk across a slot");
        var shortStairs = new NavSurface([.. Road(-1, 1), .. Road(1, 1.272f, .17f),
            .. Road(1.272f, 5, .475f)]);
        foreach (var sequence in new[] { NavGround.Build(shortStairs, 1, start, target),
                     NavGround.Build(shortStairs, 1, end with { Z = .475f }, Vector2.Zero) })
        {
            if (sequence.Count(s => s.Motion == NavMotion.Step) != 2)
                throw new InvalidOperationException("Short tread was skipped.");
            foreach (var leg in sequence) NavGround.Check(shortStairs, leg);
        }
        // Enter an oblique low tread over a small panel edge. An even
        // split leaves the low foot inside the next, much taller step.
        Triangle[] Oblique(float left, float right, float z)
        {
            Vector3 Skew(Vector3 v) => v with { X = v.X + .5f * v.Y };
            return Road(left, right, z).Select(f => new Triangle(Skew(f.A), Skew(f.B), Skew(f.C))).ToArray();
        }
        var dip = new NavSurface([.. Oblique(-1, 1, .011f), .. Oblique(1, 1.19f, 0),
            .. Oblique(1.19f, 5, .21f)]);
        foreach (var steps in new[] { NavGround.Build(dip, 1, start with { Z = .011f }, target),
                     NavGround.Build(dip, 1, end with { Z = .21f }, Vector2.Zero) })
        {
            if (steps.Count(s => s.Motion == NavMotion.Step) != 2)
                throw new InvalidOperationException("Oblique low tread was skipped.");
            foreach (var leg in steps) NavGround.Check(dip, leg);
        }
        Reject(() => NavGround.Build(new NavSurface([.. Road(-1, 2), .. Road(2, 5, .6f)]), 2, start, target),
            "vertical barrier beyond step reach");
        Reject(() => NavGround.Build(new NavSurface([.. Road(-1, 2), .. Road(2, 5, .2f),
            .. Wall(-2, 2, 0, 1)]), 2, start, target), "hidden wall on step");
        NavSurface gap = new([.. Road(-1, 1.01f), .. Road(1.01001f, 5)]);
        Reject(() => gap.Trace(start, target), "narrow crack");
        Reject(() => NavGround.Build(gap, 2, start, target), "step over missing support");
        Reject(() => gap.CheckGround(start, end), "unsupported saved segment");
        // One shared corner and two independently closed panels. The
        // overlapping reach of the feet permits a step, never ordinary walking.
        NavSurface Joint(float offset, bool closed)
        {
            var q = new Vector3(2, -2, 0);
            var l = new Vector3(2, 2, 0);
            var r = new Vector3(offset, 2, 0);
            var lower = q - Vector3.UnitZ;
            var right = Road(2, 5);
            right[1] = right[1] with { B = r };
            Triangle[] sides = closed ? [new(l, q, lower), new(q, r, lower)] : [];
            return new([.. Road(-1, 2), .. right, .. sides]);
        }
        float adjacent = MathF.BitIncrement(2f);
        var joined = Joint(adjacent, true);
        Reject(() => joined.CheckGround(start, end), "walking straight over separated closed rims");
        Reject(() => NavGround.Build(Joint(adjacent, false), 2, start, target), "open rim with adjacent floats");
        Reject(() => NavGround.Build(Joint(MathF.BitIncrement(adjacent), true), 2, start, target), "non-adjacent panel edges");
        NavSurface Slot(float middle) => new([.. Road(-1, 1, .05f), .. Road(1, 1.04f, middle), .. Road(1.04f, 5, .20f)]);
        NavSurface Curbs(float width, bool sealedEdge)
        {
            float x = 1 + width;
            Triangle side = new(new(1,2,0),new(1,-2,0),new(1,2,-1));
            Triangle facing = new(new(x,-2,.2f),new(x,2,.2f),new(x,2,-.8f));
            Triangle[] edges = sealedEdge ? [side, facing] : [facing];
            return new([.. Road(-1,1),.. Road(x,5,.2f),.. edges]);
        }
        var curbs = Curbs(.04f,true);
        Reject(() => NavGround.Build(Curbs(.04f,false),5,start,target), "unsealed edge at a raised curb");
        Reject(() => NavGround.Build(Curbs(.30f,true),5,start,target), "separated curb beyond shin reach");
        Reject(() => curbs.CheckGround(start, end with { Z = .2f }), "straight line across raised curbs");
        foreach (var (map, a, b) in new[] { (joined, start, end),
                     (curbs, start, end with { Z = .2f }),
                     (Slot(0), start with { Z = .05f }, end with { Z = .20f }),
                     (Slot(.06f), start with { Z = .05f }, end with { Z = .20f }) })
        {
            foreach (var chain in new[] { NavGround.Build(map, 3, a, target), NavGround.Build(map, 4, b, Vector2.Zero) })
            {
                var transfer = chain.Single(l => l.Motion == NavMotion.Step);
                foreach (var leg in chain) NavGround.Check(map, leg);
                Reject(() => NavGround.Check(map, transfer with
                { Points = transfer.Points.SetItem(1, transfer.Points[1] + Vector3.UnitZ * .01f) }),
                    "raised centre of a short transfer");
            }
        }
        if (gap.VerifiedLandingRadius(new(1, 0, 0), .1f) is <= 0 or > .01f)
            throw new InvalidOperationException("NavSurface landing region crossed a gap.");
        Reject(() => new NavSurface([.. Road(-1, 2), .. Road(2, 5, .0001f)])
            .CheckGround(start, end), "discontinuous floors within roundoff");

        NavSurface blocked = new([.. road, .. Wall(-1, 1)]);
        try
        {
            NavGround.Build(new NavSurface([.. Road(-1, 3), .. Wall(-1, 1)]), 5, start, target);
            throw new InvalidOperationException("Unreported initial wall.");
        }
        catch (NavCollisionException collision) when (collision.Hit.FootAtContact.X < 2) { }
        var open = new NavSurface(road);
        Vector3 near = new(1.5f, .8f, 0);
        if (open.VerifiedLandingRadius(near, .8f) != .8f ||
            blocked.VerifiedLandingRadius(near, .8f) is <= 0 or >= .26f ||
            open.VerifiedLandingRadius(new(-1, 0, 0), .8f) != 0 ||
            open.VerifiedLandingRadius(near, 0) != 0)
            throw new InvalidOperationException("NavSurface landing disk ignored a wall or support boundary.");
        var sloped = new NavSurface([.. Road(-1, 5, -.25f, 1.25f), .. Road(-1, 5, 1.79f, support: false)]);
        if (sloped.VerifiedLandingRadius(start, .7f) is <= 0 or >= .36f)
            throw new InvalidOperationException("NavSurface landing disk ignored a low roof on a slope.");
        Reject(() => open.VerifiedLandingRadius(start, -1), "negative landing radius");
        Reject(() => blocked.Trace(start, target), "zero-thickness wall");
        Reject(() => blocked.CheckGround(start, end), "zero-thickness wall in saved segment");
        Reject(() => blocked.CheckAir(start with { Z = 1 }, end with { Z = 1 }, 0), "wall in air");
        NavSurface Corner(float x, float z = .45f) => new([.. road,
            new(new(x, x, z), new(x + .7f, x - .1f, z), new(x - .1f, x + .7f, z))]);
        Corner(.182f).CheckGround(start, start);
        Reject(() => Corner(.16f).CheckGround(start, start), "corner inside standing radius");
        Vector3 approach = new(1.745f, 0, 1.074f), velocity = new(6, 0, .78f);
        var wall = Wall(-2, 2, 0, 1.25f);
        var front = wall.Select(f => new Triangle(f.C, f.B, f.A)).ToArray();
        var ledge = Road(2, 5, 1.25f);
        var jump = new NavSurface([.. Road(-1, 2), .. front, .. ledge]);
        static NavFace Face(Triangle f) => new(f.A, f.B, f.C);
        var pressed = jump.JumpStep(approach, target, velocity, Face(front[1]));
        jump.CheckJumpStep(pressed, target, velocity, Face(front[1]));
        jump.CheckJumpStep(pressed, target, velocity, Face(ledge[1]));
        var risingLedge = new NavSurface([.. Road(-1, 2), .. front, .. Road(2, 5, 1.25f, 1.55f)]);
        var risingStep = risingLedge.JumpStep(approach, target, velocity, Face(front[1]));
        if (risingStep[2].Z <= risingStep[1].Z)
            throw new InvalidOperationException("A sloped landing was flattened.");
        risingLedge.CheckJumpStep(risingStep, target, velocity, Face(front[1]));
        Reject(() => jump.CheckJumpStep(pressed.SetItem(1, pressed[1] + Vector3.UnitZ),
            target, velocity, Face(front[1])), "jump step with invented apex");
        Reject(() => jump.JumpStep(approach, target, velocity with { Z = -1 }, Face(front[1])),
            "unpowered upward step");
        Reject(() => new NavSurface([.. Road(-1, 2), .. wall, .. ledge])
            .JumpStep(approach, target, velocity, Face(wall[1])), "backside jump step");
        Reject(() => new NavSurface([.. Road(-1, 2), .. ledge])
            .JumpStep(approach, target, velocity, Face(ledge[1])), "jump step onto isolated plate");
        Reject(() => new NavSurface([.. road, .. Wall(-1, 1, 1.69f)]).CheckGround(start, end), "low beam");
        Reject(() => new NavSurface([.. road, .. Wall(-1, 1, .02f, .08f)]).CheckGround(start, end), "ankle obstacle");
        Triangle[] doorway = [.. road, .. Wall(-2, -.25f), .. Wall(.25f, 2)];
        new NavSurface(doorway).CheckGround(start, end);
        Reject(() => new NavSurface(doorway, halfWidth: .26f).CheckGround(start, end), "too narrow doorway");
        var flight = new NavSurface(doorway);
        flight.CheckAir(start with { Z = 1 }, end with { Z = 1 }, 0);
        Reject(() => new NavSurface([.. road, .. Wall(-2, -.239f), .. Wall(.239f, 2)])
            .CheckAir(start with { Z = 1 }, end with { Z = 1 }, 0), "air through a narrow gate");
        // The same radial clearance must hold at a rotated corner and
        // between two clear endpoints. Air retains a flat full-radius base.
        Vector3 skewA = new(-1, 1, .44f), skewB = new(1, -1, .44f);
        Corner(.172f).CheckAir(skewA, skewB, 0);
        Reject(() => Corner(.168f).CheckAir(skewA, skewB, 0), "mid-chord diagonal corner hit");
        Reject(() => Corner(.172f).CheckAir(skewA, skewB, .01f), "air margin at diagonal corner");
        Corner(.168f, .05f).CheckGround(start, start);
        Reject(() => Corner(.168f, .05f).CheckAir(start with { Z = .04f }, start with { Z = .04f }, 0),
            "unsupported air sole on corner");
        Reject(() => flight.CheckAir(start with { Z = 1 }, end with { Z = 1 }, .02f), "unbounded chord");
        Reject(() => flight.CheckAir(start, end, -.1f), "negative bound");
        Reject(() => flight.Trace(start, new(float.NaN, 0)), "nonfinite coordinate");

        Reject(() => NavSurface.Read(new MemoryStream("SLM1"u8.ToArray())), "raw geometry");
        Reject(() => NavSurface.Read(new MemoryStream("SLM2"u8.ToArray())), "missing geometry");
        Reject(() => NavSurface.Read(new MemoryStream([.. "SLM2"u8, 255])), "corrupt compressed geometry");
        using var pack = new MemoryStream();
        pack.Write("SLM2"u8);
        using (var writer = new BinaryWriter(new BrotliStream(pack, CompressionLevel.Fastest, true)))
        {
            writer.Write(4);
            writer.Write(2);
            foreach (var p in new[] { road[0].A, road[0].B, road[0].C, road[1].B })
            {
                writer.Write(p.X);
                writer.Write(p.Y);
                writer.Write(p.Z);
            }
            writer.Write(0); writer.Write(1); writer.Write(2); writer.Write((byte)1);
            writer.Write(2); writer.Write(3); writer.Write(0); writer.Write((byte)0);
        }
        pack.Position = 0;
        var mesh = NavSurface.Read(pack);
        mesh.Anchor(end, 0);
        Reject(() => mesh.Anchor(start, 0), "collision-only SLM2 face");
    }
}
