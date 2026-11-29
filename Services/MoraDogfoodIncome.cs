using System;
using System.Collections.Generic;
using System.Linq;

namespace SoulLink.Services;

internal static class MoraDogfoodIncome
{
    internal static Dictionary<int, (RunRecordStore.LedgerWindow Run, RunRecordStore.LedgerWindow? Route)> Match(
        IReadOnlyList<DailyMoraLedger.Entry> entries, List<RunRecordStore.LedgerWindow> windows, long lo, long hi)
    {
        var runs = windows.Where(window => window.RouteId.Length == 0).ToArray();
        var children = windows.Where(window => window.RouteId.Length > 0 && !window.IsOpen).ToLookup(window => window.RunId);
        var candidates = new Dictionary<string, List<(int Index, RunRecordStore.LedgerWindow Run,
            RunRecordStore.LedgerWindow? Route, bool ExtraScript)>>();
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!entry.CanAttribute || entry.Action != "宝箱奖励" || entry.Amount is null or <= 0) continue;
            long resolution = entry.HasSeconds ? 1000 : 60_000;
            long from = entry.Minute - entry.Minute % resolution, until = from + resolution;
            var hits = runs.Where(window => window.Start < until && window.End > from).Take(2).ToArray();
            if (hits.Length != 1) continue;
            var run = hits[0];
            if (run.IsOpen || run.Start > from || run.End < until || !run.GroupName.Contains("狗粮", StringComparison.Ordinal)) continue;
            var routes = children[run.RunId].Where(window => window.Kind == "route"
                && window.Start < until && window.End > from).Take(2).ToArray();
            var route = routes.Length == 1 && routes[0].Start <= from && routes[0].End >= until ? routes[0] : null;
            var scripts = children[run.RunId].Where(window => window.Kind == "script"
                && window.Start < until && window.End > from).ToArray();
            bool extra = run.GroupName.Contains("额外狗粮", StringComparison.Ordinal)
                && scripts.Length > 0 && scripts.Min(window => window.Start) <= from && scripts.Max(window => window.End) >= until
                && scripts.All(window => window.RouteName.Contains("【额外】", StringComparison.Ordinal));
            // A logged second can straddle two qualifying scripts. Retain the confirmed group in that case.
            if (extra && scripts.Length == 1) route ??= scripts[0];
            if (!candidates.TryGetValue(run.RunId, out var items)) candidates[run.RunId] = items = new();
            items.Add((i, run, route, extra));
        }

        var links = new Dictionary<int, (RunRecordStore.LedgerWindow, RunRecordStore.LedgerWindow?)>();
        foreach (var items in candidates.Values)
        {
            var run = items[0].Run;
            // A complete named artifact run's logged Mora corroborates the sum of the ledger receipts.
            bool totalConfirmed = run.DogfoodMora > 0 && run.Start >= lo && run.End <= hi
                && run.DogfoodMora == items.Sum(item => entries[item.Index].Amount!.Value);
            foreach (var item in items)
                if (totalConfirmed || item.ExtraScript) links.Add(item.Index, (item.Run, item.Route));
        }
        return links;
    }
}
