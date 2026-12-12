using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace SoulLink.Services;

internal sealed class CoopMainRoleManualStops(string dataDirectory)
{
    private sealed record Stop(Guid Generation, DateOnly Cycle);
    private readonly Lock _gate = new();
    private readonly string _path = Path.Combine(dataDirectory, "coop-wait-room", "main-role-manual-stops.json");
    private Dictionary<string, Stop>? _stops;

    internal bool Contains(string binding, CoopMainRoleWindow window, DateTime localTime)
    {
        lock (_gate)
            return Read().GetValueOrDefault(binding) == new Stop(window.Generation, window.Cycle(localTime));
    }

    internal void Record(string binding, CoopMainRoleWindow window, DateTime localTime)
    {
        var stop = new Stop(window.Generation, window.Cycle(localTime));
        lock (_gate)
        {
            var current = Read();
            if (current.GetValueOrDefault(binding) == stop) return;
            var updated = new Dictionary<string, Stop>(current) { [binding] = stop };
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, updated);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, _path, overwrite: true);
                _stops = updated;
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private Dictionary<string, Stop> Read()
    {
        if (_stops != null) return _stops;
        try
        {
            using var stream = File.OpenRead(_path);
            return _stops = JsonSerializer.Deserialize<Dictionary<string, Stop>>(stream)
                ?? throw new InvalidDataException("无法读取大号分时排程的手动下线记录。");
        }
        catch (FileNotFoundException) { return _stops = []; }
        catch (DirectoryNotFoundException) { return _stops = []; }
    }
}
