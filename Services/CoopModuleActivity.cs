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
    private static readonly JsonSerializerOptions LogFormat = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
    private const int MaxTailBytes = 256 * 1024;
    private sealed record Entry(string AccountId, Guid? Role, string Action, string Result, string? Reason);
    internal sealed record Item(DateTimeOffset At, string Action, string Result, string? Reason);

    internal static void Write(string? accountId, Guid? role, string action, string result, string? reason = null) =>
        Write(accountId, role, action, result, reason, null);

    internal static void Write(string? accountId, Guid? role, string action, string result, string? reason, int? sessionId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return;
        int? id = sessionId ?? AccountStateCenter.Get(accountId)?.SessionId;
        ApplicationLog.Write("app", Marker + JsonSerializer.Serialize(new Entry(accountId, role, action, result, reason), LogFormat),
            id is > 0 ? "session-" + id.Value.ToString(CultureInfo.InvariantCulture) : null);
    }

    internal static Item[] Read(string accountId, CancellationToken ct)
    {
        var items = new List<Item>();
        Visit(ApplicationLog.RootDirectory, ct, MaxTailBytes, () => items.Count >= 100,
            (time, entry, _) =>
            {
                if (entry.AccountId == accountId) items.Add(new(time, entry.Action, entry.Result, entry.Reason));
            });
        return items.OrderByDescending(item => item.At).Take(100).ToArray();
    }

    internal sealed record GuestStop(string AccountId, DateTimeOffset Dispatch, DateTimeOffset ClosedAt);

    internal static IEnumerable<GuestStop> ReadGuestStops(string root, HashSet<string> accounts, CancellationToken ct)
    {
        const string prefix = "车次标识 ";
        var events = new List<(string Account, Guid Seat, Guid Ride, string Session, DateTimeOffset At, bool Closed)>();
        Visit(root, ct, int.MaxValue, () => false, (time, entry, session) =>
        {
            bool closed = entry.Action == "占位后关闭 BetterGI" && entry.Result == "已关闭";
            if (!closed && (entry.Action != "发车执行" || entry.Result != "已请求启动 BetterGI")) return;
            if (!accounts.Contains(entry.AccountId) || entry.Role is not { } seat || seat == Guid.Empty ||
                entry.Reason?.StartsWith(prefix, StringComparison.Ordinal) != true ||
                !Guid.TryParseExact(entry.Reason.AsSpan(prefix.Length), "N", out var ride) || ride == Guid.Empty) return;
            events.Add((entry.AccountId, seat, ride, session, time, closed));
        });
        foreach (var trip in events.GroupBy(e => (e.Account, e.Seat, e.Ride, e.Session)))
        {
            if (trip.Count() != 2 || trip.Count(e => e.Closed) != 1) continue;
            var start = trip.Single(e => !e.Closed).At;
            var end = trip.Single(e => e.Closed).At;
            if (end > start && end - start <= TimeSpan.FromHours(3))
                yield return new(trip.Key.Account, start, end);
        }
    }

    private static void Visit(string root, CancellationToken ct, int maxBytes, Func<bool> done,
        Action<DateTimeOffset, Entry, string> visit)
    {
        if (!PlainDirectory(root)) return;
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
                    ReadEntries(file, name.EndsWith(".old", StringComparison.Ordinal) ? name[..^4] : name, maxBytes, ct, visit);
                }
            }
            if (done()) break;
        }
    }

    private static void ReadEntries(string file, string session, int maxBytes, CancellationToken ct,
        Action<DateTimeOffset, Entry, string> visit)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Position = Math.Max(0, stream.Length - maxBytes);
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
                    if (entry != null && !string.IsNullOrEmpty(entry.AccountId) &&
                        !string.IsNullOrWhiteSpace(entry.Action) && !string.IsNullOrWhiteSpace(entry.Result))
                        visit(time, entry, session);
                }
                catch (JsonException) { }
            }
        }
        catch (FileNotFoundException) { }
    }

    private static bool PlainDirectory(string path) => Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
}
