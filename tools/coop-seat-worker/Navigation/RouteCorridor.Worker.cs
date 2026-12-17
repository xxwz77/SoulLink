using System.Text.Json;

namespace SoulLink.CoopSeat;

internal sealed partial record RouteCorridor
{
    internal static RouteCorridor? Read(JsonElement item, SeatWaypoint? previous, WorldPoint end,
        int id, string type, string mode, string layer)
    {
        if (!item.TryGetProperty("soullink_corridor", out var value)) return null;
        if (previous is null || previous.EditorLayer != layer || previous.Type == "orientation" ||
            previous.Type != "teleport" && previous.Mode is not ("walk" or "run" or "dash") ||
            type is not ("path" or "target") || mode is not ("walk" or "run" or "dash"))
            throw new NotSupportedException($"节点 {id} 的走廊仅支持同层连续地面移动。");
        if (previous.Point.DistanceTo(end) < 1e-7)
            throw new InvalidDataException($"节点 {id} 的走廊起终点重合。");
        return Parse(value,id);
    }
}
