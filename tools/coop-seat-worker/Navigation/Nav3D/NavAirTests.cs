using System.Numerics;
using Triangle = SoulLink.CoopSeat.NavSurface.Triangle;

namespace SoulLink.CoopSeat;

internal static class NavAirTests
{
    internal static void Run()
    {
        static SeatWaypoint Node(int id, string mode, double x, string action = "", SeatCommand[]? script = null) =>
            new(id, new(x, 0), "path", mode, action, "", 0, script ?? []);
        static NavSurface Scene(float level, bool ceiling = false, bool wall = false, bool landing = true,
            float height = 1.7f, bool reverse = false, bool side = false)
        {
            List<Triangle> faces = [];
            void Floor(float start, float end, float z, bool support = true)
            {
                Vector3 a = new(start, -2, z), b = new(end, -2, z), c = new(end, 2, z), d = new(start, 2, z);
                faces.Add(new(a, b, c, support));
                faces.Add(new(a, c, d, support));
            }
            Floor(-4, 2, 0);
            if (landing) Floor(2, 400, level);
            if (ceiling) Floor(1.9f, 1.91f, 2.7f, false);
            if (wall)
            {
                Vector3 a = new(2, -2, 0), b = new(2, -2, level), c = new(2, 2, level), d = new(2, 2, 0);
                if (side) faces.Add(new(new(2, 0, 0), new(2, 0, level), new(3, 0, level), false));
                else
                {
                    faces.Add(reverse ? new(a, c, b, false) : new(a, b, c, false));
                    faces.Add(reverse ? new(a, d, c, false) : new(a, c, d, false));
                }
            }
            return new([.. faces], height: height);
        }
        static void Reject(Action f)
        {
            try { f(); }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or NavCollisionException) { return; }
            throw new Exception("非法空中轨迹通过验证。");
        }
        static NavLeg[] Inspect(NavSurface map, SeatWaypoint[] nodes)
        {
            var legs = NavAir.Build(map, nodes, Vector3.Zero).ToArray();
            NavAir.Check(map, nodes, Vector3.Zero, legs);
            if (!legs.Any(l => l.Uncertainty != null)) throw new Exception("未校准的空中参数被视为已验证。");
            return legs;
        }
        var flat = Scene(0);
        SeatWaypoint[] jump = [Node(1, "jump", 6)];
        var straight = Inspect(flat, jump);
        LandingWall(Reject);
        VaultAndPlunge(Reject);
        // A blocked approach keeps the pulse clock. Even with less than
        // one skin of free space the jump must have a positive flight time
        // before attaching to the original wall.
        var closeWall = new NavSurface([
            new(new(-1,-2,0), new(.5f,-2,0), new(.5f,2,0)),
            new(new(-1,-2,0), new(.5f,2,0), new(-1,2,0)),
            new(new(.5f,-2,0), new(.5f,-2,4), new(.5f,2,4), false),
            new(new(.5f,-2,0), new(.5f,2,4), new(.5f,2,0), false),
            new(new(.5f,-2,4), new(10,-2,4), new(10,2,4)),
            new(new(.5f,-2,4), new(10,2,4), new(.5f,2,4))]);
        SeatWaypoint[] toward = [Node(1, "jump", 8)];
        var climb = Node(2, "climb", 11);
        var blocked = NavAir.Build(closeWall, toward, Vector3.Zero, climb).ToArray();
        NavAir.Check(closeWall, toward, Vector3.Zero, blocked, climb);
        if (blocked[1].Air is not { Trigger: "runup-contact", Wall: { } stop } wait ||
            blocked[3].Air is not { Exit: NavContact.Climb, Seconds: > 0 } catchWall ||
            stop != catchWall.Wall || blocked.Count(l => l.Command.HasValue) != 1 ||
            Math.Abs(wait.Seconds + blocked[1].Points[0].X / NavAirProfile.Diagnostic.HorizontalSpeed - .1) > .00001)
            throw new Exception("助跑受阻后没有保留原时钟、短跳和同墙攀附。");
        Reject(() => NavAir.Check(closeWall, toward, Vector3.Zero, [blocked[0], ..blocked[2..]], climb));
        Reject(() => NavAir.Check(flat, toward, Vector3.Zero, blocked, climb));
        if (straight.Any(l => l.Motion == NavMotion.Glide) || straight[^1].Points[^1] != new Vector3(6, 0, 0))
            throw new Exception("普通跳跃被误判成滑翔。");
        Reject(() => Inspect(Scene(0, ceiling: true), jump));
        Inspect(Scene(0, ceiling: true, height: 1.5f), jump);
        Reject(() => Inspect(Scene(0, ceiling: true, height: 1.95f), jump));
        Triangle[] corner = [
            new(new(-1, -4, 0), new(6, -4, 0), new(6, 4, 0)),
            new(new(-1, -4, 0), new(6, 4, 0), new(-1, 4, 0)),
            new(new(.75f, .65f, 0), new(1.6f, -.2f, 0), new(1.6f, -.2f, 1.5f), false),
            new(new(.75f, .65f, 0), new(1.6f, -.2f, 1.5f), new(.75f, .65f, 1.5f), false)];
        var deflect = new NavSurface(corner);
        SeatWaypoint[] glancing = [Node(1, "jump", 5)];
        var slip = Inspect(deflect, glancing);
        int cut = Array.FindIndex(slip, l => l.Air?.Trigger == "slope-contact");
        if (cut < 1 || slip[cut].Air is not { SideContact: { } witness, Wall: { } wallHit } impact ||
            impact.EntryVelocity.Z != impact.ExitVelocity.Z || impact.EntryVelocity.Z <= 0 ||
            impact.ExitVelocity.LengthSquared() >= impact.EntryVelocity.LengthSquared() ||
            slip[cut + 1].Air?.Trigger != "slope-slide" || slip.Count(l => l.Command != null) != 1 ||
            slip[^1].Points[^1] != new Vector3(5, 0, 0))
            throw new Exception("上升中斜擦接触没有可复核的余速和落脚。");
        var forged = slip[cut] with { Air = impact with { ExitVelocity = impact.ExitVelocity + Vector3.UnitZ } };
        Reject(() => NavAir.Check(deflect, glancing, Vector3.Zero, [.. slip[..cut], forged, .. slip[(cut + 1)..]]));
        if (deflect.SlideVelocity(wallHit, witness, slip[cut].Points[0], new(6, 0, 0), out _) ||
            deflect.SlideVelocity(wallHit, witness, slip[cut].Points[0], new(-6, 0, 3), out _))
            throw new Exception("没有上升速度或没有入射速度时仍允许借碰撞滑移。");
        var lowRoof = new NavSurface([.. corner,
            new(new(1.2f, -.4f, 2.7f), new(1.9f, -.4f, 2.7f), new(1.55f, -.8f, 2.7f), false)]);
        Reject(() => Inspect(lowRoof, glancing));
        Reject(() => NavAir.Check(lowRoof, glancing, Vector3.Zero, slip));
        // A ramp recedes by one metre per two metres of rise. No
        // horizontal impulse can buy the missing vertical headroom.
        NavFace slopeHit = new(new(.04f, -2, -.4f), new(.04f, 2, -.4f), new(.44f, 0, .4f));
        Vector3 skin = new(-.015f, 0, -.01f);
        if (!deflect.SlideVelocity(slopeHit, default, skin, new(6, 0, 5), out var slowed) ||
            slowed.X <= 0 || slowed.X >= 2.5f || slowed.Y != 0 || slowed.Z != 5 ||
            deflect.SlideVelocity(slopeHit, default, skin, new(6, 0, 3), out _))
            throw new Exception("斜坡余速没有受自然跳跃高度约束。");
        Triangle[] edge = [new(new(.501f, .23f, .8f), new(.501f, .23f, 3), new(.501f, .6f, 2), false)];
        var low = new Vector3(0, 0, 1);
        var high = new Vector3(1, 0, 1);
        new NavSurface(edge, halfWidth: .18f).CheckArc(low, high, 1, 0);
        foreach (float width in new[] { .24f, .3f })
            Reject(() => new NavSurface(edge, halfWidth: width).CheckArc(low, high, 1, 0));
        var ramp = new NavSurface([
            new(new(0, -2, 0), new(4, -2, 2), new(4, 2, 2)),
            new(new(0, -2, 0), new(4, 2, 2), new(0, 2, 0))]);
        // x=8t-4t² during braking, z=2-t. Ground rises as z=x/2.
        if (ramp.AirTouch(new(0, 0, 2), new(4, 0), 1, -1, 0, -1) is not { } t ||
            Math.Abs(t - .5) > 1e-8 || Math.Abs(NavSurface.AirTime(.75, -1) - .5) > 1e-8)
            throw new Exception("减速滑翔漏过斜面首次接触。");
        // Large Y has a coarser float grid. A uniform half-cell pad at
        // touchdown would reject this exact landing on a steep plane.
        Vector3 heel = new(1000, 9000, 100);
        Triangle[] incline = [
            new(heel + new Vector3(-2, -2, -1.5f), heel + new Vector3(2, -2, -1.5f), heel + new Vector3(2, 2, 1.5f)),
            new(heel + new Vector3(-2, -2, -1.5f), heel + new Vector3(2, 2, 1.5f), heel + new Vector3(-2, 2, 1.5f))];
        void Touch(NavSurface m) => m.CheckArc(heel + Vector3.UnitZ, heel, Math.Sqrt(.1), 20);
        Touch(new(incline));
        Reject(() => Touch(new([.. incline, new(heel + new Vector3(-.02f, 0, .05f),
            heel + new Vector3(.02f, 0, .05f), heel + new Vector3(0, .01f, .05f), false)])));
        Reject(() => Inspect(Scene(0, landing: false), jump));
        Reject(() => NavAir.Build(flat, jump, Vector3.UnitZ));
        int arc = Array.FindIndex(straight, l => l.Motion == NavMotion.Jump);
        var bad = straight[arc] with { Points = straight[arc].Points.SetItem(1, straight[arc].Points[1] + Vector3.UnitZ) };
        Reject(() => NavAir.Check(flat, jump, Vector3.Zero, [.. straight[..arc], bad, .. straight[(arc + 1)..]]));
        var wall = Scene(4, wall: true);
        var caught = Inspect(wall, jump);
        if (!caught.Any(l => l.Air?.Exit == NavContact.Climb) || !caught.Any(l => l.Motion == NavMotion.Vault))
            throw new Exception("首碰墙面未进入攀爬。");
        Reject(() => Inspect(Scene(4), jump));
        var lip = Scene(1.25f, wall: true);
        var transfer = Inspect(lip, jump);
        int plant = Array.FindIndex(transfer, l => l.Air?.Trigger == "jump-step");
        if (plant < 1 || transfer[plant].Motion != NavMotion.Step || transfer[plant].Air?.Wall == null ||
            transfer[plant].Points[0].Z >= 1.25 || transfer[plant].Points[^1].Z != 1.25 ||
            transfer.Count(l => l.Command?.Key == "SPACE") != 1 ||
            transfer.Any(l => l.Motion is NavMotion.Climb or NavMotion.Vault))
            throw new Exception("跳跃触及低沿后没有按实际踏步接地。");
        var spoof = transfer[plant] with { Points = transfer[plant].Points.SetItem(1, Vector3.Zero) };
        Reject(() => NavAir.Check(lip, jump, Vector3.Zero, [.. transfer[..plant], spoof, .. transfer[(plant + 1)..]]));
        Reject(() => NavAir.Check(Scene(1.25f, wall: true, landing: false), jump, Vector3.Zero, transfer));
        Reject(() => NavAir.Check(Scene(2, wall: true), jump, Vector3.Zero, transfer));
        Reject(() => NavAir.Check(Scene(1.25f, ceiling: true, wall: true), jump, Vector3.Zero, transfer));
        Reject(() => Inspect(Scene(1.25f, wall: true, reverse: true), jump));
        Reject(() => Inspect(Scene(1.25f, wall: true, side: true), jump));
        Reject(() => lip.JumpStep(transfer[plant].Points[0], new(6, 0), new(6, 0, -1),
            transfer[plant].Air!.Wall!.Value));

        var deep = Scene(-48);
        var flyingJump = Inspect(Scene(-2), [Node(1, "jump", 18)]);
        if (!flyingJump.Any(l => l.Air is { Space: NavSpaceEffect.OpenWings, Trigger: "jump-pulse" }))
            throw new Exception("离地后的 jump 输入未按空中条件开翼。");
        var slope = Scene(-.6f);
        SeatWaypoint[] approach = [Node(1, "jump", 6.2)];
        var follow = Node(2, "dash", 10);
        var settle = NavAir.Build(slope, approach, Vector3.Zero, follow);
        NavAir.Check(slope, approach, Vector3.Zero, settle, follow);
        if (settle[^1].Air is not { Trigger: "jump-arrival", Exit: NavContact.Ground, Seconds: > 0 and <= .23 } ||
            settle[^1].Points[^1].Z != -.6f) throw new Exception("到达复核期间未按惯性继续下沉。");
        Reject(() => NavAir.Build(Scene(-3), approach, Vector3.Zero, follow));
        Reject(() => NavAir.Build(slope, approach, Vector3.Zero));
        // Upward-facing collision-only faces prove map coverage, deny a
        // close deployment and never provide a landing.
        var ridge = new NavSurface([new(new(-2, -2, 0), new(2, -2, 0), new(0, 2, 0), false)]);
        ridge.CheckAirCoverage(low, low + Vector3.UnitX * .5f, .2, 0);
        if (ridge.CanOpenAt(low, 1.2f) || ridge.AirTouch(low, Vector2.Zero, 2, -1, 0) != null)
            throw new Exception("空中净空和可落脚外表面混淆。");
        var airborne = new NavAirEntry(new(3.2f, 0, -.4f), new(6, 0, -4), .2, 10);
        SeatWaypoint[] viaEdge = [Node(1, "fly", 12, "stop_flying")];
        var via = NavAir.Build(deep, viaEdge, airborne);
        NavAir.Check(deep, viaEdge, airborne, via);
        if (via[0].Air?.Space != NavSpaceEffect.OpenWings) throw new Exception("脚本边缘入口重复起跳。");
        Reject(() => NavAir.Build(deep, viaEdge, airborne with { Foot = new(5, 0, -.4f) }));
        var delayed = Inspect(Scene(-75), [viaEdge[0] with { LandingDelay = 2000 }]);
        if (delayed.Count(l => l.Air?.Space == NavSpaceEffect.OpenWings) != 2 ||
            !delayed.Any(l => l.Air?.Space == NavSpaceEffect.CloseWings))
            throw new Exception("高处延时降落缺少收翼和重新开翼。");
        var instructions = new SeatCommand[] { new("wait", A: 400), new("keypress", "SPACE"),
            new("wait", A: 1200), new("keypress", "SPACE") };
        SeatWaypoint[] flight = [Node(1, "fly", 12, "combat_script", instructions), Node(2, "fly", 24, "stop_flying")];
        var route = Inspect(deep, flight);
        var contact = new Vector2(23.5f, 0);
        var early = NavAir.Build(deep, flight, Vector3.Zero, finalContact: contact);
        NavAir.Check(deep, flight, Vector3.Zero, early, finalContact: contact);
        if (early[^1].Points[^1].X != contact.X ||
            !route.Where(l => l.NodeId == 1).SelectMany(l => l.Points)
                .SequenceEqual(early.Where(l => l.NodeId == 1).SelectMany(l => l.Points)) ||
            !route.Select(l => l.Command).Where(c => c != null)
                .SequenceEqual(early.Select(l => l.Command).Where(c => c != null)))
            throw new Exception("末节点到达区间改动前序滑翔或动作。");
        Reject(() => NavAir.Check(deep, flight, Vector3.Zero, early));
        var first = new Vector2(11.4f, 0);
        var both = NavAir.Build(deep, flight, Vector3.Zero, finalContact: contact, firstContact: first);
        NavAir.Check(deep, flight, Vector3.Zero, both, finalContact: contact, firstContact: first);
        if (both.Last(l => l.NodeId == 1).Points[^1].X != first.X ||
            !both.Select(l => l.Command).SequenceEqual(route.Select(l => l.Command)))
            throw new Exception("连续滑翔的首节点到达范围改变原输入。");
        Reject(() => NavAir.Check(deep, flight, Vector3.Zero, both, finalContact: contact));
        Reject(() => NavAir.Build(deep, flight, Vector3.Zero, firstContact: new(10, 0)));
        Reject(() => NavAir.Build(flat, jump, Vector3.Zero, firstContact: new(5, 0)));
        if (!route.Where(l => l.Air?.Space is NavSpaceEffect.OpenWings or NavSpaceEffect.CloseWings)
            .Select(l => l.Air!.Space).SequenceEqual([NavSpaceEffect.OpenWings, NavSpaceEffect.CloseWings,
                NavSpaceEffect.OpenWings]) || !route.Any(l => l.Motion == NavMotion.Fall && l.Points[0].Z > l.Points[^1].Z) ||
            !route.Any(l => l.Motion == NavMotion.Glide && l.NodeId == 2) ||
            route[^1].Motion != NavMotion.Plunge || route[^1].Points[^1] != new Vector3(24, 0, -48))
            throw new Exception("跨节点开收翼或下落攻击未按脚本执行。");
        Reject(() => NavAir.Check(deep, [flight[0] with { Commands = instructions[..3] }, flight[1]], Vector3.Zero, route));
        Reject(() => NavAir.Check(deep, flight, Vector3.Zero, route.Where(l => l.Air?.Space != NavSpaceEffect.OpenWings).ToArray()));
        Reject(() => Inspect(deep, [Node(1, "fly", 12)]));
        try
        {
            Inspect(Scene(-100), [Node(1, "fly", 12), Node(2, "fly", 300, "stop_flying")]);
            throw new Exception("超出滑翔资源上限。");
        }
        catch (NotSupportedException e) when (e.Data["NavAirNodeId"] is 2) { }
        var shortFlight = Node(1, "fly", 5.5, "stop_flying") with { LandingDelay = 2000 };
        var after = Node(2, "walk", 7);
        var close = NavAir.Build(flat, [shortFlight], Vector3.Zero, after);
        NavAir.Check(flat, [shortFlight], Vector3.Zero, close, after);
        if (close.Any(l => l.Motion is NavMotion.Glide or NavMotion.Plunge) ||
            close.Count(l => l.Air?.Space == NavSpaceEffect.Jump) != 3)
            throw new Exception("地面落地脚本被解释为高空强制下落。");
    }

    private static void VaultAndPlunge(Action<Action> reject)
    {
        static NavSurface Rail(float width, bool closed = false)
        {
            List<Triangle> mesh = [];
            void Sheet(float x, float z, float x2, float z2, bool support)
            {
                Vector3 a = new(x,-2,z), b = new(x2,-2,z2), c = new(x2,2,z2), d = new(x,2,z);
                mesh.Add(new(a,b,c,support));
                mesh.Add(new(a,c,d,support));
            }
            Sheet(-2, 0, 2.28f, 0, true);
            Sheet(2.28f, 0, 2.28f, 1.2f, false);
            Sheet(2.28f, 1.2f, 2.28f + width, 1.2f, true);
            Sheet(2.28f + width, 1.2f, 2.28f + width, 0, false);
            Sheet(-2, -15, 10, -15, true);
            if (closed) Sheet(3.5f, -2, 3.5f, 2, false);
            return new([.. mesh]);
        }
        var node = new SeatWaypoint(2, new(7, 0), "path", "fly", "stop_flying", "", 0, []);
        var next = new SeatWaypoint(3, new(9, 0), "path", "walk", "", "", 0, []);
        var map = Rail(.25f);
        var saved = NavAir.Build(map, [node], default(Vector3), next).ToArray();
        NavAir.Check(map, [node], default(Vector3), saved, next);
        int fall = Array.FindIndex(saved, l => l.Air?.Trigger == "vault:release");
        if (fall <= 0 || !saved.Take(fall).Any(l => l.Motion == NavMotion.Vault) ||
            saved[fall].Air is not { Exit: NavContact.Air, ExitVelocity.X: 0 } release ||
            saved[fall + 1].Air is not { Trigger: "stop_flying", Entry: NavContact.Air } ||
            saved[^1].Motion != NavMotion.Plunge || saved[^1].Points[^1] != new Vector3(7,0,-15))
            throw new InvalidDataException("翻越后离台与空中收翼攻击没有连续复验。");
        reject(() => NavAir.Build(map, [node], default(Vector3)));
        reject(() => NavAir.Build(map, [node with { Action = "" }], default(Vector3), next));
        reject(() => NavAir.Build(Rail(.23f), [node], default(Vector3), next));
        reject(() => NavAir.Build(Rail(.25f, true), [node], default(Vector3), next));
        saved[fall] = saved[fall] with { Air = release with { Exit = NavContact.Ground } };
        reject(() => NavAir.Check(map, [node], default(Vector3), saved, next));
    }

    private static void LandingWall(Action<Action> reject)
    {
        static NavSurface Ledge(float lip = 3.05f, float inset = .05f, bool roof = false)
        {
            List<Triangle> mesh = [];
            void Sheet(float x, float z, float end, float top, bool support)
            {
                Vector3 a = new(x,-2,z), b = new(end,-2,top), c = new(end,2,top), d = new(x,2,z);
                mesh.Add(new(a,b,c,support));
                mesh.Add(new(a,c,d,support));
            }
            Sheet(-1, 0, 5, 0, true);
            Sheet(5, 0, 5, 2.6f, false);
            Sheet(5 + inset, lip - .2f, 5 + inset, lip, false);
            Sheet(5 + inset, lip, 9, lip, true);
            if (roof) Sheet(4, lip + 1.6f, 8, lip + 1.6f, false);
            return new([.. mesh]);
        }
        SeatWaypoint[] nodes = [new(7, new(6.8, 0), "path", "jump", "", "", 0, [])];
        var map = Ledge();
        var legs = NavAir.Build(map, nodes, default(Vector3)).ToArray();
        NavAir.Check(map, nodes, default(Vector3), legs);
        int i = Array.FindIndex(legs, l => l.Motion == NavMotion.Climb);
        if (i < 2 || legs[i - 1].Motion != NavMotion.Ground ||
            legs[i - 2].Air?.Exit != NavContact.Ground ||
            legs[i].Climb is not { Kind: NavGripKind.Alternating } grip ||
            grip.Hands[0] == grip.Lip || grip.Hands[^1] != grip.Lip ||
            legs.Count(l => l.Command.HasValue) != 1 || legs[^1].Points[^1].Z != 3.05f)
            throw new InvalidDataException("落地后未保留地面接近、交替抓边和翻越。");
        foreach (var bad in new[] { Ledge(lip: 3.3f), Ledge(inset: .36f), Ledge(roof: true) })
        {
            reject(() => NavAir.Build(bad, nodes, default(Vector3)));
            reject(() => NavAir.Check(bad, nodes, default(Vector3), legs));
        }
        legs[i] = legs[i] with { Climb = grip with { Hands = grip.Hands.SetItem(0, grip.Lip) } };
        reject(() => NavAir.Check(map, nodes, default(Vector3), legs));
    }
}
