using System.Buffers.Binary;

namespace SoulLink.CoopSeat;

// Only route geometry crosses the per-task pipe. Filenames, action parameters,
// map digests, author keys and account information are never accepted here.
internal static class ReviewedMapGeometry
{
    internal const int RecordLength = 17;
    internal const int MaxNodes = 16_384;

    internal static byte[] Encode(SeatWaypoint[] nodes)
    {
        if (nodes.Length is <= 0 or > MaxNodes) throw new InvalidDataException();
        if (nodes.Any(n => n.Curve != null || n.Corridor != null)) nodes = ScopePoints(nodes);
        byte[] data = new byte[nodes.Length * RecordLength];
        for (int i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            var row = data.AsSpan(i * RecordLength, RecordLength);
            row[0] = node.Type switch
            {
                "teleport" => node.Action == "force_tp" ? (byte)2 : (byte)1,
                "orientation" => 3,
                "path" or "target" => 0,
                _ => throw new InvalidDataException()
            };
            BinaryPrimitives.WriteDoubleLittleEndian(row[1..], node.Point.X);
            BinaryPrimitives.WriteDoubleLittleEndian(row[9..], node.Point.Y);
        }
        return data;
    }

    // Keep the existing fixed-width geometry protocol. Intermediate samples
    // belong to map coverage only and never enter the waypoint executor.
    private static SeatWaypoint[] ScopePoints(SeatWaypoint[] nodes)
    {
        var result = new List<SeatWaypoint>(nodes.Length);
        WorldPoint from = nodes[0].Point;
        foreach (var node in nodes)
        {
            if (node.GroundPath(from, out _) is { } path)
            {
                for (double s = 24; s < path.Length; s += 24)
                {
                    if (result.Count >= MaxNodes) throw new InvalidDataException("地图采样范围过大。");
                    result.Add(new SeatWaypoint(0, path.At(s), "path", "walk", "", "", 0, []));
                }
            }
            if (result.Count >= MaxNodes) throw new InvalidDataException("地图采样范围过大。");
            result.Add(node);
            if (node.Type != "orientation") from = node.Point;
        }
        return result.ToArray();
    }

    internal static SeatWaypoint[] Decode(byte[] data)
    {
        if (data.Length is <= 0 or > MaxNodes * RecordLength || data.Length % RecordLength != 0 ||
            data[0] is not (1 or 2)) throw new InvalidDataException("地图路线范围无效。");
        var nodes = new SeatWaypoint[data.Length / RecordLength];
        for (int i = 0; i < nodes.Length; i++)
        {
            var row = data.AsSpan(i * RecordLength, RecordLength);
            var point = new WorldPoint(BinaryPrimitives.ReadDoubleLittleEndian(row[1..]),
                BinaryPrimitives.ReadDoubleLittleEndian(row[9..]));
            _ = MapPack.CellAt(SeatMapFeatures.ImagePoint(point, 2048));
            string type = row[0] switch
            {
                0 => "path", 1 or 2 => "teleport", 3 => "orientation", _ => throw new InvalidDataException()
            };
            nodes[i] = new SeatWaypoint(i + 1, point, type, "walk", row[0] == 2 ? "force_tp" : "", "", 0, []);
        }
        return nodes;
    }
}
