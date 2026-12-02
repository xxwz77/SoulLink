using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class RunMoraDays
{
    internal static DateTime LastDay(RunRecord run, string? currentRunId, long lastRecorded)
    {
        long end = run.EndAtMs ?? (currentRunId == run.RunId ? DateTimeOffset.Now.ToUnixTimeMilliseconds() : lastRecorded);
        return DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(lastRecorded, end)).LocalDateTime.Date;
    }

    // Keep receipt-day totals unchanged while supplying the complete income of a run that crosses midnight.
    internal static async Task<List<DailyMoraLedger.Bin>> LaterReceiptsAsync(string account, DateTime day)
    {
        var rows = new List<DailyMoraLedger.Bin>();
        var runs = await RunRecordStore.QueryRunDayAsync(account, day).ConfigureAwait(false);
        string? current = BgiLogCenter.CurrentRunForDisplay(AccountStateCenter.GetByUser(account))?.RunId;
        var runIds = runs.ToDictionary(run => run.RunId, run => LastDay(run, current, run.StartAtMs));
        var last = runIds.Values.DefaultIfEmpty(day).Max();
        for (var date = day.Date.AddDays(1); date <= last; date = date.AddDays(1))
        {
            var history = await DailyMoraLedger.QueryAnalysisAsync(account, date).ConfigureAwait(false);
            rows.AddRange(history.Bins.Where(row => runIds.TryGetValue(row.RunId, out var end) && date <= end));
        }
        return rows;
    }
}
