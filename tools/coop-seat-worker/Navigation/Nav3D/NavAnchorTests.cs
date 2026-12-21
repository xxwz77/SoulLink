using System.Numerics;
using System.Text;

namespace SoulLink.CoopSeat;

internal static class NavAnchorTests
{
    internal static void Run()
    {
        var node = new SeatWaypoint(1, new(10, 20), "teleport", "walk", "force_tp", "", 0, []);
        var catalog = Load();
        var expected = new Vector3(32, 21, -7.5f);
        if (catalog.Resolve(node) != expected ||
            catalog.Resolve(node with { Point = new(32, 21) }) != expected ||
            Load("[21,0,32]").Resolve(node).Z != 0)
            throw new InvalidDataException("三维传送未保留实际落点、轴序或显式零高度。");

        // The 2D catalogue accepts a 10 m marker offset for normal but not forced teleport.
        var offset = node with { Point = new(0, 20) };
        if (catalog.Resolve(offset with { Action = "" }) != expected)
            throw new InvalidDataException("三维传送改变了普通传送的图标选择。");
        Reject(() => catalog.Resolve(offset));
        Reject(() => catalog.Resolve(node with { Type = "path" }));
        Reject(() => Load(otherX: 11).Resolve(node));
        Reject(() => Load("[21,32]").Resolve(node));
        Reject(() => Load("[21,1e100,32]").Resolve(node));
        Reject(() => Load("[21,\"-7.5\",32]").Resolve(node));
        var incomplete = Load("[21,null,32]");
        Reject(() => incomplete.Resolve(node));
        if (incomplete.Resolve(node with { Point = new(100, 20) }) != new Vector3(101, 25, 6))
            throw new InvalidDataException("其他设施的缺失高度影响了有效锚点。");
        CheckSupport();
    }

    private static void CheckSupport()
    {
        static NavSurface.Triangle[] Cell(float z, float rise = 0, bool support = true)
        {
            Vector3 a = new(0, 0, z), b = new(2, 0, z + rise);
            Vector3 c = new(0, 2, z), d = new(2, 2, z + rise);
            return [new(a, b, c, support), new(b, d, c, support)];
        }
        static Vector3 Foot(NavSurface map, Vector3 nominal) => NavAnchorSupport.Resolve(map, nominal, .1f);
        var slope = Cell(0, .5f);
        var terrain = new NavSurface(slope);
        Vector3 down = new(.4f, .6f, .45f);
        Vector3 up = new(1.2f, 1.4f, .16f);
        if (Foot(terrain, down) != (down with { Z = .1f }) ||
            Foot(terrain, up) != (up with { Z = .3f }) ||
            Foot(new([slope[1], slope[0]]), down) != Foot(terrain, down))
            throw new InvalidDataException("传送足点没有保持同一坡面上的实际交高。");

        Reject(() => NavAnchorSupport.Resolve(terrain, down, 0));
        Reject(() => NavAnchorSupport.Resolve(terrain, up, float.NaN));
        Reject(() => Foot(new(Cell(0)), down)); // No relief on a flat cell.
        Reject(() => Foot(new([slope[0]]), down));
        Reject(() => Foot(new([slope[0], Cell(.02f, .5f)[1]]), down)); // Disconnected seam.
        Reject(() => Foot(terrain, up with { Z = .05f })); // Out of sole reach.
        Reject(() => Foot(terrain, down with { Z = .7f })); // Outside the entire cell.
        Reject(() => Foot(new(Cell(0, 1)), down with { Z = .9f })); // In cell, but airborne.
        Reject(() => Foot(new([.. slope, .. Cell(.23f, support: false)]), down));
        Reject(() => Foot(new([.. slope, .. Cell(2, support: false)]), down)); // Low at spawn only.
        Reject(() => Foot(new([.. slope, .. Cell(.21f, support: false)]), up));
        Reject(() => Foot(new([.. Cell(0), .. Cell(-.03f)]), new(1, 1, -.06f)));
        Reject(() => Foot(new([.. Cell(0), .. Cell(-.03f, support: false)]), new(1, 1, -.06f)));
        Reject(() => NavAnchorSupport.Resolve(new([.. Cell(0), .. Cell(2)]), new(1, 1, 1), 1));
    }

    private static NavAnchorCatalog Load(string landing = "[21,-7.5,32]", int otherX = 100) =>
        new(Encoding.UTF8.GetBytes($$"""
        {"data":[{"mapName":"Teyvat","points":[
          {"type":"TeleportWaypoint","country":"甲","position":[20,80,10],"tranPosition":{{landing}}},
          {"type":"Goddess","country":"乙","position":[20,4,{{otherX}}],"tranPosition":[25,6,101]}
        ]}]}
        """));

    private static void Reject(Action test)
    {
        try { test(); }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or NavCollisionException) { return; }
        throw new InvalidDataException("三维传送错误接受无效或歧义锚点。");
    }
}
