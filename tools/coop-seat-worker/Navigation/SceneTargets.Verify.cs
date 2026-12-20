using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyTargets()
    {
        const string ore = "克什尼克晶矿";
        var arrival = new WorldPoint(3864.6172,9958.998);
        var mineral = new WorldPoint(3853.1784,9981.2762);
        // Synthetic single-tile fixture. The worker never needs a bundled world index.
        SceneHintIndex Fixture(byte scene)
        {
            var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(0x31504c53u);
                writer.Write((ushort)1); writer.Write((ushort)1); writer.Write((ushort)1);
                writer.Write(ore);
                writer.Write((byte)0); writer.Write((float)arrival.X); writer.Write((float)arrival.Y);
                writer.Write((ushort)1);
                short x = (short)(mineral.X / 128), y = (short)(mineral.Y / 128);
                writer.Write((byte)0); writer.Write(x); writer.Write(y); writer.Write((ushort)3);
                for (int i = -1; i <= 1; i++)
                {
                    writer.Write((ushort)((mineral.X - x * 128) * 64 + 96 * i));
                    writer.Write((ushort)((mineral.Y - y * 128) * 64));
                    writer.Write((ushort)1); writer.Write((ushort)0);
                }
            }
            stream.Position = 0;
            return new SceneHintIndex(scene, stream);
        }
        using var data = Fixture(0);
        int layer = data.Layer(arrival);
        if (layer <= 0 || data.Near(mineral, layer, 3).Count(x => x.Name == ore) != 3 ||
            data.Near(mineral, 0, 3).Any(x => x.Name == ore) || data.Layer(mineral) >= 0)
            throw new InvalidDataException("点位层或坐标错位");
        using var otherMap = Fixture(1);
        if (otherMap.Layer(arrival) >= 0) throw new InvalidDataException("独立图套用提瓦特坐标");
        using var target = new SceneTargets(Fixture(0));
        SeatWaypoint node = new(1, mineral, "target", "walk", "pick_up_collect", "", 0, []);
        var second = node with { Id=3, Point = new(3830,9958), SceneTarget="甜甜花" };
        var bridge = node with { Id=2, Action="", Type="path" };
        var later = node with { Id=4, Point = new(3820,9958), SceneTarget="薄荷" };
        SeatWaypoint[] route = [node, bridge, second, later];
        var start = SceneTargets.Select(route, 0, arrival);
        if (start.Next != second || SceneTargets.Select([node, bridge with { Type="teleport" }, second],0,arrival).Next != null ||
            SceneTargets.Select([node, second with { EditorLayer="B" }],0,arrival).Next != null)
            throw new InvalidDataException("跨层或越过传送预告");
        using var noIndex = new SceneTargets();
        if (noIndex.Update(start, arrival, -20, 804, 488, 1000, true, true).Length != 0 ||
            noIndex.Current?.Name != "采集点" || noIndex.Next?.Name != "甜甜花")
            throw new InvalidDataException("没有地图提示时应保留路线目标且不推测采集物");
        var priors = target.Update(start,arrival,-20,804,488,1000,true,true);
        if (priors.Count(x=>x.Name==ore) != 3 || target.Current?.Name != ore || target.Next?.Name != "甜甜花")
            throw new InvalidDataException("预告与导航目标不符");
        SceneEntity Detected(string name,int x) => new(name,new Rect(x-24,260,48,54),false,.98){Identified=true};
        SceneEntity[] hits = [Detected(ore,160),Detected(ore,224),Detected(ore,310),Detected(ore,1750),
            Detected("甜甜花",target.Next.Value.X),Detected("薄荷",900)];
        target.Assign(hits);
        if (hits.Count(e=>e.Role==SceneRole.Current)!=3 || hits[4].Role!=SceneRole.Next ||
            hits[3].Role!=SceneRole.Visible || hits[5].Role!=SceneRole.Visible ||
            target.Current!=null || target.Next!=null)
            throw new InvalidDataException("可见目标分配或重复预告");
        target.Update(SceneTargets.Select(route,2,arrival),arrival,-20,804,488,1100,true,false);
        target.Assign(hits);
        if (hits[4].Role!=SceneRole.Current || hits[0].Role!=SceneRole.Visible || target.Current != null)
            throw new InvalidDataException("节点推进后保留旧锁定");
        target.Update(start,arrival,140,804,488,1200,true,true);
        if (target.Current?.Edge == 0) throw new InvalidDataException("背后目标错误投影");
        var cluster = hits.Take(3).Reverse().ToArray();
        target.Update(start, arrival, double.NaN,804,488,1250,true,true);
        target.Assign(cluster, false);
        if (cluster.Any(e => e.Role!=SceneRole.Current) || target.Current != null)
            throw new InvalidDataException("同层实物组合未能在缺失镜头扇形时配准");
        var ui = new[] { hits[0] with { IsUi=true } };
        target.Update(start,arrival,-20,804,488,1280,true,true);
        target.Assign(ui);
        if (target.Current == null || ui[0].Role != SceneRole.Visible)
            throw new InvalidDataException("界面行错误替代实物");
        var overlap = new SceneTargets.Window(node with { SceneTarget = ore },
            node with { Id=5, SceneTarget=ore, Point=new(3852.8,9982) },null);
        target.Update(overlap,arrival,-20,804,488,1290,true,true);
        var single = new[] { Detected(ore, target.Current!.Value.X) };
        target.Assign(single);
        if (single[0].Role != SceneRole.Visible) throw new InvalidDataException("同名歧义抢占");
        target.Update(start,arrival,-20,804,488,1700,false,true);
        target.Assign(hits);
        if (target.Next!=null || target.Current!=null || hits.Any(e=>e.Role!=SceneRole.Visible))
            throw new InvalidDataException("坐标过期未解除锁定");
        Console.WriteLine("Scene: floor, active and next slots, off-route objects, lock, expiry and teleport boundary passed.");
    }
}
