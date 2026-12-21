using System.Numerics;
using System.Text.Json;

namespace SoulLink.CoopSeat;

// Keep the 2D executor's facility selection, including force_tp and recorded arrivals.
// Only the 3D compiler needs elevation. Never assign a missing component the value zero.
internal sealed class NavAnchorCatalog
{
    private readonly SeatTeleportCatalog _catalog;
    private readonly Dictionary<(WorldPoint Marker, WorldPoint Arrival), float> _heights = [];

    internal NavAnchorCatalog(byte[] bytes)
    {
        try
        {
            _catalog = new SeatTeleportCatalog(bytes);
            using var json = SeatRoute.Document(bytes);
            var scene = json.RootElement.GetProperty("data").EnumerateArray()
                .Single(x => x.GetProperty("mapName").GetString() == "Teyvat");
            foreach (var row in scene.GetProperty("points").EnumerateArray())
            {
                var marker = row.GetProperty("position");
                var landing = row.GetProperty("tranPosition");
                // An unrelated missing elevation must not invalidate another facility.
                if (landing.GetArrayLength() != 3 || landing[1].ValueKind != JsonValueKind.Number ||
                    !landing[1].TryGetSingle(out float z) || !float.IsFinite(z))
                    continue;
                _heights.TryAdd((Horizontal(marker), Horizontal(landing)), z);
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException
                                   or IndexOutOfRangeException or FormatException)
        {
            throw new InvalidDataException("传送目录缺少唯一的提瓦特场景或落点坐标格式无效。", e);
        }

        static WorldPoint Horizontal(JsonElement v) => new(v[2].GetDouble(), v[0].GetDouble());
    }

    // tp.json [world X, elevation, world Z] -> BGI [world Z, world X, elevation], metres.
    // The returned nominal position still requires a unique support and body clearance.
    internal Vector3 Resolve(SeatWaypoint node)
    {
        if (node.Type != "teleport")
            throw new InvalidDataException($"节点 {node.Id} 不是传送节点。");
        var point = _catalog.Resolve(node.Point, node.Action == "force_tp");
        if (!_heights.TryGetValue((point.Marker, point.Arrival), out float z))
            throw new InvalidDataException($"节点 {node.Id} 的传送落点缺少有效高度。");
        var arrival = new Vector3((float)point.Arrival.X, (float)point.Arrival.Y, z);
        if (!float.IsFinite(arrival.X) || !float.IsFinite(arrival.Y))
            throw new InvalidDataException($"节点 {node.Id} 的传送落点超出三维坐标范围。");
        return arrival;
    }
}
