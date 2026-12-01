using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SoulLink.Services;

internal enum BgiActiveTaskKind { Group, OneDragon }

internal sealed record BgiActiveTask(BgiActiveTaskKind Kind, string Name, string CurrentStep, string Identity);

public static partial class BgiDataCenter
{
    // Read a bounded snapshot on demand. The normal collector keeps its independent durable cursor.
    internal static BgiActiveTask? ResolvePublicActiveTask(string bgiExe, int processId, DateTime processStartUtc)
    {
        if (string.IsNullOrWhiteSpace(bgiExe) || processId <= 0 || processStartUtc == default) return null;
        var now = DateTime.Now;
        var processDay = processStartUtc.ToLocalTime().Date;
        if (processStartUtc > now.ToUniversalTime()) return null;
        const int maxBytes = 8 * 1024 * 1024;
        const int maxFiles = 2;
        int remaining = maxBytes;
        var snapshots = new List<(string Path, string Text, long Offset)>(maxFiles);
        bool hasBeginning = false;
        try
        {
            for (var day = now.Date; day >= processDay && day > now.Date.AddDays(-maxFiles); day = day.AddDays(-1))
            {
                string path = BgiDailyLogProbe.ExpectedPath(bgiExe, day);
                if (!File.Exists(path))
                {
                    // Once a newer file exists a missing intermediate day breaks the ordering.
                    if (snapshots.Count > 0) break;
                    continue;
                }

                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long size = file.Length;
                int count = (int)Math.Min(size, remaining);
                if (count == 0) continue;
                var bytes = new byte[count];
                long offset = size - count;
                file.Seek(offset, SeekOrigin.Begin);
                file.ReadExactly(bytes);
                // The writer may be between records. Do not return the earlier task from an incomplete tail.
                if (bytes[^1] != (byte)'\n') return null;
                int start = offset > 0 ? Array.IndexOf(bytes, (byte)'\n') + 1 : 0;
                if (offset > 0 && start == 0) return null;
                if (offset == 0 && bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)) start = Encoding.UTF8.Preamble.Length;
                snapshots.Add((path, Encoding.UTF8.GetString(bytes, start, count - start), offset + start));
                remaining -= count;
                hasBeginning = day == processDay && offset == 0;
                if (offset > 0 || remaining == 0) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        var resolver = new BgiPublicTaskLog(processId, processStartUtc, now, hasBeginning);
        for (int i = snapshots.Count - 1; i >= 0; i--)
        {
            var snapshot = snapshots[i];
            resolver.Read(new BgiLogBatch(snapshot.Text, snapshot.Path), snapshot.Path, snapshot.Offset);
        }
        return resolver.ActiveTask;
    }
}
