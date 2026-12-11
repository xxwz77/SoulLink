using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SoulLink.Services;

internal static class CoopModuleActivity
{
    private const string Marker = " [coop-dogfood] ";
    private const int MaxTailBytes = 256 * 1024;
    private sealed record Entry(string AccountId, Guid? Role, string Action, string Result, string? Reason);
    internal sealed record Item(DateTimeOffset At, string Action, string Result, string? Reason);

    internal static void Write(string? accountId, Guid? role, string action, string result, string? reason = null) =>
        Write(accountId, role, action, result, reason, null);

    internal static void Write(string? accountId, Guid? role, string action, string result, string? reason, int? sessionId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return;
        int? id = sessionId ?? AccountStateCenter.Get(accountId)?.SessionId;
        ApplicationLog.Write("app", Marker + JsonSerializer.Serialize(new Entry(accountId, role, action, result, reason)),
            id is > 0 ? "session-" + id.Value.ToString(CultureInfo.InvariantCulture) : null);
    }

    internal static Item[] Read(string accountId, CancellationToken ct)
    {
        var items = new List<Item>();
        string root = ApplicationLog.RootDirectory;
        if (!PlainDirectory(root)) return [];
        for (int day = 0; day < 7; day++)
        {
            ct.ThrowIfCancellationRequested();
            string folder = Path.Combine(root, DateTime.Today.AddDays(-day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (!PlainDirectory(folder)) continue;
            foreach (string category in new[] { folder, Path.Combine(folder, "主程序"), Path.Combine(folder, "Application") })
            {
                if (!PlainDirectory(category)) continue;
                foreach (string file in Directory.EnumerateFiles(category, "SoulLink.app*.log*"))
                {
                    ct.ThrowIfCancellationRequested();
                    string name = Path.GetFileName(file);
                    if (name is not ("SoulLink.app.log" or "SoulLink.app.log.old") &&
                        !(name.StartsWith("SoulLink.app.session-", StringComparison.Ordinal) &&
                        (name.EndsWith(".log", StringComparison.Ordinal) || name.EndsWith(".log.old", StringComparison.Ordinal)))) continue;
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    ReadTail(file, accountId, items, ct);
                }
            }
            if (items.Count >= 100) break;
        }
        return items.OrderByDescending(item => item.At).Take(100).ToArray();
    }

    private static void ReadTail(string file, string accountId, List<Item> items, CancellationToken ct)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Position = Math.Max(0, stream.Length - MaxTailBytes);
            bool partial = stream.Position != 0;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            if (partial) reader.ReadLine();
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                int marker = line.IndexOf(Marker, StringComparison.Ordinal);
                if (marker < 30 || line.Length > 4096 || !DateTimeOffset.TryParseExact(line.AsSpan(0, 30),
                    "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<Entry>(line.AsSpan(marker + Marker.Length).ToString());
                    if (entry?.AccountId == accountId && !string.IsNullOrWhiteSpace(entry.Action) && !string.IsNullOrWhiteSpace(entry.Result))
                        items.Add(new(time, entry.Action, entry.Result, entry.Reason));
                }
                catch (JsonException) { }
            }
        }
        catch (FileNotFoundException) { }
    }

    private static bool PlainDirectory(string path) => Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
}
