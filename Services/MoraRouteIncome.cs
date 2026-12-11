using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

/// <summary>Incrementally links recent Mora ledger entries to closed BGI route executions.</summary>
internal static class MoraRouteIncome
{
    private const int BatchSize = 128;
    private const int MaxBatchesPerPull = 32;
    private const long MinuteMs = 60_000;
    private const long JarAmount = 150;
    private const string JarAction = "其他";

    private sealed record Entry(long RowId, long Time, long Amount, bool JarCandidate, bool PreciseTime)
    {
        private long Precision => !PreciseTime ? MinuteMs : JarCandidate ? 1 : 1000;
        internal long WindowStart => Time - Time % Precision;
        internal long WindowEnd => WindowStart + Precision;
    }
    private sealed record Match(Entry Entry, RunRecordStore.LedgerWindow? Route);

    internal sealed record KillMatch(RunRecordStore.LedgerWindow? Route, string Confidence, string Mark,
        IReadOnlyList<string> PossibleRoutes)
    {
        internal static readonly KillMatch None = new(null, "none", "", []);
    }

    internal sealed class KillRouteMatcher
    {
        private const long LegacyInitialLandingMs = 15_000;
        private enum Kind { MissingEvidence, InheritedTracking, Tracking, Combat, ContinuationTransfer,
            ArchivedCompletion, InheritedTransfer, Transfer }
        private sealed record Range(RunRecordStore.LedgerWindow Route, long Start, long End, Kind Kind);
        private sealed record Handoff(long Start, long End, Kind Kind);
        private sealed class HandoffWindowIndex(RunRecordStore.LedgerWindow[] windows)
        {
            private readonly long[] _latestEnds = IndexEnds(windows, window => window.End);

            internal bool HasConflict(RunRecordStore.LedgerWindow previous, RunRecordStore.LedgerWindow? next, long end)
            {
                for (int i = FirstEndingAfter(_latestEnds, previous.End); i < windows.Length && windows[i].Start < end; i++)
                {
                    var window = windows[i];
                    if (window.End <= previous.End) continue;
                    if (window.RouteId.Length == 0 && window.RunId != previous.RunId) return true;
                    if (window.RunId == previous.RunId && window.Kind == previous.Kind &&
                        window.RouteId != previous.RouteId && window.RouteId != next?.RouteId) return true;
                }
                return false;
            }
        }

        private readonly record struct HandoffWindows(HandoffWindowIndex Runs, HandoffWindowIndex Siblings)
        {
            internal bool IsUnique(RunRecordStore.LedgerWindow previous, RunRecordStore.LedgerWindow? next, long end)
                => !Runs.HasConflict(previous, next, end) && !Siblings.HasConflict(previous, next, end);
        }

        private readonly Dictionary<string, List<Range>> _ranges = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long[]> _latestEnds = new(StringComparer.Ordinal);

        internal static async Task<KillRouteMatcher> CreateAsync(string account, List<RunRecordStore.LedgerWindow> windows)
        {
            var routes = windows.Where(window => window.Kind is "route" or "cd_line").ToArray();
            var evidence = routes.Length == 0 ? null
                : await RunRecordStore.QueryRouteCombatAsync(account, routes).ConfigureAwait(false);
            var matcher = new KillRouteMatcher();
            // The store returns start-ordered windows. Keep run windows separate so a long run
            // cannot keep unrelated, already-closed route windows in each overlap search.
            var runWindows = windows.Where(window => window.RouteId.Length == 0).ToArray();
            var runs = runWindows.ToDictionary(window => window.RunId);
            var runIndex = new HandoffWindowIndex(runWindows);
            foreach (var run in routes.GroupBy(route => route.RunId))
            {
                var previousByKind = new Dictionary<string, RunRecordStore.LedgerWindow>(StringComparer.Ordinal);
                var siblingsByKind = run.GroupBy(route => route.Kind)
                    .ToDictionary(group => group.Key, group => new HandoffWindowIndex(group.ToArray()));
                foreach (var route in run)
                {
                    var previous = previousByKind.GetValueOrDefault(route.Kind);
                    var combat = evidence?.GetValueOrDefault(route.RouteId);
                    matcher.AddRouteRanges(route, combat);
                    if (combat != null)
                    {
                        var handoffWindows = new HandoffWindows(runIndex, siblingsByKind[route.Kind]);
                        if (combat.FollowingScriptTeleport is { } script && runs.TryGetValue(run.Key, out var scriptRun))
                        {
                            long end = Math.Min(scriptRun.End, Math.Min(script.End, script.ArrivedAt + DailyMoraLedger.KillReceiptTransitionMs));
                            if (end >= script.ArrivedAt && handoffWindows.IsUnique(route, null, end))
                                matcher.Add(route, route.End, end, script.HasStart ? Kind.Transfer : Kind.InheritedTransfer);
                        }
                        foreach (var teleport in combat.Teleports)
                        {
                            if (teleport.ArrivedAtMs is not long arrived || arrived <= teleport.StartedAtMs) continue;
                            var point = MostRecentPoint(combat, teleport.StartedAtMs);
                            // A subsequent teleport belongs to this route even if a teammate did the fighting.
                            if (HasEarlierRouteActivity(combat, teleport.StartedAtMs) ||
                                combat.InitialTeleportArrivedAtMs < teleport.StartedAtMs ||
                                combat.Teleports.Any(earlier => earlier.ArrivedAtMs < teleport.StartedAtMs))
                                matcher.Add(route, point?.EndedAtMs is long ended && ended <= teleport.StartedAtMs
                                    ? ended : teleport.StartedAtMs, arrived + DailyMoraLedger.KillReceiptTransitionMs,
                                    Kind.ContinuationTransfer);
                        }
                        if (previous != null && evidence != null && runs.TryGetValue(run.Key, out var runWindow) &&
                            GetHandoff(previous, route, runWindow, combat, evidence.GetValueOrDefault(previous.RouteId),
                                handoffWindows) is { } handoff)
                            matcher.Add(previous, handoff.Start, handoff.End, handoff.Kind);
                    }
                    // CD lines and route files can overlap, so each uses its own preceding window.
                    previousByKind[route.Kind] = route;
                }
            }
            matcher.IndexRanges();
            return matcher;
        }

        private static Handoff? GetHandoff(RunRecordStore.LedgerWindow previous,
            RunRecordStore.LedgerWindow next, RunRecordStore.LedgerWindow run, RunRecordStore.RouteCombat nextCombat,
            RunRecordStore.RouteCombat? previousCombat, HandoffWindows windows)
        {
            if (previous.IsOpen || previousCombat == null ||
                previousCombat.RoundStartedAtMs != nextCombat.RoundStartedAtMs ||
                nextCombat.TrackingStartedAtMs is not long tracking ||
                tracking < previous.End || tracking < next.Start)
                return null;

            bool namedCompletion = previousCombat.CompletedAtMs == previous.End && previousCombat.CompletionKind.HasValue;
            bool legacyHandoff = namedCompletion && previousCombat.SawTrackingStart && !previousCombat.TrackingInferredFromLoop &&
                !nextCombat.TrackingInferredFromLoop && tracking / 1000 - previous.End / 1000 <= 1;
            long completionSecondEnd = previous.End - previous.End % 1000 + 1000;
            if (nextCombat.InitialTeleportArrivedAtMs is not long arrived || arrived <= tracking || arrived > next.End ||
                (nextCombat.InitialTeleportStartedAtMs == null && arrived - tracking > LegacyInitialLandingMs))
            {
                // An archived co-op finish can resolve its ledger second if the next route has
                // no distinct activity in that second and its opening transfer is unverified.
                return legacyHandoff && previousCombat.IsCoopTracking && nextCombat.IsCoopTracking &&
                    (previousCombat.InitialTeleportArrivedAtMs < previous.End ||
                     previousCombat.Points.Any(point => point.EndedAtMs <= previous.End)) &&
                    tracking < completionSecondEnd && completionSecondEnd <= run.End &&
                    !HasEarlierRouteActivity(nextCombat, completionSecondEnd - 1) &&
                    nextCombat.Teleports.All(teleport => teleport.StartedAtMs >= completionSecondEnd) &&
                    windows.IsUnique(previous, next, completionSecondEnd)
                    ? new(previous.End, completionSecondEnd, Kind.ArchivedCompletion) : null;
            }

            bool observedCombatEnd = MostRecentPoint(previousCombat, previous.End)?.EndedAtMs <= previous.End &&
                !previousCombat.TerminatedAtMs.HasValue;
            Kind kind;
            if (nextCombat.InitialTeleportStartedAtMs is long launch)
            {
                if ((!namedCompletion && !observedCombatEnd) || launch < tracking ||
                    HasEarlierRouteActivity(nextCombat, launch) || !nextCombat.Teleports.Any(teleport =>
                    teleport.StartedAtMs == launch && teleport.ArrivedAtMs == arrived)) return null;
                kind = Kind.Transfer;
            }
            else
            {
                if (!legacyHandoff || HasEarlierRouteActivity(nextCombat, arrived - 1) ||
                    nextCombat.Teleports.Any(teleport => teleport.StartedAtMs < arrived)) return null;
                kind = Kind.InheritedTransfer;
            }

            long end = Math.Min(run.End, Math.Min(next.End, arrived + DailyMoraLedger.KillReceiptTransitionMs));
            return end >= arrived && windows.IsUnique(previous, next, end) ? new(previous.End, end, kind) : null;
        }

        private static bool HasEarlierRouteActivity(RunRecordStore.RouteCombat combat, long before)
            => combat.CombatIntentAtMs <= before || MostRecentPoint(combat, before) != null;

        private static RunRecordStore.CombatWindow? MostRecentPoint(RunRecordStore.RouteCombat? combat, long before)
            => combat?.Points.LastOrDefault(point => point.StartedAtMs <= before);

        private void AddRouteRanges(RunRecordStore.LedgerWindow route, RunRecordStore.RouteCombat? combat)
        {
            if (combat == null || (!combat.SawTrackingStart && !combat.IsCombatRoute))
            {
                // Missing or old logs cannot establish that a route was a source of this receipt.
                Add(route, route.Start, route.End, Kind.MissingEvidence);
                return;
            }

            long routeEnd = Math.Min(route.End, combat.TerminatedAtMs ?? route.End);
            if (combat.TrackingStartedAtMs is long tracking)
            {
                long start = Math.Max(route.Start, tracking);
                var kind = combat.TrackingInferredFromLoop ? Kind.InheritedTracking : Kind.Tracking;
                foreach (var teleport in combat.Teleports)
                {
                    Add(route, start, Math.Min(routeEnd, teleport.StartedAtMs), kind);
                    start = Math.Max(start, teleport.ArrivedAtMs ?? teleport.StoppedAtMs ?? routeEnd);
                }
                Add(route, start, routeEnd, kind);
            }
            else Add(route, route.Start, Math.Min(routeEnd, combat.Points.FirstOrDefault()?.StartedAtMs ?? routeEnd),
                Kind.MissingEvidence);

            foreach (var point in combat.Points)
            {
                long start = Math.Max(route.Start, point.StartedAtMs);
                if (point.EndedAtMs is long ended)
                    Add(route, start, Math.Min(routeEnd, ended) + DailyMoraLedger.KillReceiptTransitionMs, Kind.Combat);
                else if (point.StoppedAtMs is long stopped)
                    Add(route, start, Math.Min(routeEnd, stopped), Kind.Combat);
                else
                    Add(route, start, routeEnd, Kind.MissingEvidence);
            }
            if (combat.CompletedAtMs is long completed && (combat.CombatIntentAtMs <= completed ||
                combat.Points.Any(point => point.EndedAtMs.HasValue)))
                Add(route, completed, completed + DailyMoraLedger.KillReceiptTransitionMs, Kind.Combat);
        }

        private void Add(RunRecordStore.LedgerWindow route, long start, long end, Kind kind)
        {
            if (start >= end) return;
            if (!_ranges.TryGetValue(route.RunId, out var ranges)) _ranges[route.RunId] = ranges = [];
            ranges.Add(new(route, start, end, kind));
        }

        internal KillMatch Match(RunRecordStore.LedgerWindow? run, long start, long end, bool exact)
        {
            if (run == null || !_ranges.TryGetValue(run.RunId, out var ranges)) return KillMatch.None;
            var overlapping = new List<Range>();
            for (int i = FirstEndingAfter(_latestEnds[run.RunId], start); i < ranges.Count && ranges[i].Start < end; i++)
            {
                var range = ranges[i];
                // The ledger displays whole seconds. Landing at :54.003 uses :57 as the next-route cutoff.
                if (exact && end - start == 1000 && range.Kind is (Kind.Transfer or Kind.InheritedTransfer or Kind.ContinuationTransfer))
                    range = range with { End = range.End - range.End % 1000 };
                if (range.End > start) overlapping.Add(range);
            }
            if (overlapping.Count == 0) return KillMatch.None;
            var transitions = overlapping.Where(range => range.Kind == Kind.Transfer).ToList();
            if (transitions.Count > 0 && transitions.All(range => range.Route.RouteId == transitions[0].Route.RouteId) &&
                run.Start <= start && run.End >= end &&
                Covers(overlapping.Where(range => range.Route.RouteId == transitions[0].Route.RouteId &&
                    range.Kind is not (Kind.MissingEvidence or Kind.InheritedTransfer)), start, end))
                return new(transitions[0].Route, exact ? "high" : "medium", "", []);

            var inferred = overlapping.Where(range => range.Kind == Kind.InheritedTransfer).ToList();
            if (exact && transitions.Count == 0 && inferred.Count > 0 &&
                inferred.All(range => range.Route.RouteId == inferred[0].Route.RouteId) && run.Start <= start && run.End >= end &&
                Covers(overlapping.Where(range => range.Route.RouteId == inferred[0].Route.RouteId &&
                    range.Kind != Kind.MissingEvidence), start, end))
                return new(inferred[0].Route, "medium", "legacy_transfer", []);

            var completions = overlapping.Where(range => range.Kind == Kind.ArchivedCompletion && range.End == end).ToList();
            if (exact && transitions.Count == 0 && inferred.Count == 0 && completions.Count > 0 &&
                completions.All(range => range.Route.RouteId == completions[0].Route.RouteId) && run.Start <= start &&
                run.End >= end && Covers(overlapping.Where(range => range.Route.RouteId == completions[0].Route.RouteId &&
                    range.Kind is Kind.Tracking or Kind.Combat or Kind.ArchivedCompletion), start, end))
                return new(completions[0].Route, "medium", "legacy_completion_second", []);

            var continuing = overlapping.Where(range => range.Kind == Kind.ContinuationTransfer).ToList();
            if (transitions.Count == 0 && inferred.Count == 0 && continuing.Count > 0 &&
                continuing.All(range => range.Route.RouteId == continuing[0].Route.RouteId) &&
                Covers(continuing, start, end) && run.Start <= start && run.End >= end)
                return new(continuing[0].Route, exact ? "high" : "medium", "", []);

            bool hasFileRoute = overlapping.Any(range => range.Route.Kind == "route" &&
                range.Route.Start < end && range.Route.End > start);
            if (hasFileRoute) overlapping.RemoveAll(range => range.Route.Kind == "cd_line" &&
                range.Kind is not (Kind.Transfer or Kind.InheritedTransfer or Kind.ContinuationTransfer) &&
                range.Route.Start < end && range.Route.End > start);
            var routes = overlapping.Select(range => range.Route.RouteId).Distinct(StringComparer.Ordinal).ToArray();
            if (routes.Length != 1)
                return new(null, "none", "combat_source_ambiguous", routes);

            var supported = overlapping.Where(range =>
                range.Kind is not (Kind.MissingEvidence or Kind.ArchivedCompletion) &&
                (exact || range.Kind != Kind.InheritedTransfer)).ToArray();
            if (supported.Length == 0)
                return new(null, "none", "combat_evidence_missing", routes);
            if (run.Start > start || run.End < end || !Covers(supported, start, end))
                return new(null, "none", exact ? "second_overlap" : "minute_overlap", routes);
            bool high = exact && Covers(supported.Where(range => range.Kind is Kind.Combat or Kind.Transfer or Kind.ContinuationTransfer),
                start, end);
            bool inheritedTracking = !Covers(supported.Where(range => range.Kind != Kind.InheritedTracking), start, end);
            return new(supported[0].Route, high ? "high" : "medium", inheritedTracking ? "legacy_route_tracking" : "", []);
        }

        private void IndexRanges()
        {
            foreach (var (runId, ranges) in _ranges)
            {
                ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
                _latestEnds[runId] = IndexEnds(ranges, range => range.End);
            }
        }

        private static long[] IndexEnds<T>(IReadOnlyList<T> windows, Func<T, long> endAt)
        {
            var latest = new long[windows.Count];
            long end = long.MinValue;
            for (int i = 0; i < latest.Length; i++)
                latest[i] = end = Math.Max(end, endAt(windows[i]));
            return latest;
        }

        private static int FirstEndingAfter(long[] latest, long start)
        {
            int first = 0, after = latest.Length;
            while (first < after)
            {
                int index = first + (after - first) / 2;
                if (latest[index] <= start) first = index + 1;
                else after = index;
            }
            return first;
        }

        private static bool Covers(IEnumerable<Range> ranges, long start, long end)
        {
            foreach (var range in ranges.OrderBy(range => range.Start))
            {
                if (range.Start > start) return false;
                start = Math.Max(start, range.End);
                if (start >= end) return true;
            }
            return false;
        }
    }

    internal static bool IsJarReceipt(string action, long? amount)
        => action == JarAction && amount == JarAmount;

    internal static bool IsIndividualJarReceipt(string action, long? amount, long? single, long? count)
        => IsJarReceipt(action, amount) && (single ?? JarAmount) == JarAmount && (count ?? 1) == 1;

    internal static bool IsJarRoute(string? name)
        => name != null && (name.Contains("罐子", StringComparison.Ordinal) || name.Contains("盗罐", StringComparison.Ordinal)
            || name.Contains("打罐", StringComparison.Ordinal) || name.Contains("砸罐", StringComparison.Ordinal)
            || name.Contains("陶罐", StringComparison.Ordinal));

    internal static async Task UpdateAsync(string account, string uid, CancellationToken ct,
        DateTimeOffset? checkedAt = null)
    {
        if (string.IsNullOrWhiteSpace(uid) || !await HasUnambiguousRoleAsync(account, uid, ct).ConfigureAwait(false))
            return;
        long now = (checkedAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        long cutoff = now - 48 * 60 * MinuteMs;
        long firstMinute = cutoff - cutoff % MinuteMs;
        List<RunRecordStore.LedgerWindow>? windows = null;
        KillRouteMatcher? matcher = null;
        bool retryUnmatched = false;

        for (int batch = 0; batch < MaxBatchesPerPull; batch++)
        {
            var entries = await ReadBatchAsync(account, uid, cutoff, now, retryUnmatched, ct).ConfigureAwait(false);
            if (entries == null) return;
            if (entries.Count == 0 && !retryUnmatched)
            {
                retryUnmatched = true;
                entries = await ReadBatchAsync(account, uid, cutoff, now, retryUnmatched, ct).ConfigureAwait(false);
            }
            if (entries == null || entries.Count == 0) return;

            // Route windows come from the BGI database. Do not retain the ledger database gate while reading them.
            windows ??= await RunRecordStore.QueryLedgerWindowsAsync(account,
                    firstMinute, now + MinuteMs, forIncrementalLinker: true, ct, includeRunHistory: true)
                .ConfigureAwait(false);
            if (windows == null) return;

            if (matcher == null && entries.Any(entry => !entry.JarCandidate))
                matcher = await KillRouteMatcher.CreateAsync(account, windows).ConfigureAwait(false);
            var matches = MatchBatch(entries, windows, matcher);
            if (!await WriteBatchAsync(account, uid, now, matches, ct).ConfigureAwait(false)) return;
        }
    }

    // A selected default only disambiguates cached bindings. Facts from multiple roles still cannot share Windows route windows.
    private static Task<bool> HasUnambiguousRoleAsync(string account, string uid, CancellationToken ct)
        => MiyousheStore.Shared.RunAsync(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"
SELECT ($selected=1 OR NOT EXISTS(SELECT 1 FROM my_role WHERE account=$account COLLATE NOCASE AND game_uid<>$uid))
   AND NOT EXISTS(SELECT 1 FROM my_ledger_entry WHERE account=$account COLLATE NOCASE AND game_uid<>$uid);";
            cmd.Parameters.AddWithValue("$account", account);
            cmd.Parameters.AddWithValue("$uid", uid);
            cmd.Parameters.AddWithValue("$selected", MiyousheService.GetDefaultRole(account) == uid);
            return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        }, false, ct);

    private static Task<List<Entry>?> ReadBatchAsync(string account, string uid, long cutoff, long now,
        bool retryUnmatched, CancellationToken ct)
        => MiyousheStore.Shared.RunAsync<List<Entry>?>(db =>
        {
            using var cmd = db.CreateCommand();
            string[] actionParameters = MoraClassifier.KillActions.Select((_, index) => "$action" + index).ToArray();
            cmd.CommandText = @"
SELECT e.rowid,e.ts_ms,e.num,TRIM(e.action)=$jarAction,e.time_text FROM my_ledger_entry e
LEFT JOIN my_mora_route_income m ON m.entry_rowid=e.rowid
WHERE e.account=$account AND e.game_uid=$uid AND e.kind=2 AND e.num IS NOT NULL AND e.pull_confirmed=1
  AND e.ts_ms >= $cutoff AND e.ts_ms <= $now
  AND (TRIM(e.action) IN (" + string.Join(",", actionParameters) + @")
      OR (TRIM(e.action)=$jarAction AND e.num=$jarAmount AND COALESCE(e.count,1)=1
          AND COALESCE(e.single_mora,$jarAmount)=$jarAmount))
  AND " + (retryUnmatched
                ? "(m.checked_at_ms < $retry OR m.checked_at_ms > $now)"
                : "m.entry_rowid IS NULL") + @"
ORDER BY e.ts_ms DESC,e.rowid DESC LIMIT $limit;";
            cmd.Parameters.AddWithValue("$account", account);
            cmd.Parameters.AddWithValue("$uid", uid);
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$retry", now - 15 * MinuteMs);
            cmd.Parameters.AddWithValue("$limit", BatchSize);
            cmd.Parameters.AddWithValue("$jarAction", JarAction);
            cmd.Parameters.AddWithValue("$jarAmount", JarAmount);
            for (int index = 0; index < actionParameters.Length; index++)
                cmd.Parameters.AddWithValue(actionParameters[index], MoraClassifier.KillActions[index]);
            using var reader = cmd.ExecuteReader();
            var rows = new List<Entry>(BatchSize);
            while (reader.Read())
            {
                rows.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                    reader.GetBoolean(3), BgiNativeTasks.HasSeconds(reader.GetString(4))));
            }
            return rows;
        }, null, ct);

    internal static Dictionary<int, DailyMoraLedger.RouteLink> FindJarLinks(
        IEnumerable<(int Index, long Time, string TimeText)> receipts, List<RunRecordStore.LedgerWindow> windows)
        => FindLinks(receipts.Select(receipt => new Entry(receipt.Index, receipt.Time, JarAmount, true,
            BgiNativeTasks.HasSeconds(receipt.TimeText))).ToList(), windows);

    internal static Dictionary<int, DailyMoraLedger.RouteLink> FindKillLinks(
        IEnumerable<(int Index, long Time, bool HasConfirmedSeconds)> receipts, List<RunRecordStore.LedgerWindow> windows,
        KillRouteMatcher matcher)
        => FindLinks(receipts.Select(receipt => new Entry(receipt.Index, receipt.Time, 0, false,
            receipt.HasConfirmedSeconds)).ToList(), windows, matcher);

    private static Dictionary<int, DailyMoraLedger.RouteLink> FindLinks(List<Entry> entries,
        List<RunRecordStore.LedgerWindow> windows, KillRouteMatcher? matcher = null)
        => MatchBatch(entries, windows, matcher, requireClosedKills: false).Where(match => match.Route != null)
            .ToDictionary(match => (int)match.Entry.RowId,
                match => new DailyMoraLedger.RouteLink(match.Route!.RunId, match.Route.RouteId, match.Route.RouteName));

    private static List<Match> MatchBatch(List<Entry> entries, List<RunRecordStore.LedgerWindow> windows,
        KillRouteMatcher? matcher, bool requireClosedKills = true)
    {
        var matches = new List<Match>(entries.Count);
        var active = new List<RunRecordStore.LedgerWindow>();
        int next = 0;
        foreach (var entry in entries.OrderBy(e => e.WindowStart))
        {
            long start = entry.WindowStart;
            long end = entry.WindowEnd;
            while (next < windows.Count && windows[next].Start < end) active.Add(windows[next++]);
            active.RemoveAll(window => window.End <= start);
            var overlapping = next > 0 && windows[next - 1].Start >= end
                ? active.FindAll(window => window.Start < end) : active;
            var (run, route) = DailyMoraLedger.ResolveWindows(overlapping, eligible: true);
            if (!entry.JarCandidate)
            {
                route = matcher?.Match(run, start, end, entry.PreciseTime).Route;
                if (requireClosedKills && route?.IsOpen == true) route = null;
            }
            else if (run == null || run.Start > start || run.End < end || route == null || route.IsOpen ||
                route.Start > start || route.End < end || !IsJarRoute(route.RouteName))
                route = null;
            matches.Add(new(entry, route));
        }
        return matches;
    }

    private static Task<bool> WriteBatchAsync(string account, string uid, long now, List<Match> matches, CancellationToken ct)
        => MiyousheStore.Shared.RunAsync(db =>
        {
            using var transaction = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
INSERT INTO my_mora_route_income(entry_rowid,account,game_uid,entry_ts_ms,amount,
 run_id,route_id,route_name,route_start_ms,route_end_ms,checked_at_ms)
SELECT $id,$account,$uid,$ts,$amount,$run,$route,$name,$start,$end,$now
FROM my_ledger_entry WHERE id=$id AND account=$account AND game_uid=$uid AND ts_ms=$ts
 AND num=$amount AND pull_confirmed=1
ON CONFLICT(entry_rowid) DO UPDATE SET account=excluded.account,game_uid=excluded.game_uid,
 entry_ts_ms=excluded.entry_ts_ms,amount=excluded.amount,run_id=excluded.run_id,route_id=excluded.route_id,
 route_name=excluded.route_name,route_start_ms=excluded.route_start_ms,route_end_ms=excluded.route_end_ms,
 checked_at_ms=excluded.checked_at_ms;";
            cmd.Parameters.AddWithValue("$account", account);
            cmd.Parameters.AddWithValue("$uid", uid);
            cmd.Parameters.AddWithValue("$now", now);
            foreach (string name in new[] { "$id", "$ts", "$amount", "$run", "$route", "$name", "$start", "$end" })
                cmd.Parameters.Add(new SqliteParameter { ParameterName = name });

            foreach (var match in matches)
            {
                ct.ThrowIfCancellationRequested();
                cmd.Parameters["$id"].Value = match.Entry.RowId;
                cmd.Parameters["$ts"].Value = match.Entry.Time;
                cmd.Parameters["$amount"].Value = match.Entry.Amount;
                cmd.Parameters["$run"].Value = (object?)match.Route?.RunId ?? DBNull.Value;
                cmd.Parameters["$route"].Value = (object?)match.Route?.RouteId ?? DBNull.Value;
                cmd.Parameters["$name"].Value = (object?)match.Route?.RouteName ?? DBNull.Value;
                cmd.Parameters["$start"].Value = (object?)match.Route?.Start ?? DBNull.Value;
                cmd.Parameters["$end"].Value = (object?)match.Route?.End ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
            transaction.Commit();
            return true;
        }, false, ct);
}
