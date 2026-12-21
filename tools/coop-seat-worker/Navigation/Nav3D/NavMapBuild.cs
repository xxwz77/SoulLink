using System.Security.Cryptography;
using System.IO.Compression;
using System.Text.Json;

namespace SoulLink.CoopSeat;

// Build in a new folder to make scene comparisons reproducible. The SLM1
// input, original placements and any previously produced maps stay immutable.
internal static class NavMapBuild
{
    internal static int Run(string input, string destination)
    {
        using var source = File.OpenRead(Path.Combine(input, "source.bin"));
        using var placements = File.OpenRead(Path.Combine(input, "map", "placements.json.gz"));
        string geometry = Digest(source), sources = Digest(placements);
        var heightfield = ReadGroundSources(placements, source.Length);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("地图输出目录已存在，须使用独立目录。");
        Directory.CreateDirectory(Path.Combine(destination, "map"));
        using var mesh = New("map/exterior.slm");
        using var flags = New("exposure.bin");
        using var cuts = New("cuts.bin");
        var stats = NavSpaceMap.Build(source, mesh, flags, heightfield: heightfield, cuts: cuts);
        using var manifest = New("scene.json");
        var record = new
        {
            Version = 2, Raw = geometry, Placements = sources, Exterior = Digest(mesh), Cuts = Digest(cuts),
            Exposure = Digest(flags), ContactPolicy = "connected-shell-v1", Stats = stats
        };
        JsonSerializer.Serialize(manifest, record, NavOffline.Json);
        Console.WriteLine(JsonSerializer.Serialize(record, NavOffline.Json));
        return 0;

        FileStream New(string name) => new(Path.Combine(destination, name),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    }

    private static bool[] ReadGroundSources(Stream stream, long bytes)
    {
        if (bytes < 40 || (bytes - 4) % 36 != 0 || (bytes - 4) / 36 > 12_000_000)
            throw new InvalidDataException("原始三角面数量异常。");
        var mask = new bool[(bytes - 4) / 36];
        using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        using var rows = JsonDocument.Parse(gzip);
        int index = 0;
        foreach (var item in rows.RootElement.EnumerateArray())
        {
            int count = item.GetProperty("count").GetInt32();
            if (item.GetProperty("start").GetInt32() != index || count < 0 || count > mask.Length - index)
                throw new InvalidDataException("原始摆位范围不连续。");
            if (item.GetProperty("kind").GetString() == "heightfield")
                Array.Fill(mask, true, index, count);
            index += count;
        }
        if (index != mask.Length) throw new InvalidDataException("摆位没有覆盖所有原始面。");
        return mask;
    }

    internal static string Digest(Stream stream)
    {
        stream.Position = 0;
        string hash = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        return hash;
    }
}
