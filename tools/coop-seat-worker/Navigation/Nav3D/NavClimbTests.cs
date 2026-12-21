using System.Numerics;
using Triangle = SoulLink.CoopSeat.NavSurface.Triangle;

namespace SoulLink.CoopSeat;

internal static class NavClimbTests
{
    internal static void Run()
    {
        static NavSurface Scene(float top = 4, bool gap = false, bool cap = false,
            bool wall = true, bool occlude = false, bool platform = true, bool thin = false,
            bool seam = false, bool ledgeGap = false, float lean = 0, bool blockedExit = false)
        {
            List<Triangle> faces = [];
            void Sheet(Vector3 a, Vector3 b, Vector3 c, Vector3 d, bool support)
            {
                faces.Add(new(a, b, c, support));
                faces.Add(new(a, c, d, support));
            }
            void Floor(float x, float end, float z, bool up = true) =>
                Sheet(new(x, -2, z), new(end, -2, z), new(end, 2, z), new(x, 2, z), up);
            void Wall(float x, float z, float end) =>
                Sheet(new(x, -2, z), new(x, -2, end), new(x, 2, end), new(x, 2, z), false);
            Floor(-2, 2, 0);
            if (wall)
            {
                if (gap) { Wall(2, 0, 2.2f); Wall(2, 2.201f, top); }
                else Sheet(new(2, -2, 0), new(2 + lean, -2, top),
                    new(2 + lean, 2, top), new(2, 2, 0), false);
            }
            if (thin)
                Sheet(new(2, -.03f, top), new(6, -.03f, top), new(6, .03f, top), new(2, .03f, top), true);
            else if (seam) { Floor(2, 2.1f, top); Floor(2.1f, 6, top); }
            else if (platform) Floor(ledgeGap ? 2.001f : 2 + lean, 6, top);
            if (cap) Floor(1.7f, 2.1f, top + 1.2f, false);
            if (occlude) Wall(1.995f, 2.2f, 2.3f);
            if (blockedExit) Wall(3, top, top + 2);
            return new([.. faces]);
        }
        static void Reject(Action f)
        {
            try { f(); }
            catch (Exception ex) when (ex is NavCollisionException or InvalidDataException or NotSupportedException) { return; }
            throw new Exception("非法攀爬获准。");
        }
        Vector2 target = new(4, 0);
        var map = Scene();
        var path = NavClimb.Build(map, 1, default, target).ToArray();
        NavClimb.Check(map, 1, default, target, path);
        if (!path.Select(l => l.Motion).SequenceEqual(
            [NavMotion.Ground, NavMotion.Climb, NavMotion.Vault, NavMotion.Ground]) ||
            path[^1].Points[^1] != new Vector3(target, 4)) throw new Exception("攀爬事件错误。");
        foreach (var bad in new[] { Scene(gap: true), Scene(cap: true), Scene(wall: false),
            Scene(occlude: true), Scene(platform: false), Scene(top: 35), Scene(thin: true),
            Scene(ledgeGap: true), Scene(lean: -.3f) })
        {
            Reject(() => NavClimb.Build(bad, 1, default, target));
            Reject(() => NavClimb.Check(bad, 1, default, target, path));
        }
        void Corrupt(int i, NavLeg replacement)
        {
            NavLeg[] changed = [.. path];
            changed[i] = replacement;
            Reject(() => NavClimb.Check(map, 1, default, target, changed));
        }
        var climb = path[1];
        Corrupt(1, climb with { DurationMs = 1 });
        Corrupt(1, climb with { Climb = climb.Climb! with { StaminaCost = 0 } });
        Corrupt(1, climb with { Climb = climb.Climb! with { Hands = climb.Climb.Hands.SetItem(1, default) } });
        Corrupt(1, climb with { Points = climb.Points.SetItem(1, climb.Points[1] + Vector3.UnitZ * .1f) });
        Corrupt(2, path[2] with { Points = [path[2].Points[0], path[2].Points[^1]] });
        Reject(() => NavClimb.Check(map, 1, default, target, path[..2]));
        Reject(() => NavClimb.Check(map, 1, default, target, path[..3]));
        var flightEnd = new Vector3(1.745f, 0, 1);
        var hit = climb.Climb!.Walls[0];
        var caught = NavClimb.BuildAttached(map, 3, flightEnd, target, hit, 80);
        NavClimb.CheckAttached(map, 3, flightEnd, target, hit, 80, caught);
        if (caught[0].Motion != NavMotion.Climb || caught[0].Points[0] != flightEnd)
            throw new Exception("空中抓墙未继承触墙位置。");
        Reject(() => NavClimb.CheckAttached(map, 3, flightEnd, target, hit, 1, caught));
        Reject(() => NavClimb.BuildAttached(map, 3, flightEnd, target, default, 80));
        Reject(() => NavClimb.BuildAttached(map, 3, flightEnd - Vector3.UnitX, target, hit, 80));
        Reject(() => NavClimb.Check(map, 3, flightEnd, target, caught));
        // A blocked exit must not cause a second, unreachable wall to
        // replace the original contact or silently truncate the route.
        var blocked = Scene(blockedExit: true);
        Reject(() => NavClimb.CheckAttached(blocked, 3, flightEnd, target, hit, 80, caught));
        try
        {
            NavClimb.Build(blocked, 1, default, target);
            throw new Exception("忽略了攀爬后出口处的墙。");
        }
        catch (NavCollisionException e) when (e.Hit.Face.A.X == 2 && e.Hit.FootAtContact.X < 2) { }
        var ledge = Scene(top: 1);
        NavClimb.Check(ledge, 1, default, target, NavClimb.Build(ledge, 1, default, target));
        var split = Scene(seam: true);
        NavClimb.Check(split, 1, default, target, NavClimb.Build(split, 1, default, target));
        var slope = Scene(lean: .4f);
        var rising = NavClimb.Build(slope, 1, default, target);
        NavClimb.Check(slope, 1, default, target, rising);
        if (rising[1].Points[^1].X <= rising[1].Points[0].X)
            throw new Exception("斜墙攀爬没有沿接触面移动。");
        var hold = NavClimb.Build(map, 2, default, default);
        NavClimb.Check(map, 2, default, default, hold);
        Reject(() => NavClimb.Build(map, 2, Vector3.UnitZ, default));

        // A climb approach can leave genuine support before finding a wall.
        // Falling must retain its own clock and initial contact.
        var drop = new NavSurface([
            new(new(-2, -2, 4), new(1, -2, 4), new(1, 2, 4)),
            new(new(-2, -2, 4), new(1, 2, 4), new(-2, 2, 4)),
            new(new(-2, -2, 0), new(10, -2, 0), new(10, 2, 0)),
            new(new(-2, -2, 0), new(10, 2, 0), new(-2, 2, 0))
        ]);
        Vector3 origin = new(0, 0, 4);
        Vector2 lower = new(8, 0);
        var down = NavClimb.Build(drop, 4, origin, lower).ToArray();
        NavClimb.Check(drop, 4, origin, lower, down);
        int fall = Array.FindIndex(down, l => l.Motion == NavMotion.Fall);
        if (fall < 0 || down.Any(l => l.Climb != null)) throw new Exception("离台错误地生成攀爬。");
        down[fall] = down[fall] with { Air = null };
        Reject(() => NavClimb.Check(drop, 4, origin, lower, down));
        Composite(Reject);
        SlopingLedge(Reject);
        VaultAndDrop(Reject);
    }

    private static void SlopingLedge(Action<Action> reject)
    {
        // In local coordinates the edge is z = y/2. At the closest
        // approach a round sole of radius .24 needs exactly .12 m. Yaw
        // must not change that clearance or permit a real intersection.
        foreach (float yaw in new[] { 0f, MathF.PI / 4, 1.1f })
        {
            var rot = Matrix4x4.CreateRotationZ(yaw);
            Vector3 P(float x, float y, float z) => Vector3.Transform(new(x,y,z), rot);
            var rim = new NavSurface([new(P(0,-2,-1), P(0,2,1), P(0,2,-2), false)]);
            void Cross(float z) => rim.GripSweep(P(-.4f,0,z), P(.4f,0,z), false);
            Cross(.13f);
            reject(() => Cross(.11f));
        }
        static NavSurface Scene(bool roof = false, float gap = 0)
        {
            var mesh = new List<Triangle>();
            void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, bool floor)
            {
                mesh.Add(new(a, b, c, floor));
                mesh.Add(new(a, c, d, floor));
            }
            Quad(new(-1,-2,0), new(2,-2,0), new(2,2,0), new(-1,2,0), true);
            Quad(new(2,-2,0), new(2,-2,3), new(2,2,5), new(2,2,0), false);
            Quad(new(2,-2,3), new(2.1f,-2,3), new(2.1f,2,5), new(2,2,5), true);
            Quad(new(2.1f+gap,-2,3), new(6,-2,3), new(6,2,5), new(2.1f+gap,2,5), true);
            if (roof) Quad(new(1,-2,5.8f), new(3,-2,5.8f), new(3,2,5.8f), new(1,2,5.8f), false);
            return new([..mesh]);
        }
        var map = Scene();
        Vector2 target = new(4, 0);
        var legs = NavClimb.Build(map, 1, default, target).ToArray();
        NavClimb.Check(map, 1, default, target, legs);
        var vault = legs.Single(l => l.Motion == NavMotion.Vault);
        if (vault.Points[1].Z <= 4 + .5f * map.GripRadius || vault.Points[^1].Z != 4)
            throw new Exception("横坡顶沿未按足底半径计算翻越净空。");
        foreach (var bad in new[] { Scene(roof: true), Scene(gap: .0001f) })
        {
            reject(() => NavClimb.Build(bad, 1, default, target));
            reject(() => NavClimb.Check(bad, 1, default, target, legs));
        }
    }

    private static void VaultAndDrop(Action<Action> reject)
    {
        var mesh = new List<Triangle>();
        void Sheet(float a, float z, float b, float top, bool ground)
        {
            mesh.Add(new(new(a,-2,z), new(b,-2,top), new(b,2,top), ground));
            mesh.Add(new(new(a,-2,z), new(b,2,top), new(a,2,z), ground));
        }
        Sheet(-2, 0, 2, 0, true);
        Sheet(2, 0, 2, 4, false);
        Sheet(2, 4, 2.6f, 4, true);
        Sheet(2.6f, 3, 10.6f, 7, true);
        var map = new NavSurface([..mesh]);
        Vector2 target = new(8, 0);
        var legs = NavClimb.Build(map, 4, default, target).ToArray();
        NavClimb.Check(map, 4, default, target, legs);
        int index = Array.FindIndex(legs, l => l.Motion == NavMotion.Fall);
        if (index <= 0 || legs[index].Air is not { Trigger: "vault:edge", Space: NavSpaceEffect.None } fall ||
            fall.RemainingGlideSeconds >= NavAirProfile.Diagnostic.GlideSeconds ||
            !legs.Take(index).Any(l => l.Motion == NavMotion.Vault))
            throw new Exception("翻越后离台缺少攀爬消耗、着陆或重力接续。");
        legs[index] = legs[index] with { Air = fall with { RemainingGlideSeconds = NavAirProfile.Diagnostic.GlideSeconds } };
        reject(() => NavClimb.Check(map, 4, default, target, legs));
    }

    private static void Composite(Action<Action> reject)
    {
        static (NavSurface Map, NavFace Entry) Scene(bool gap = false, bool railGap = false,
            bool cap = false, float projection = 0, float inset = .14f, float offset = .36f, bool post = false)
        {
            List<Triangle> mesh = [];
            void Plane(float x, float z, float x2, float z2, bool support)
            {
                Vector3 a = new(x, -2, z), b = new(x2, -2, z2), c = new(x2, 2, z2), d = new(x, 2, z);
                mesh.Add(new(a, b, c, support));
                mesh.Add(new(a, c, d, support));
            }
            Plane(0, 1.5f, inset + .08f, 1.5f, true);
            var edge = mesh[1];
            Plane(-2, 0, 0, 0, true);
            Plane(0, 0, 0, 1.5f, false);
            float lip = inset - projection, front = lip + offset, back = front + .15f;
            Plane(inset, gap ? 1.501f : 1.4f, inset, 4.32f, false);
            Plane(inset, 4.32f, lip, 4.59f, false);
            Plane(lip, 4.59f, lip, 5, false);
            Plane(lip, 5, 5, 5, true);
            Plane(front, 4.98f, front, 5.78f, false);
            Plane(front, 5.78f, railGap ? back - .01f : back, 5.78f, true);
            Plane(back, 5.78f, back, 4.98f, false);
            if (post) Plane(back + .04f, 5.8f, back + .04f, 6.1f, false);
            if (cap) Plane(-1, 4.4f, .12f, 4.4f, false);
            return (new([.. mesh]), new(edge.A, edge.B, edge.C));
        }
        Vector3 foot = new(-.255f, 0, 1);
        Vector2 target = new(3, 0);
        var (map, wall) = Scene();
        var run = NavClimb.Build(map, 1, -Vector3.UnitX, target);
        NavClimb.Check(map, 1, -Vector3.UnitX, target, run);
        if (run[0].Motion != NavMotion.Ground || run[1].Climb?.Kind != NavGripKind.Alternating)
            throw new Exception("地面接近组合墙缺少攀附接续。");
        var path = NavClimb.BuildAttached(map, 1, foot, target, wall, 100).ToArray();
        void Check(NavSurface surface) => NavClimb.CheckAttached(surface, 1, foot, target, wall, 100, path);
        Check(map);
        if (path[0].Climb?.Kind != NavGripKind.Alternating ||
            path[2].Climb?.Kind != NavGripKind.Parapet || path[^1].Points[^1].Z != 5)
            throw new Exception("组合墙和上沿栏杆的抓点或落点错误。");
        foreach (var (bad, _) in new[] { Scene(gap: true), Scene(railGap: true), Scene(cap: true) })
        {
            reject(() => NavClimb.BuildAttached(bad, 1, foot, target, wall, 100));
            reject(() => Check(bad));
        }
        var contact = path[0].Climb!;
        path[0] = path[0] with { Climb = contact with { Hands = contact.Hands.SetItem(0, contact.Lip) } };
        reject(() => Check(map));
        var (cornice, _) = Scene(projection: .19f);
        path = NavClimb.BuildAttached(cornice, 1, foot, target, wall, 100).ToArray();
        Check(cornice);
        if (path[0].Points[^1].X >= foot.X) throw new Exception("未按檐口保持身体净空。");
        var points = path[0].Points;
        path[0] = path[0] with { Points = points.SetItem(1, points[1] - .025f * Vector3.UnitX) };
        reject(() => Check(cornice));

        // The hand must reach the FIRST hold before arm flexion is allowed
        // to move the body. The same base contact cannot grant extra reach.
        var inset = map.GripReach + foot.X;
        var (within, nearEdge) = Scene(inset: inset - .001f);
        var (beyond, farEdge) = Scene(inset: inset + .001f);
        var nearPath = NavClimb.BuildAttached(within, 2, foot, target, nearEdge, 100);
        NavClimb.CheckAttached(within, 2, foot, target, nearEdge, 100, nearPath);
        reject(() => NavClimb.BuildAttached(beyond, 2, foot, target, farEdge, 100));
        reject(() => NavClimb.CheckAttached(beyond, 2, foot, target, farEdge, 100, nearPath));

        // There is no stance in front of a rail that is flush with the
        // ledge. Keep the old hand planted until the next one takes over.
        var (flush, panel) = Scene(inset: .10f, offset: .18f);
        var hanging = NavClimb.BuildAttached(flush, 2, foot, target, panel, 100).ToArray();
        NavClimb.CheckAttached(flush, 2, foot, target, panel, 100, hanging);
        if (hanging[1].Climb is not { Kind: NavGripKind.RailTransfer } transfer ||
            hanging[0].Motion != NavMotion.Climb || hanging[2].Climb?.Kind != NavGripKind.Parapet)
            throw new InvalidDataException("窄檐与栏杆之间错误地加入了站姿。");
        foreach (var (bad, hit) in new[] { Scene(inset: .10f, offset: .18f, railGap: true),
            Scene(inset: .10f, offset: .18f, post: true), Scene(inset: .10f, offset: .18f, cap: true) })
        {
            reject(() => NavClimb.BuildAttached(bad, 2, foot, target, hit, 100));
            reject(() => NavClimb.CheckAttached(bad, 2, foot, target, hit, 100, hanging));
        }
        hanging[1] = hanging[1] with { Climb = transfer with { Hands = transfer.Hands.SetItem(0, default) } };
        reject(() => NavClimb.CheckAttached(flush, 2, foot, target, panel, 100, hanging));

        // Hold W through a diagonal entry. The crossing itself follows the
        // front face normal. Only the grounded exit may turn to the target.
        var oblique = new Vector2(3, .45f);
        var diagonal = NavClimb.BuildAttached(flush, 2, foot, oblique, panel, 100).ToArray();
        NavClimb.CheckAttached(flush, 2, foot, oblique, panel, 100, diagonal);
        var vault = diagonal[2].Points;
        if (diagonal[1].Climb?.Kind != NavGripKind.RailTransfer || vault.Length != 5 ||
            vault[2].Y <= 0 || vault[2].Y != vault[3].Y || vault[2].Y != vault[4].Y ||
            diagonal[^1].Points[^1] != new Vector3(oblique, 5))
            throw new InvalidDataException("斜向贴墙后没有沿同一栏杆法线翻越并接续原目标。");
        diagonal[2] = diagonal[2] with { Points = vault.SetItem(3, vault[3] + .015f * Vector3.UnitY) };
        reject(() => NavClimb.CheckAttached(flush, 2, foot, oblique, panel, 100, diagonal));
    }
}
