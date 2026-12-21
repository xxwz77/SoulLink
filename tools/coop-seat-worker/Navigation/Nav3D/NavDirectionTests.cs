using System.Numerics;

namespace SoulLink.CoopSeat;

// One piece of geometry, approached from several sides. No role, route tag,
// mesh name or designated stair direction is supplied to the solver.
internal static class NavDirectionTests
{
    private const float Tread = .625f, Rise = .1875f, Width = 1.25f;
    private const int Count = 6;

    internal static void Run()
    {
        CheckGlancingContact();
        CheckForwardRim();
        CheckNarrowRidge();
        foreach (bool turned in new[] { false, true })
        {
            Vector3 P(float x, float y, float z = 0) => turned ? new(-y + 16, x - 8, z) : new(x, y, z);
            using var source = new MemoryStream();
            using var writer = new BinaryWriter(source);
            source.Write("SLM1"u8);
            void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
            {
                foreach (var v in new[] { a, b, c, a, c, d })
                {
                    writer.Write(v.X);
                    writer.Write(v.Y);
                    writer.Write(v.Z);
                }
            }
            Quad(P(-3, -4), P(7, -4), P(7, 4), P(-3, 4));
            for (int i = 0; i < Count; i++)
            {
                float x = i * Tread, end = x + Tread, z = (i + 1) * Rise;
                Quad(P(x, -Width, z), P(end, -Width, z), P(end, Width, z), P(x, Width, z));
                Quad(P(x, Width, z - Rise), P(x, -Width, z - Rise), P(x, -Width, z), P(x, Width, z));
                Quad(P(x, -Width), P(end, -Width), P(end, -Width, z), P(x, -Width, z));
                Quad(P(end, Width), P(x, Width), P(x, Width, z), P(end, Width, z));
            }
            float back = Count * Tread, top = Count * Rise;
            Quad(P(back, -Width), P(back, Width), P(back, Width, top), P(back, -Width, top));
            // One open side and one rail at waist level on the same staircase.
            Quad(P(0, Width, .55f), P(back, Width, top + .55f),
                P(back, Width, top + .61f), P(0, Width, .61f));
            source.Position = 0;
            using var output = new MemoryStream();
            using var exposure = new MemoryStream();
            NavSpaceMap.Build(source, output, exposure);
            output.Position = 0;
            var map = NavSurface.Read(output);

            NavLeg[] Walk(Vector3 from, Vector3 end, int expected)
            {
                var target = new Vector2(end.X, end.Y);
                var legs = NavGround.Build(map, 1, from, target).ToArray();
                NavFall.Check(map, 1, from, target, "walk", legs);
                if (legs.Count(l => l.Motion == NavMotion.Step) != expected || legs[^1].Points[^1] != end)
                    throw new InvalidDataException("楼梯投影没有按实际来向逐阶通过。");
                return legs;
            }
            void Blocked(Vector3 from, Vector3 end, string description)
            {
                var target = new Vector2(end.X, end.Y);
                try { NavGround.Build(map, 1, from, target); }
                catch (Exception e) when (NavCompiler.IsBreak(e)) { return; }
                throw new InvalidDataException($"错误放行{description}。");
            }
            var ground = P(-1, 0);
            var landing = P(back - Tread / 2, 0, top);
            Walk(ground, landing, Count);
            Walk(landing, ground, Count);
            Walk(P(-1, -.65f), P(back - Tread / 2, .65f, top), Count);
            var low = P(Tread / 2, 0, Rise);
            var open = Walk(P(Tread / 2, -3), low, 1);
            Walk(low, P(Tread / 2, -3), 1);
            Blocked(P(Tread / 2, 3), low, "有栏杆的低侧边");
            Blocked(P(back - Tread / 2, -3), landing, "高侧边");
            Blocked(P(back + 2, 0), landing, "背面封板");
            // Mirror a valid low step across the centreline: the landing
            // height and reach are identical, but the saved path hits a rail.
            Vector3 Mirror(Vector3 p) => turned ? p with { X = 32 - p.X } : p with { Y = -p.Y };
            var forged = open.Select(l => l with { Points = [.. l.Points.Select(Mirror)] }).ToArray();
            try { NavFall.Check(map, 1, P(Tread / 2, 3), new(low.X, low.Y), "walk", forged); }
            catch (NavCollisionException) { continue; }
            throw new InvalidDataException("复验接受了从栏杆一侧穿过的镜像轨迹。");
        }
    }

    private static void CheckForwardRim()
    {
        Vector3 a=new(1,-2,0), b=new(1,2,0), c=new(1,2,.85f), d=new(1,-2,.85f);
        NavSurface.Triangle[] faces = [
            new(new(-2,-2,0),a,b), new(new(-2,-2,0),b,new(-2,2,0)),
            new(a,d,c), new(a,c,b),
            new(d,new(4,-2,.85f),new(4,2,.85f)), new(d,new(4,2,.85f),c)];
        var node = new SeatWaypoint(15,new(3,0),"path","dash","","",0,[]);
        var map = new NavSurface(faces);
        var legs = NavCompiler.BuildGroup(map,[node],null,default);
        NavVerifier.CheckGroup(map,default,[node],null,legs);
        int index = Array.FindIndex(legs,NavLowLedge.IsPull);
        if (index<=0 || legs[index].Uncertainty==null || legs[^1].Points[^1]!=new Vector3(3,0,.85f))
            throw new InvalidDataException("缺失低沿接触或误标为已标定。");
        void Reject(Action action)
        {
            try { action(); } catch (Exception e) when (NavCompiler.IsBreak(e)) { return; }
            throw new InvalidDataException("低沿缺少上表面或实际抓点。");
        }
        Reject(() => NavCompiler.BuildGroup(new NavSurface(faces[..4]),[node],null,default));
        Reject(() => NavVerifier.CheckGroup(map,default,[node],null,legs[index..]));
        var pull = legs[index];
        legs[index] = pull with { Points = pull.Points.SetItem(1,Vector3.Zero) };
        Reject(() => NavVerifier.CheckGroup(map,default,[node],null,legs));
    }

    private static void CheckNarrowRidge()
    {
        Vector3 a = new(1, -2, 0), b = new(1, 2, 0), c = new(1, 2, .85f), d = new(1, -2, .85f);
        Vector3 e = new(1.18f, -2, .90f), f = new(1.18f, 2, .90f);
        NavSurface.Triangle[] faces = [
            new(new(-2,-2,0),a,b), new(new(-2,-2,0),b,new(-2,2,0)),
            new(e with { Z = 0 },new(8,-2,0),new(8,2,0)),
            new(e with { Z = 0 },new(8,2,0),f with { Z = 0 }),
            new(a,d,c), new(a,c,b), new(d,e,f), new(d,f,c),
            new(e, e with { Z = 0 }, f), new(f, e with { Z = 0 }, f with { Z = 0 })];
        var node = new SeatWaypoint(16, new(7,0), "target", "dash", "", "", 0, []);
        var map = new NavSurface(faces);
        var legs = NavCompiler.BuildGroup(map, [node], null, default);
        NavVerifier.CheckGroup(map, default, [node], null, legs);
        if (legs is not [{ Motion: NavMotion.Ground },
            { Motion: NavMotion.Vault, Climb.Kind: NavGripKind.Alternating, Uncertainty: not null },
            { Motion: NavMotion.Fall, Air: { Entry: NavContact.Climb, Exit: NavContact.Ground,
                Space: NavSpaceEffect.None, EntryVelocity.Z: 0 } }, { Motion: NavMotion.Ground }] ||
            legs[^1].Points[^1] != new Vector3(7,0,0))
            throw new InvalidDataException("窄脊未保留抓边、松手、落地和接续。");
        static void Reject(Action test)
        {
            try { test(); }
            catch (Exception error) when (NavCompiler.IsBreak(error)) { return; }
            throw new InvalidDataException("越脊接受了缺失接触、阻挡、伪造握点或错误下落。");
        }
        void Blocked(NavSurface other)
        {
            Reject(() => NavCompiler.BuildGroup(other, [node], null, default));
            Reject(() => NavVerifier.CheckGroup(other, default, [node], null, legs));
        }
        Blocked(new(faces[..8])); // no back edge
        Blocked(new([.. faces[..6], .. faces[7..]])); // broken cap
        Blocked(new([.. faces, new(new(0,-2,2), new(3,0,2), new(0,2,2))]));
        Blocked(new([.. faces, new(new(2.2f,-2,.4f), new(2.2f,2,.4f), new(2.2f,0,2))]));
        Reject(() => NavCompiler.BuildGroup(map, [node with { Point = new(4,0) }], null, default));
        var grip = legs[1].Climb!;
        Reject(() => NavVerifier.CheckGroup(map, default, [node], null, [legs[0],
            legs[1] with { Climb = grip with { Hands = grip.Hands.SetItem(2, grip.Lip) } }, .. legs[2..]]));
        Reject(() => NavVerifier.CheckGroup(map, default, [node], null,
            [.. legs[..2], legs[2] with { Air = legs[2].Air! with { EntryVelocity = Vector3.UnitZ } }, legs[3]]));
        Reject(() => NavVerifier.CheckGroup(map, default, [node], null,
            [.. legs[..2], legs[2] with { Points = legs[2].Points.SetItem(1, Vector3.Zero) }, legs[3]]));
    }

    private static void CheckGlancingContact()
    {
        Vector3 a = new(0, 0, 0), b = new(0, 1, 0), c = new(0, 1, 3), d = new(0, 0, 3);
        NavSurface.Triangle[] faces = [
            new(new(-4, -4, 0), new(4, -4, 0), new(4, 4, 0)),
            new(new(-4, -4, 0), new(4, 4, 0), new(-4, 4, 0)), new(a, b, c), new(a, c, d)];
        var map = new NavSurface(faces);
        var from = new Vector3(-.8f, -2, 0);
        var node = new SeatWaypoint(1, new(.1, 2), "path", "run", "", "", 0, []);
        var path = NavCompiler.BuildGroup(map, [node], null, from);
        NavVerifier.CheckGroup(map, from, [node], null, path);
        if (path[0].Slide is not { } hit || path[0].Uncertainty == null ||
            path[^1].Points[^1] != new Vector3(.1f, 2, 0) ||
            path.Any(l => l.Motion != NavMotion.Ground))
            throw new InvalidDataException("擦边前进未保持首次接触和接地。");
        void Reject(Action probe)
        {
            try { probe(); }
            catch (Exception e) when (NavCompiler.IsBreak(e)) { return; }
            throw new InvalidDataException("错误地把正撞、伪造接触或被封堵的边缘解释为滑移。");
        }
        var forged = path.ToArray();
        forged[0] = forged[0] with { Slide = hit with { FootAtContact = from } };
        Reject(() => NavVerifier.CheckGroup(map, from, [node], null, forged));
        Reject(() => NavCompiler.BuildGroup(map, [node with { Point = new(2, .5) }], null, new(-2, .5f, 0)));
        var wall = new NavSurface([.. faces,
            new(new(-2, 1.2f, 0), new(2, 1.2f, 0), new(0, 1.2f, 3))]);
        Reject(() => NavCompiler.BuildGroup(wall, [node], null, from));
        Reject(() => NavVerifier.CheckGroup(wall, from, [node], null, path));
    }
}
