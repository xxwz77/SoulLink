using System.IO;
using System.Text.Json;

namespace SoulLink.Plugins.Gathering;

internal sealed class GatheringStore(string path, long maximumBytes = GatheringStore.MaximumConfigurationBytes,
    string? accountId = null, Func<string,string>? import = null)
{
    internal const long MaximumConfigurationBytes = 320L * 1024 * 1024;
    private static readonly object WriteGate = new();

    internal GatheringPlan[] Read()
    {
        try
        {
            if (accountId != null) SoulLink.CoopSeat.ExecutorFiles.Local(path);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > maximumBytes) throw new InvalidDataException("采集任务配置超过大小限制。");
            var plans = JsonSerializer.Deserialize<GatheringPlan[]>(input);
            if (plans == null || plans.Any(item => item == null || accountId != null && item.AccountId != accountId) ||
                plans.Select(item => item.Id).Distinct().Count() != plans.Length)
                throw new InvalidDataException("无法核实采集任务配置。");
            return plans.Select(plan => plan.Validate()).ToArray();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return []; }
    }

    private GatheringPlan Import(GatheringPlan plan)
    {
        var valid = plan.Validate();
        if (accountId != null && valid.AccountId != accountId) throw new InvalidDataException("采集任务不属于当前会话。");
        return import == null ? valid : valid with { RoutePath = import(valid.RoutePath) };
    }

    internal GatheringPlan Save(GatheringPlan requested) => Change(plans =>
    {
        var valid = Import(requested);
        int index = plans.FindIndex(plan => plan.Id == valid.Id);
        var current = index < 0 ? null : plans[index];
        var saved = valid with { LastCompletedAt = current != null && current.SameRoute(valid) ? current.LastCompletedAt : null };
        if (index >= 0) plans[index] = saved;
        else plans.Add(saved);
        return (saved, true);
    });

    internal (int Added, int Skipped) AddRoutes(string account, string uid, decimal hours, IReadOnlyList<string> files) =>
        Change(plans =>
        {
            var existing = plans.Where(plan => plan.AccountId == account && plan.Uid == uid)
                .Select(plan => plan.RoutePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int added = 0;
            foreach (string file in files)
            {
                string name = Path.GetFileNameWithoutExtension(file);
                var plan = Import(new GatheringPlan(Guid.NewGuid(), name[..Math.Min(name.Length, 80)], account, uid, file, hours));
                if (!existing.Add(plan.RoutePath)) continue;
                plans.Add(plan);
                added++;
            }
            return ((added, files.Count - added), added > 0);
        });

    internal bool Remove(Guid id) => Change(plans =>
    {
        bool removed = plans.RemoveAll(plan => plan.Id == id) != 0;
        return (removed, removed);
    });

    internal bool Complete(GatheringPlan dispatched, DateTimeOffset now) => Change(plans =>
    {
        int index = plans.FindIndex(plan => plan.Id == dispatched.Id);
        if (index < 0 || !plans[index].SameRoute(dispatched)) return (false, false);
        var current = plans[index];
        if (current.LastCompletedAt >= now) return (true, false);
        plans[index] = current with { LastCompletedAt = now };
        return (true, true);
    });

    private T Change<T>(Func<List<GatheringPlan>, (T Result, bool Write)> change)
    {
        lock (WriteGate) return ChangeLocked(change);
    }

    private T ChangeLocked<T>(Func<List<GatheringPlan>, (T Result, bool Write)> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = OpenWriteLock();
        var plans = Read().ToList();
        var (result, write) = change(plans);
        if (!write) return result;

        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var json = new Utf8JsonWriter(output);
                json.WriteStartArray();
                foreach (var plan in plans)
                {
                    JsonSerializer.Serialize(json, plan);
                    if (json.BytesCommitted + json.BytesPending >= maximumBytes)
                        throw new InvalidDataException("采集任务配置超过大小限制，已保留原配置。");
                }
                json.WriteEndArray();
                json.Flush();
                output.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
            return result;
        }
        finally { File.Delete(pending); }
    }

    private FileStream OpenWriteLock()
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when (attempt < 20 && (error.HResult & 0xffff) is 32 or 33)
            { Thread.Sleep(35); }
        }
    }
}
