using System.Numerics;
using Triangle = SoulLink.CoopSeat.NavSurface.Triangle;

namespace SoulLink.CoopSeat;

internal static class NavExteriorTests
{
    internal static void Run()
    {
        static Triangle Plane(float z, float grade = 0, bool support = true) =>
            new(new(-8, -4, z - 8 * grade), new(8, -4, z + 8 * grade), new(0, 8, z), support);

        static void Reject(Action test)
        {
            try { test(); }
            catch (Exception e) when (e is InvalidDataException or NavCollisionException or NotSupportedException)
            { return; }
            throw new InvalidDataException("埋藏面或净空不足的支撑通过了外表面复验。");
        }

        // Two parts of the same triangle change roles at a crease. Retain
        // an independently open lower level and a bridge above both sheets.
        Triangle[] scene = [Plane(0), Plane(0, .25f), Plane(-4), Plane(4)];
        foreach (var order in new[] { scene, scene.Reverse().ToArray() })
        {
            var map = new NavSurface(order);
            Vector3 a = new(-2, 0, 0), b = new(2, 0, .5f);
            if (!map.Trace(a, new(2, 0)).SequenceEqual([a, Vector3.Zero, b]) ||
                !map.Trace(b, new(-2, 0)).SequenceEqual([b, Vector3.Zero, a]))
                throw new InvalidDataException("相交地面没有在真实交线处接续。");
            foreach (float z in new[] { -4f, 4f })
                map.CheckGround(a with { Z = z }, b with { Z = z });
            Reject(() => map.Anchor(b with { Z = 0 }, 0));
            Reject(() => map.Anchor(a with { Z = -.5f }, 0));
        }

        // Burial is a property of the planes, independent of the saved foot
        // rounding allowance. A narrow query must still see the cover above.
        var covered = new NavSurface([Plane(0), Plane(.0001f)]);
        Reject(() => covered.Anchor(default, 0));
        if (covered.Anchor(default, .001f).Z != .0001f)
            throw new InvalidDataException("地面下的近重合支撑造成了假歧义。");
        var blocked = new NavSurface([Plane(0), Plane(.0001f, support: false)]);
        Reject(() => blocked.Anchor(default, .001f));
        Reject(() => blocked.CheckGround(new(-1, 0, 0), new(1, 0, 0)));

        // A narrow cover between legal endpoints hides only the middle of
        // the long triangle. Its two exposed pieces must remain disconnected.
        var strip = new Triangle(new(.120f, -1, .0001f), new(.124f, -1, .0001f),
            new(.122f, 1, .0001f), false);
        var partial = new NavSurface([Plane(0), strip]);
        Vector3 left = new(-1, 0, 0), right = new(1, 0, 0);
        partial.CheckGround(left, default);
        partial.CheckGround(new(.25f, 0, 0), right);
        Reject(() => partial.CheckGround(left, right));
        Reject(() => partial.CheckGround(right, left));
        Reject(() => partial.Anchor(new(.122f, 0, 0), .01f));

        // A sloped collision-only cap gives a partial span of usable clearance.
        // Changing the height must change that span without erasing the cap.
        Triangle[] cap = [Plane(0), Plane(1.75f, .25f, support: false)];
        var small = new NavSurface(cap, height: 1.5f);
        small.CheckGround(default, new(2, 0, 0));
        Reject(() => small.CheckGround(new(-2, 0, 0), new(2, 0, 0)));
        Reject(() => small.CheckAir(new(0, 0, 1), new(2, 0, 1), 0));
        var tall = new NavSurface(cap, height: 2);
        Reject(() => tall.Anchor(default, 0));
        tall.CheckGround(new(1.5f, 0, 0), new(2, 0, 0));
    }
}
