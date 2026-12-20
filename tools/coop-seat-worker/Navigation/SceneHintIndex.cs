using System.Text;

namespace SoulLink.CoopSeat;

// Read-only tiles. A scene must be selected explicitly. The current BGI
// executor only accepts Teyvat. Never alias a missing scene to Teyvat.
internal sealed class SceneHintIndex : IDisposable
{
    internal readonly record struct Item(string Name, WorldPoint Point, bool Monster, int Floor);
    private readonly BinaryReader input;
    private readonly string[] names;
    private readonly Dictionary<(int X, int Y), (long Offset, int Count)> directory = [];
    private readonly Dictionary<(int X, int Y), Item[]> cache = [];
    private readonly List<(WorldPoint Point, int Floor)> landings = [];

    internal SceneHintIndex(byte scene, Stream source)
    {
        input = new(source);
        try
        {
            if (input.ReadUInt32() != 0x31504c53) throw new InvalidDataException("地图提示版本不符");
            names = new string[input.ReadUInt16()];
            int anchors = input.ReadUInt16(), tiles = input.ReadUInt16();
            for (int i = 0; i < names.Length; i++)
                names[i] = Encoding.UTF8.GetString(input.ReadBytes(input.ReadByte()));
            for (int i = 0; i < anchors; i++)
            {
                int map = input.ReadByte();
                var at = new WorldPoint(input.ReadSingle(), input.ReadSingle());
                int floor = input.ReadUInt16();
                if (map == scene) landings.Add((at, floor));
            }
            for (int i = 0; i < tiles; i++)
            {
                int map = input.ReadByte(), x = input.ReadInt16(), y = input.ReadInt16(), n = input.ReadUInt16();
                if (map == scene) directory.Add((x, y), (input.BaseStream.Position, n));
                input.BaseStream.Seek(n * 8L, SeekOrigin.Current);
            }
            if (input.BaseStream.Position != input.BaseStream.Length) throw new InvalidDataException("提示索引截断");
        }
        catch { input.Dispose(); throw; }
    }

    internal int Layer(WorldPoint? point)
    {
        if (point == null) return -1;
        int result = -1;
        foreach (var pair in landings)
            if (Math.Abs(pair.Point.X - point.Value.X) < .02 && pair.Point.DistanceTo(point.Value) < .02)
            {
                if (result >= 0 && result != pair.Floor) return -1;
                result = pair.Floor;
            }
        return result;
    }

    internal List<Item> Near(WorldPoint point, int floor, double radius)
    {
        List<Item> matches = [];
        if (floor < 0 || radius is < 0 or > 64) return matches;
        for (int x = (int)Math.Floor((point.X - radius) / 128); x <= Math.Floor((point.X + radius) / 128); x++)
        for (int y = (int)Math.Floor((point.Y - radius) / 128); y <= Math.Floor((point.Y + radius) / 128); y++)
        {
            var key = (x, y);
            if (!directory.TryGetValue(key, out var slot)) continue;
            if (!cache.TryGetValue(key, out var items))
            {
                if (cache.Count >= 16) cache.Remove(cache.Keys.First());
                input.BaseStream.Position = slot.Offset;
                items = new Item[slot.Count];
                for (int i = 0; i < items.Length; i++)
                {
                    var at = new WorldPoint(x * 128 + input.ReadUInt16() / 64d, y * 128 + input.ReadUInt16() / 64d);
                    int layer = input.ReadUInt16(), id = input.ReadUInt16();
                    items[i] = new(names[id & 32767], at, id > 32767, layer);
                }
                cache.Add(key, items);
            }
            foreach (var item in items)
                if (item.Floor == floor && item.Point.DistanceTo(point) <= radius) matches.Add(item);
        }
        return matches;
    }

    public void Dispose() => input.Dispose();
}
