using System.Security.Cryptography;

namespace SoulLink.CoopSeat;

// Per-job, read-only inputs. Never resolve an assembly, script or executable
// from an editable directory. Built-in resources remain usable by offline tests.
internal sealed class ExecutionData : IDisposable
{
    private static readonly AsyncLocal<Job?> current = new();
    internal static bool HasMaps => current.Value?.MapData != null;
    internal static IMapFeatures? SharedMap(int layer)
    {
        if (SharedCompute.Current is not { } shared) return null;
        if (current.Value?.MapData is not { } data) return shared.Map(layer);
        if (layer != 256) return null;
        // Share a global matcher only when the authenticated coordinator's
        // packaged input is identical. No session path is sent to the coordinator.
        using var points = OpenMap(GlobalPoints);
        using var descriptors = OpenMap(GlobalDescriptors);
        return shared.TryGlobal(data.Files[GlobalPoints], data.Files[GlobalDescriptors]);
    }

    internal const string GlobalPoints = "Teyvat_0_256_SIFT.kp.bin";
    internal const string GlobalDescriptors = "Teyvat_0_256_SIFT.mat.png";

    internal static ExecutionData Bind(Job job)
    {
        if (job.ModuleScript == null && job.MatchImage != null) throw new InvalidDataException();
        if (job.ModuleScript != null && (job.ModuleScript.Length is 0 or > GuestDispatch.MaxScriptBytes ||
            job.MatchImage is not { Length: >= 33 and <= 131072 } ||
            !GuestDispatch.Accepts(GuestDispatch.Script, job) || job.RouteData is not { Count: > 0 }))
            throw new InvalidDataException("模块脚本或路线快照无效。");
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

    internal static bool HasCells => current.Value?.MapData?.Files.ContainsKey(MappedCells.Name) == true;

    internal static FileStream OpenMap(string original, long limit = 201326592)
    {
        var data = current.Value?.MapData;
        string path = original;
        string? digest = null;
        if (data != null)
        {
            var name = Path.GetFileName(original);
            if (!Path.IsPathFullyQualified(data.Directory) || data.Directory.StartsWith(@"\\") ||
                !data.Files.TryGetValue(name, out digest)) throw new InvalidDataException("未提供地图资源。");
            path = Path.Combine(data.Directory, name);
        }
        var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (file.Length <= 0 || file.Length > limit) throw new InvalidDataException("地图大小异常。");
            if (data != null && Convert.ToHexString(SHA256.HashData(file)) != digest)
                throw new InvalidDataException("地图资源已变化，请重新导入。");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static byte[] MapBytes(string original)
    {
        using var input = OpenMap(original);
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    public void Dispose() => current.Value = null;
}
