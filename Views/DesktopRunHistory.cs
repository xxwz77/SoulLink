using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

internal static class DesktopRunHistory
{
    internal sealed record Entry(string AccountId, string Caption, RunRecord Run)
    {
        public string StartTime => At(Run.StartAtMs).ToString("HH:mm:ss");
        public string Group => Run.GroupName;
        public string Status => Run.State == "Running" && At(Run.StartAtMs).Date < DateTime.Today ? "当时运行" : StatusText(Run.State);
        public string Duration => Run.DurMs > 0 ? TimeSpan.FromMilliseconds(Run.DurMs).ToString(@"h\:mm\:ss") : "—";
        public int Picks => Run.Picks;
        public string AccessibleName => $"{StartTime}，{Caption}，{Group}，{Status}";
    }

    internal static DateTime At(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime;

    internal static string StatusText(string status) => status switch
    {
        "Running" => "运行中",
        "Finished" => "已完成",
        "Failed" => "失败",
        "Interrupted" => "已中断",
        "Cancelled" or "Canceled" => "已取消",
        "Stopped" => "已停止",
        _ => status
    };

    internal static bool IsFailure(Entry entry) => entry.Run.State == "Failed";

    internal static async Task<Entry[]?> ReadDayAsync(Account[] accounts, DateTime day)
    {
        var sources = accounts.Where(account => !string.IsNullOrWhiteSpace(account.UserName))
            .DistinctBy(LanAgentLogs.RecordAccountFor, StringComparer.OrdinalIgnoreCase).ToArray();
        var snapshots = await Task.WhenAll(sources.Select(account =>
            RunRecordStore.QueryCalendarRunsAsync(LanAgentLogs.RecordAccountFor(account), day))).ConfigureAwait(false);
        if (snapshots.Any(snapshot => snapshot == null)) return null;
        return sources.SelectMany((account, index) =>
            {
                var current = day.Date == DateTime.Today ? BgiLogCenter.OverviewGroupLog(AccountStateCenter.Get(account.Id)) : null;
                return snapshots[index]!.Select(run => new Entry(account.Id, account.Caption, current?.ForDisplay(run) ?? run));
            })
            .OrderByDescending(entry => entry.Run.StartAtMs).ToArray();
    }

    internal static async Task<Dictionary<string, Dictionary<string, long>>> ReadPickedItemsAsync(Account[] accounts,
        DateTime day, CancellationToken cancellationToken)
    {
        var users = accounts.DistinctBy(LanAgentLogs.RecordAccountFor, StringComparer.OrdinalIgnoreCase)
            .Select(a => (a.Id, User: LanAgentLogs.RecordAccountFor(a))).ToArray();
        var byUser = await RunRecordStore.QueryPickedItemsAsync(users.Select(a => a.User).ToArray(), day,
            cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("当日拾取记录暂不可用");
        var items = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        foreach (var account in users)
            items[account.Id] = byUser.GetValueOrDefault(account.User) ?? new(StringComparer.Ordinal);
        return items;
    }

    internal static async Task<RunRecordStore.RunLogLine[]?> ReadLogAsync(Entry entry, int limit = 200,
        CancellationToken cancellationToken = default, RouteRecord? route = null, BgiLogLevel levels = BgiLogLevel.All)
    {
        if (levels == BgiLogLevel.None) return [];
        var run = entry.Run;
        string[] sources;
        if (route != null)
        {
            if (route.RunId != run.RunId || string.IsNullOrWhiteSpace(route.RouteId) ||
                string.IsNullOrWhiteSpace(route.SrcFile)) return [];
            sources = [route.SrcFile];
        }
        else
        {
            var routes = await RunRecordStore.QueryRoutesAsync(run.RunId, cancellationToken).ConfigureAwait(false);
            sources = new[] { run.SrcFileStart, run.SrcFileEnd }.Concat(routes.Select(item => item.SrcFile))
                .Where(file => !string.IsNullOrWhiteSpace(file)).Distinct(StringComparer.Ordinal).ToArray();
        }
        var lines = new List<RunRecordStore.RunLogLine>();
        foreach (var file in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!LanBgiLogName.TryParse(file, out var sourceDay, out _) || sourceDay.Year is < 2000 or > 2999) continue;
            var page = await RunRecordStore.ReadRunLogAsync(run.Account, run.RunId, route?.RouteId,
                sourceDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), file,
                new DateTimeOffset(sourceDay.AddDays(-1)).ToUnixTimeMilliseconds(),
                new DateTimeOffset(sourceDay.AddDays(2)).ToUnixTimeMilliseconds(), 0, limit, levels: levels).ConfigureAwait(false);
            if (page == null) return null;
            if (route != null) return page.Items.ToArray();
            lines.AddRange(page.Items);
        }
        return lines.OrderBy(line => line.tsMs).ThenBy(line => line.srcFile, StringComparer.Ordinal)
            .ThenBy(line => line.lineNo).Take(limit).ToArray();
    }

    internal static string FormatLog(IEnumerable<RunRecordStore.RunLogLine> lines)
        => string.Join(Environment.NewLine, lines.Select(line =>
            $"{At(line.tsMs):HH:mm:ss}    " + (line.text.Length == 0 ? $"（{line.detail}）" :
                line.status == "truncated" ? line.text + $"  （{line.detail}）" : line.text)));
}
