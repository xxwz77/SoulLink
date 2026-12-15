using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using SoulLink.CoopSeat;

namespace SoulLink.Plugins.ExecutorMaps;

// Import only the feature records, descriptors and teleport catalogue.
// Neither executable files nor plug-in supplied paths are accepted.
internal static class MapLibrary
{
    internal const string Catalog = "GameTask/AutoTrackPath/Assets/tp.json";
    internal const string Tiles = "Assets/Map/Teyvat/";
    internal static string[] Names => [Catalog, .. new[] { 256, 2048 }.SelectMany(size =>
        new[] { ".kp.bin", ".mat.png" }.Select(suffix => Tiles + "Teyvat_0_" + size + "_SIFT" + suffix))];
    internal sealed record Copy(string Directory, Dictionary<string, string> Files);

    internal static Copy Import(string data, string source, CancellationToken token)
    {
        var root = ExecutorFiles.Folder(data, "地图资源", "地图文件");
        var hashes = new Dictionary<string,string>();
        var stage = Path.Combine(root, ".import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var name in Names)
            {
                token.ThrowIfCancellationRequested();
                var input = Path.GetFullPath(source);
                foreach (var part in name.Split('/'))
                {
                    input = Path.Combine(input, part);
                    ExecutorFiles.Local(input);
                }
                var target = Path.Combine(stage, Path.GetFileName(name));
                using var file = File.Open(input, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length <= 0 || file.Length > (name == Catalog ? 16 : 192) * 1024L * 1024)
                    throw new InvalidDataException("BGI 地图文件大小异常。");
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.CopyTo(output);
                file.Position = 0;
                hashes.Add(Path.GetFileName(name), Convert.ToHexString(SHA256.HashData(file)));
            }
            Validate(stage);
            using var patch = typeof(MapLibrary).Assembly.GetManifestResourceStream("PotsMinimap.zip")
                ?? throw new InvalidDataException("缺少地形补丁。");
            using (var output = File.Create(Path.Combine(stage, "PotsMinimap.zip"))) patch.CopyTo(output);
            hashes.Add("PotsMinimap.zip", Digest(Path.Combine(stage, "PotsMinimap.zip")));
            var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(hashes)));
            var folder = Path.Combine(root, version);
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(folder)) Directory.Move(stage, folder);
            var result = new Copy(folder, hashes);
            Check(result);
            return result;
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                foreach (var name in Names.Select(Path.GetFileName).Append("PotsMinimap.zip"))
                    File.Delete(Path.Combine(stage, name!));
                Directory.Delete(stage);
            }
        }
    }

    internal static void Check(Copy copy)
    {
        ExecutorFiles.Local(copy.Directory);
        foreach (var name in Names.Select(Path.GetFileName).Append("PotsMinimap.zip"))
        {
            var path = Path.Combine(copy.Directory, name!);
            ExecutorFiles.Local(path);
            if (!copy.Files.TryGetValue(name!, out var hash) || hash != Digest(path))
                throw new InvalidDataException("地图文件已变化，请重新导入。");
        }
    }

    private static string Digest(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static void Validate(string path)
    {
        using var file = File.OpenRead(Path.Combine(path, "tp.json"));
        using var doc = JsonDocument.Parse(file,new JsonDocumentOptions { AllowDuplicateProperties = false });
        var points = doc.RootElement.GetProperty("data").EnumerateArray()
            .Single(map => map.GetProperty("mapName").GetString() == "Teyvat").GetProperty("points");
        if (points.GetArrayLength() is 0 or > 100000) throw new InvalidDataException("传送点目录无效。");
        foreach (var p in points.EnumerateArray())
            foreach (var key in new[] { "position", "tranPosition" })
                if (!double.IsFinite(p.GetProperty(key)[0].GetDouble()) || !double.IsFinite(p.GetProperty(key)[2].GetDouble()))
                    throw new InvalidDataException("传送点坐标无效。");
        Span<byte> header = stackalloc byte[26];
        foreach (var size in new[] { 256, 2048 })
        {
            var name = Path.Combine(path, $"Teyvat_0_{size}_SIFT");
            var length = new FileInfo(name + ".kp.bin").Length;
            using var image = File.OpenRead(name + ".mat.png");
            image.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0x89504e470d0a1a0aUL ||
                !header[12..16].SequenceEqual("IHDR"u8) || BinaryPrimitives.ReadInt32BigEndian(header[16..]) != 128 ||
                BinaryPrimitives.ReadInt32BigEndian(header[20..]) * 28L != length || header[24] != 8 || header[25] != 0)
                throw new InvalidDataException("地图特征点和描述子不匹配。");
        }
    }
}
