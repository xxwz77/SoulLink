using System.Security.Cryptography;

namespace SoulLink.CoopSeat;

// Per-job, read-only inputs. Never resolve an assembly, script or executable
// from an editable directory. Built-in resources remain usable by offline tests.
internal sealed class ExecutionData : IDisposable
{
    private static readonly AsyncLocal<Job?> current = new();
    internal static bool HasMaps => current.Value?.MapData != null;
    internal static IMapFeatures? SharedMap(int layer) => HasMaps ? null : SharedCompute.Current?.Map(layer);

    internal static ExecutionData Bind(Job job)
    {
        if (current.Value != null || job.RouteData?.Any(p => p.Key != Path.GetFileName(p.Key) ||
            !p.Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || p.Value.Length is 0 or > Job.FileLimit) == true)
            throw new InvalidDataException("会话路线数据无效。");
        current.Value = job;
        return new();
    }

    internal static string PotPath(string root, string id)
    {
        string folder = Path.Combine(root, "Assets", "routes");
        if (current.Value?.RouteData is not { } routes) return PotRoutes.Resolve(folder, id);
        return Path.Combine(folder, routes.Keys.Single(k => k.StartsWith(id, StringComparison.Ordinal)));
    }

    internal static byte[]? Route(string path)
    {
        if (current.Value?.RouteData is not { } routes) return null;
        return routes.TryGetValue(Path.GetFileName(path), out var data) ? data
            : throw new InvalidDataException("缺少本次任务的路线文件。");
    }

    internal static byte[] MapBytes(string original)
    {
        if (current.Value?.MapData is not { } data) return File.ReadAllBytes(original);
        var name = Path.GetFileName(original);
        if (!Path.IsPathFullyQualified(data.Directory) || data.Directory.StartsWith(@"\\") ||
            !data.Files.TryGetValue(name, out var digest)) throw new InvalidDataException("未提供地图资源。");
        var path = Path.Combine(data.Directory, name);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 201326592) throw new InvalidDataException("地图大小异常。");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != digest)
            throw new InvalidDataException("地图资源已变化，请重新导入。");
        return bytes;
    }

    public void Dispose() => current.Value = null;
}
