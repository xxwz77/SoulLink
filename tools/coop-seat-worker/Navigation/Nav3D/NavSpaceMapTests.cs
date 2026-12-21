using System.Numerics;

namespace SoulLink.CoopSeat;

internal static class NavSpaceMapTests
{
    private sealed class Scene
    {
        private readonly List<Vector3> vertices = [];
        internal void Triangle(Vector3 a, Vector3 b, Vector3 c) => vertices.AddRange([a,b,c]);

        internal void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d) =>
            vertices.AddRange([a, b, c, a, c, d]);

        internal void Floor(float left, float right, float z, bool ceiling = false)
        {
            float a = ceiling ? 2 : -2;
            Quad(new(left, a, z), new(right, a, z), new(right, -a, z), new(left, -a, z));
        }

        internal (NavSurface Map, byte[] Flags) Build(Vector3[]? seeds = null, float radius = .24f,
            float height = 1.7f, bool reversed = false, int terrainFaces = 0)
        {
            using var raw = new MemoryStream();
            raw.Write("SLM1"u8);
            using var writer = new BinaryWriter(raw, System.Text.Encoding.UTF8, true);
            int count = vertices.Count / 3;
            for (int i = 0; i < count; i++)
            for (int j = 0; j < 3; j++)
            {
                var p = vertices[(reversed ? count - i - 1 : i) * 3 + j];
                writer.Write(p.X); writer.Write(p.Y); writer.Write(p.Z);
            }
            raw.Position = 0;
            using var slm = new MemoryStream();
            using var flags = new MemoryStream();
            var field = new bool[count];
            Array.Fill(field, true, reversed ? count - terrainFaces : 0, terrainFaces);
            var stats = NavSpaceMap.Build(raw, slm, flags, seeds, radius, height, heightfield: field);
            var mask = flags.ToArray();
            if (stats.Faces != count || mask.Length != count || mask.Any(x => x > 2) ||
                stats.OmittedInterior != mask.Count(x => x == 0) ||
                stats.Supports != mask.Count(x => x == 2))
                throw new InvalidDataException("外表面丢失碰撞或改变了来源序号。");
            slm.Position = 0;
            return (NavSurface.Read(slm, radius, height), mask);
        }
    }

    private static Scene Room(float door, float lintel = 2.2f, bool outside = true)
    {
        var scene = new Scene();
        scene.Floor(-2, 2, 0);
        scene.Floor(-2, 2, 3, ceiling: true);
        scene.Floor(-2, 2, 3.2f);
        if (outside) scene.Floor(-5, -2, 0);
        foreach (float y in new[] { -2f, 2f })
            scene.Quad(new(-2, y, 0), new(2, y, 0), new(2, y, 3), new(-2, y, 3));
        scene.Quad(new(2, -2, 0), new(2, 2, 0), new(2, 2, 3), new(2, -2, 3));
        void Front(float lo, float hi, float z) =>
            scene.Quad(new(-2, lo, z), new(-2, hi, z), new(-2, hi, 3), new(-2, lo, 3));
        Front(-2, -door / 2, 0);
        Front(door / 2, 2, 0);
        if (door > 0) Front(-door / 2, door / 2, lintel);
        return scene;
    }

    internal static void Run()
    {
        CheckTerrainCover();
        static void Reject(Action probe)
        {
            try { probe(); }
            catch (Exception e) when (e is NavCollisionException or NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("封闭区域或净空不足的开口错误连通。");
        }

        var origin = Vector3.Zero;
        // An ordinary inclined sheet is not a wall just because a gait
        // cannot stand on it. Changing transit grade must not grant a new
        // spawn or shrink the body to fit through a blocker.
        var ramp = new Scene();
        ramp.Quad(new(-2,-2,-2.5f),new(2,-2,2.5f),new(2,2,2.5f),new(-2,2,-2.5f));
        var incline = ramp.Build().Map;
        var bottom = new Vector3(-1,0,-1.25f);
        var top = new Vector3(1,0,1.25f);
        Reject(() => incline.CheckGround(bottom,top));
        Reject(() => incline.TrialThrough(51).CheckGround(bottom,top));
        incline.TrialThrough(52).CheckGround(bottom,top);
        incline.TransitTrial.CheckGround(top,bottom);
        Reject(() => incline.Anchor(origin,0));
        ramp.Quad(new(0,-2,-1),new(0,2,-1),new(0,2,3),new(0,-2,3));
        Reject(() => ramp.Build().Map.TransitTrial.CheckGround(bottom,top));
        var closed = Room(0);
        var (map, flags) = closed.Build();
        Reject(() => map.Anchor(origin, 0));
        Reject(() => map.CheckAir(new(-1,0,.2f),new(1,0,.2f),0));
        map.Anchor(new(0, 0, 3.2f), 0);
        if (!map.LocalSupports(Vector2.Zero).SequenceEqual([new Vector3(0,0,3.2f)]))
            throw new InvalidDataException("普通外壳同一平面坐标产生了内部支撑。");
        map.Anchor(new(-3, 0, 0), 0);
        Reject(() => map.CheckAir(new(-3, 0, .1f), new(0, 0, .1f), 0));
        if (flags[0] != 0 || flags[1] != 0 ||
            !flags.SequenceEqual(closed.Build(reversed: true).Flags.Reverse()))
            throw new InvalidDataException("原始面顺序影响了内外分类。");

        closed.Build([origin]).Map.Anchor(origin, 0);
        Reject(() => closed.Build([new(0, 0, .8f)]).Map.Anchor(origin, 0));
        Room(1.2f).Build().Map.CheckGround(new(-3, 0, 0), origin);
        Reject(() => Room(.4f).Build().Map.Anchor(origin, 0));
        Reject(() => Room(1.2f, 1.5f).Build().Map.Anchor(origin, 0));
        Reject(() => Room(1.2f).Build(radius: .7f).Map.Anchor(origin, 0));
        Reject(() => Room(1.2f, outside: false).Build().Map.Anchor(origin, 0));

        var bridge = new Scene();
        bridge.Floor(-5, 5, 0);
        bridge.Floor(-2, 2, 2, ceiling: true);
        bridge.Floor(-2, 2, 2.2f);
        var under = bridge.Build().Map;
        if (!under.LocalSupports(Vector2.Zero).SequenceEqual([origin,new Vector3(0,0,2.2f)]))
            throw new InvalidDataException("桥下通路与桥面必须分别保留。");
        under.CheckAir(new(-1,0,.1f),new(1,0,.1f),0);
        Reject(() => under.CheckAir(new(0,0,.1f),new(0,0,2.5f),0));
        // A roof without an entrance cannot become a shortcut just
        // because the two endpoints are outdoors. Keep the wall itself.
        var canopy = new Scene();
        canopy.Triangle(new(-10,-10,0),new(10,-10,0),new(0,10,0));
        canopy.Triangle(new(-3,-3,4),new(3,-3,4),new(0,3,4));
        var uncovered = new Vector3(-4,0,0);
        var solid = canopy.Build().Map;
        Reject(() => solid.CheckGround(uncovered,-uncovered));
        Reject(() => solid.CheckAir(uncovered+Vector3.UnitZ,-uncovered+Vector3.UnitZ,0));
        canopy.Triangle(new(0,-1,0),new(0,1,0),new(0,0,3));
        var barrier = canopy.Build();
        if (barrier.Flags[2]!=1) throw new InvalidDataException("顶盖错误地剔除了下方的薄墙。");
        Reject(() => barrier.Map.CheckGround(uncovered,-uncovered));
        Reject(() => barrier.Map.CheckAir(uncovered+Vector3.UnitZ,-uncovered+Vector3.UnitZ,0));

        // Air can enter from the high side. A ramp of grade 1.8 does
        // not become stairs when each raster cell rises less than .49m.
        var drop = new Scene();
        drop.Floor(-6,0,0);
        drop.Quad(new(0,-2,0),new(3,-2,5.4f),new(3,2,5.4f),new(0,2,0));
        drop.Quad(new(-8,3,8),new(1.5f,3,8),new(1.5f,-3,8),new(-8,-3,8));
        drop.Quad(new(-8,-3,8.1f),new(1.5f,-3,8.1f),new(1.5f,3,8.1f),new(-8,3,8.1f));
        var pit = drop.Build().Map;
        if (pit.LocalSupports(new(-3,0)).Any(p => p.Z==0))
            throw new InvalidDataException("陡坡上的小格高差被误认成普通通道。");
        pit.CheckGround(new(-3,0,0),new(-2,0,0));
        pit.CheckAir(new(-3,0,2),new(-3,0,.1f),0);
        under.CheckGround(new(-4, 0, 0), new(4, 0, 0));
        under.Anchor(new(0, 0, 2.2f), 0);
        Reject(() => bridge.Build(height: 2.1f).Map.Anchor(origin, 0));

        var rock = new Scene();
        for (int i = 0; i < 8; i++) rock.Floor(-2, 2, -i * 3);
        var stone = rock.Build();
        stone.Map.Anchor(origin, 0);
        if (stone.Flags.Skip(2).Any(x => x != 0))
            throw new InvalidDataException("岩体内部的单向支撑面形成了虚假层级。");

        // A sliver between the regular grid centres can still be the actual
        // exterior at a crest. A second copy wholly below it cannot support.
        var patch = new Scene();
        void Ramp(float x, float end, float dz) => patch.Quad(
            new(x, -2, x / 4 + dz), new(end, -2, end / 4 + dz),
            new(end, 2, end / 4 + dz), new(x, 2, x / 4 + dz));
        Ramp(-2, .05f, 0);
        Ramp(.05f, .07f, 0);
        Ramp(.07f, 2, 0);
        Ramp(.05f, .07f, -.1f);
        var thin = patch.Build();
        thin.Map.CheckGround(new(-1, 0, -.25f), new(1, 0, .25f));
        if (thin.Flags[6] != 0 || thin.Flags[7] != 0)
            throw new InvalidDataException("狭窄踏面下的碎片被错误标记为可支撑。");
    }

    private static void CheckTerrainCover()
    {
        var scene = new Scene();
        scene.Quad(new(0, 0, 0), new(4, 0, 0), new(4, 4, 0), new(0, 4, 0));
        scene.Quad(new(1, 1, -.3f), new(3, 1, -.3f), new(3, 3, -.3f), new(1, 3, -.3f));
        scene.Quad(new(1, 1, -1), new(1, 3, -1), new(1, 3, -.3f), new(1, 1, -.3f));
        scene.Quad(new(3, 1, -1), new(3, 3, -1), new(3, 3, 1), new(3, 1, 1));
        var (map, flags) = scene.Build(terrainFaces: 2);
        var reverse = scene.Build(terrainFaces: 2, reversed: true).Flags.Reverse();
        var incomplete = scene.Build(terrainFaces: 1).Flags;
        if (flags[2..6].Any(x => x != 0) || flags[6..].Any(x => x == 0) ||
            !flags.SequenceEqual(reverse) || incomplete.Any(x => x == 0))
            throw new InvalidDataException($"地形裁切与覆盖不符。完整 {string.Join("",flags)}，逆序 {string.Join("",reverse)}，缺图 {string.Join("",incomplete)}。");
        map.CheckGround(new(.5f, 2, 0), new(2, 2, 0));
        // Probe the exported collision data, not just the support bit.
        try { map.CheckAir(new(2, 2, -2), new(2, 2, -1.8f), 0); throw new Exception("实体内部凭空起飞。"); }
        catch (InvalidDataException) { }
        try { map.CheckAir(new(2, 2, -2), new(3.5f, 2, -2), 0); throw new Exception("在地底飞行。"); }
        catch (InvalidDataException) { }
        if (!NavSpaceMap.TryTrim(new(new(0, 0, -1), new(1, 0, 2), new(1, 1, 2)), 0, out var cut) ||
            cut.First.A.Z >= 0 || cut.First.A.X <= 0 || cut.First.A.X != cut.First.A.Y ||
            (double)cut.First.A.X * 3 != 1d + cut.First.A.Z ||
            cut.First.B != new Vector3(cut.First.A.X, 0, cut.First.A.Z))
            throw new InvalidDataException("裁切时挪动了不可精确表示的交线。");
        try { map.CheckGround(new(2, 2, 0), new(3.5f, 2, 0)); throw new Exception("露出的侧面丢失。"); }
        catch (NavCollisionException) { }

        var tunnel = new Scene();
        tunnel.Quad(new(0, 0, 0), new(4, 0, 0), new(4, 4, 0), new(0, 4, 0));
        tunnel.Quad(new(0, 4, -.2f), new(4, 4, -.2f), new(4, 0, -.2f), new(0, 0, -.2f));
        tunnel.Quad(new(-3, 0, -3), new(0, 0, -3), new(0, 4, -3), new(-3, 4, -3));
        tunnel.Quad(new(0, 0, -3), new(3, 0, -3), new(3, 3, -3), new(0, 3, -3));
        tunnel.Quad(new(2, 1, -3), new(2, 2, -3), new(2, 2, -.2f), new(2, 1, -.2f));
        var under = tunnel.Build(terrainFaces: 2);
        if (under.Flags.Any(x => x == 0)) throw new InvalidDataException("可达地下通路的碰撞面丢失。");
        under.Map.CheckGround(new(-1, 1.5f, -3), new(1, 1.5f, -3));
        try { under.Map.CheckGround(new(1, 1.5f, -3), new(2.8f, 1.5f, -3)); throw new Exception("地下通路丢失侧墙。"); }
        catch (NavCollisionException) { }

        var cliff = new Scene();
        cliff.Quad(new(0, 0, 0), new(4, 0, 0), new(4, 4, 0), new(0, 4, 0));
        cliff.Quad(new(-3, 0, -3), new(0, 0, -3), new(0, 4, -3), new(-3, 4, -3));
        cliff.Quad(new(0, 1, -3), new(0, 3, -3), new(0, 3, -.2f), new(0, 1, -.2f));
        if (cliff.Build(terrainFaces: 2).Flags.Any(x => x == 0))
            throw new InvalidDataException("地形侧边的可接触外墙丢失。");
    }
}
