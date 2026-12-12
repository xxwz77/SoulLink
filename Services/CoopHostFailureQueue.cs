using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using SoulLink.CoopDogfood.Native;

namespace SoulLink.Services;

internal sealed class CoopHostFailureQueue(string dataDirectory, TimeProvider clock)
{
    internal sealed record Evidence(CoopMainOnlineKey Binding, string LocalAccountId, string HostUid,
        Guid Ride, Guid Execution, Guid Lease, DateTimeOffset StartedAt, string Reason)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long Sequence { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public LocalRole? ReportingRole { get; init; }

        internal bool Matches(CoopPresenceRide ride) =>
            Ride == ride.Ride && Execution == ride.Execution && Lease == ride.Lease;
    }

    private readonly Lock _gate = new();
    private readonly string _path = Path.Combine(dataDirectory, "coop-wait-room", "host-failure-retries.json");
    // Keep the older file readable when an earlier desktop build is restored.
    private readonly string _prohibitionPath = Path.Combine(dataDirectory, "coop-wait-room", "role-failure-retries.json");
    private readonly Dictionary<string, List<Evidence>> _pending = [];

    internal Evidence[] Pending(CoopMainOnlineKey binding, string accountId, string hostUid, bool prohibition = false)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            return Read(prohibition ? _prohibitionPath : _path).Where(item => item.Binding == binding && item.LocalAccountId == accountId &&
                item.HostUid == hostUid && InRetryWindow(item, now)).ToArray();
        }
    }

    internal bool Record(Evidence evidence, Func<bool> authorized)
    {
        lock (_gate)
        {
            if (!Valid(evidence) || !authorized()) return false;
            var now = clock.GetUtcNow();
            if (!InRetryWindow(evidence, now)) return false;
            string path = PathFor(evidence);
            var current = Read(path);
            if (current.Any(item => item.Binding == evidence.Binding && item.LocalAccountId == evidence.LocalAccountId &&
                item.HostUid == evidence.HostUid && item.Ride == evidence.Ride && item.Execution == evidence.Execution &&
                item.Lease == evidence.Lease && item.ReportingRole == evidence.ReportingRole)) return true;
            if (!authorized()) return false;
            var next = current.Where(item => InRetryWindow(item, now)).ToList();
            next.Add(evidence);
            Write(path, next);
            return true;
        }
    }

    internal void Acknowledge(Evidence evidence)
    {
        lock (_gate)
        {
            string path = PathFor(evidence);
            var current = Read(path);
            if (current.Contains(evidence)) Write(path, current.Where(item => item != evidence).ToList());
        }
    }

    private static bool InRetryWindow(Evidence item, DateTimeOffset now) =>
        item.StartedAt <= now && now - item.StartedAt < CoopGameSeatLedger.OutcomeEvidenceWindow;

    private static bool Valid(Evidence item) => item.Binding.IsValid && !string.IsNullOrWhiteSpace(item.LocalAccountId) &&
        item.HostUid is { Length: >= 9 and <= 10 } uid && uid[0] != '0' && uid.All(char.IsAsciiDigit) &&
        item.Ride != Guid.Empty && item.Execution != Guid.Empty && item.Lease != Guid.Empty && item.StartedAt != default &&
        (item.Reason == "coop-prohibited" ? item.Sequence > 0 && item.ReportingRole is LocalRole.Main or LocalRole.Alternate :
            item.Reason is "group-failed" or "script-failed" && item.Sequence == 0 && item.ReportingRole == null);

    private string PathFor(Evidence item) => item.Reason == "coop-prohibited" ? _prohibitionPath : _path;

    private List<Evidence> Read(string path)
    {
        if (_pending.TryGetValue(path, out var pending)) return pending;
        try
        {
            using var stream = File.OpenRead(path);
            var read = JsonSerializer.Deserialize<List<Evidence>>(stream);
            if (read == null || read.Any(item => item == null || !Valid(item) || PathFor(item) != path))
                throw new InvalidDataException("联机狗粮的炸车补报记录无效。");
            return _pending[path] = read;
        }
        catch (FileNotFoundException) { return _pending[path] = []; }
        catch (DirectoryNotFoundException) { return _pending[path] = []; }
    }

    private void Write(string path, List<Evidence> updated)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, updated);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            _pending[path] = updated;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
