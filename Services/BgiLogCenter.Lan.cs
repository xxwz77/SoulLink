using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace SoulLink.Services;

public static partial class BgiLogCenter
{
    private static bool SwitchLogSource(Entry entry, bool lan)
    {
        if (!FinishPendingIngest(ref entry.PendingIngest) || !FinishPendingIngest(ref entry.Backfill.PendingIngest))
            return false;

        StopWatcher(entry);
        if (entry.LanSource) RunRecordCollector.ResetAccountSource(entry.RecordAccount);
        lock (Sync)
        {
            entry.LanSource = lan;
            entry.SourceUtcOffset = null;
            entry.BgiExe = "";
            entry.BgiPid = 0;
            entry.BgiProcessStart = DateTime.MinValue;
            entry.ProcessObserved = false;
            entry.TeaBagVersion = null;
            entry.MissingPath = "";
            entry.Error = "";
            entry.Backfill = new BackfillState();
            entry.DisplaySourceChangedAt = DateTime.Now;
            entry.InvalidateAutomationSource();
            entry.ClearCurrentGroup();
            entry.ResetForNewFile("");
        }
        return true;
    }

    private static bool StepLan(Entry entry, string user, bool includeBackfill, int liveSliceBytes)
    {
        if (!FinishPendingIngest(ref entry.PendingIngest)) return false;
        bool changed = false;
        if (!string.Equals(entry.UserName, user, StringComparison.OrdinalIgnoreCase))
        {
            if (!SwitchLogSource(entry, true)) return false;
            lock (Sync) entry.UserName = user;
            changed = true;
        }

        var snapshot = LanAgentLogs.Snapshot(entry.AccountId);
        var latest = snapshot.Files.LastOrDefault();
        if (latest == null)
        {
            lock (Sync)
            {
                const string waiting = "等待局域网代理同步日志";
                if (entry.Error == waiting) return changed;
                if (entry.LogFile.Length > 0)
                {
                    entry.ClearCurrentGroup();
                    entry.ResetForNewFile("");
                    entry.SourceUtcOffset = null;
                }
                entry.Error = waiting;
                entry.Version++;
            }
            return true;
        }

        if (!string.Equals(entry.LogFile, latest.Path, StringComparison.OrdinalIgnoreCase))
        {
            if (!FinishPendingIngest(ref entry.Backfill.PendingIngest)) return changed;
            var previous = snapshot.Files.FirstOrDefault(file =>
                string.Equals(file.Path, entry.LogFile, StringComparison.OrdinalIgnoreCase));
            if (previous != null && previous.Length > entry.Cursor)
                return Pump(entry, new FileInfo(previous.Path), previous.Length, liveSliceBytes) || changed;

            lock (Sync)
            {
                entry.ClearCurrentGroup();
                entry.ResetForNewFile(latest.Path);
                entry.SourceUtcOffset = latest.UtcOffset;
                entry.Today.Day = latest.Day;
                entry.Error = "";
            }
            changed = true;
        }

        // LAN writes publish committed lengths themselves. Existing TickHub ownership keeps
        // parsing and backfill off the network handler and needs no watcher for the cache.
        if (latest.Length > entry.Cursor || entry.NotifyFileChanged)
            changed |= Pump(entry, new FileInfo(latest.Path), latest.Length, liveSliceBytes);
        RefreshLanHistory(entry, snapshot, latest);
        if (includeBackfill) PumpBackfill(entry, "");
        return changed;
    }

    private static void RefreshLanHistory(Entry entry, LanAgentLogs.LogSnapshot snapshot, LanAgentLogs.LogFile latest)
    {
        var state = entry.Backfill;
        if (ReferenceEquals(state.LastLanSnapshot, snapshot)) return;
        state.LastLanSnapshot = snapshot;
        state.Initialized = true;
        state.LanFiles = new Dictionary<string, LanAgentLogs.LogFile>(StringComparer.OrdinalIgnoreCase);

        if (state.FileIndex > 0)
        {
            state.Pending.RemoveRange(0, state.FileIndex);
            state.FileIndex = 0;
        }

        int days = Math.Clamp(App.Config?.Settings?.BgiBackfillDays ?? 7, 1, 60);
        var sourceToday = DateTimeOffset.UtcNow.ToOffset(latest.UtcOffset).Date;
        var cutoff = sourceToday.AddDays(-(days - 1));
        QueueDogfoodRepair(entry, snapshot.Files.Where(file => file.Day >= cutoff)
            .Select(file => new DogfoodRepairFile(file.Path, file.UtcOffset, file.Length)));
        foreach (var file in snapshot.Files)
        {
            if (file.Day < cutoff || string.Equals(file.Path, latest.Path, StringComparison.OrdinalIgnoreCase)) continue;
            state.LanFiles.Add(file.Path, file);
            if (state.LanQueuedLengths.TryGetValue(file.Path, out long knownLength) && knownLength >= file.Length) continue;
            state.LanQueuedLengths[file.Path] = file.Length;
            if (!state.Pending.Contains(file.Path, StringComparer.OrdinalIgnoreCase)) state.Pending.Add(file.Path);
        }

        foreach (var path in state.LanQueuedLengths.Keys.Where(path => !state.LanFiles.ContainsKey(path)).ToArray())
            state.LanQueuedLengths.Remove(path);
    }
}
