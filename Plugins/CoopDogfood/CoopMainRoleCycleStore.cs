using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopMainRoleCycleStore
{
    private sealed record Receipt(Guid Generation, DateOnly Cycle);
    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly Dictionary<string, Receipt> _receipts;

    internal CoopMainRoleCycleStore(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "coop-wait-room", "main-role-cycles.json");
        try
        {
            using var stream = File.OpenRead(_path);
            _receipts = JsonSerializer.Deserialize<Dictionary<string, Receipt>>(stream) ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            if (e is not (FileNotFoundException or DirectoryNotFoundException))
                ApplicationLog.Write("app", $"feature=coop_main_role_window phase=read_cycle error={e.GetType().Name}");
            _receipts = [];
        }
    }

    internal bool Confirmed(string key, CoopMainRoleWindow window, DateOnly cycle)
    {
        lock (_gate) return window.Generation != Guid.Empty && _receipts.GetValueOrDefault(key) == new Receipt(window.Generation, cycle);
    }

    internal void Record(string key, CoopMainRoleWindow window, DateOnly cycle)
    {
        if (window.Generation == Guid.Empty) return;
        var receipt = new Receipt(window.Generation, cycle);
        lock (_gate)
        {
            if (_receipts.GetValueOrDefault(key) == receipt) return;
            var changed = new Dictionary<string, Receipt>(_receipts) { [key] = receipt };
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, changed);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temp, _path, overwrite: true);
                _receipts[key] = receipt;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
