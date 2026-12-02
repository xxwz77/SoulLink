using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

/// <summary>只读日账本。金额取米游社原始流水 num，run/route 只提供归属窗口。</summary>
internal static class DailyMoraLedger
{
    internal sealed record RouteLink(string RunId, string RouteId, string RouteName);
    internal sealed record Entry(string Uid, long Minute, long? Amount, bool Eligible, RouteLink? Link = null,
        string? JarTimeText = null, string Action = "", int ActionId = 0, bool CanAttribute = false,
        bool HasSeconds = false, bool PullConfirmed = false, long RowId = 0);
    internal sealed record KillAssignment(string GroupName, string RouteName, string Confidence, string Mark);
    internal sealed record Bin(string Day, string GameUid, string RunId, string GroupName, string RouteId,
        string RouteName, int RecordCount, long? TotalMorale, int MissingAmountCount, string IncomeCategory = "");
    internal sealed record Unassigned(string Day, string GameUid, string Action, string Reason,
        int RecordCount, long? TotalMorale, int MissingAmountCount, string IncomeCategory = "");
    internal sealed record Analysis(List<Bin> Bins, List<Unassigned> Unassigned, HashSet<string> UncertainRouteIds);
    internal const long KillReceiptTransitionMs = 3_000;
    internal sealed record Total(long Amount, bool IsPartial);
    internal enum IncomeKind { Elite, Minion, Chest, Jar, DailyReward, Dogfood, ResinReward, Other, Unknown }
    internal sealed record IncomeEntry(IncomeKind Kind, long TimeMs, string Action, long? Amount, string? RouteName);
    internal sealed record IncomePart(IncomeKind Kind, long Amount, int RecordCount, long MonsterCount)
    {
        internal int? MonsterDailyLimit => Kind switch
        {
            IncomeKind.Elite => 400,
            IncomeKind.Minion => 2000,
            _ => null
        };
        internal bool MonsterCountInvalid => MonsterDailyLimit is int limit && MonsterCount > limit;
    }
    internal sealed record EliteTier(long Value, int RecordCount);
    internal sealed record DiaryDetails(long Amount, int RecordCount, int MissingAmountCount);
    internal sealed record DiaryReconciliation(long Total, DiaryDetails? Details);
    internal sealed record Composition(Total? Total, long RecordedAmount, int MissingAmountCount,
        IReadOnlyList<IncomePart> Parts, IReadOnlyList<IncomeEntry> Entries, IReadOnlyList<EliteTier> EliteTiers,
        long? Primogems, DiaryDetails? NaturalDayDetails = null);

    private const string DayEntries = "account=$a COLLATE NOCASE AND kind=2 AND ts_ms >= $lo AND ts_ms < $hi";

    private static (long Start, long End) DayRange(DateTime day, int boundaryHour = 0)
    {
        var start = day.Date.AddHours(boundaryHour);
        return (new DateTimeOffset(start).ToUnixTimeMilliseconds(),
            new DateTimeOffset(start.AddDays(1)).ToUnixTimeMilliseconds());
    }

    private static (long Start, long End) DiaryDayRange(DateTime day)
    {
        var start = new DateTimeOffset(DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified), TimeSpan.FromHours(8));
        return (start.ToUnixTimeMilliseconds(), start.AddDays(1).ToUnixTimeMilliseconds());
    }

    internal static async Task<List<Bin>> QueryAsync(string account, DateTime day)
        => (await QueryAnalysisAsync(account, day).ConfigureAwait(false)).Bins;

    internal static async Task<Analysis> QueryAnalysisAsync(string account, DateTime day)
    {
        var (lo, hi) = DayRange(day);
        var entries = await ReadEntriesAsync(account, lo, hi, default).ConfigureAwait(false)
            ?? throw new InvalidOperationException("米游社流水查询失败");
        return await AnalyzeEntriesAsync(account, day, entries).ConfigureAwait(false);
    }

    internal static async Task<Dictionary<long, KillAssignment>> QueryDiagnosticKillsAsync(string account, CancellationToken ct)
    {
        var assignments = new Dictionary<long, KillAssignment>();
        var entries = await ReadEntriesAsync(account, long.MinValue, long.MaxValue, ct).ConfigureAwait(false);
        if (entries == null) return assignments;
        foreach (var day in entries.GroupBy(entry => DateTimeOffset.FromUnixTimeMilliseconds(entry.Minute).LocalDateTime.Date))
        {
            ct.ThrowIfCancellationRequested();
            if (day.Any(entry => entry.Eligible))
                await AnalyzeEntriesAsync(account, day.Key, day.ToList(), assignments).ConfigureAwait(false);
        }
        return assignments;
    }

    private static Task<List<Entry>?> ReadEntriesAsync(string account, long lo, long hi, CancellationToken ct)
    {
        return MiyousheStore.Shared.RunAsync<List<Entry>?>(db =>
        {
            using var cmd = db.CreateCommand();
            // BGI 窗口只记 Windows 账号。选中的默认角色可排除没有流水的绑定角色。
            cmd.CommandText = @"WITH ledger_roles AS (SELECT DISTINCT game_uid FROM my_ledger_entry WHERE account=$a COLLATE NOCASE),
                roles AS (SELECT game_uid FROM my_role WHERE account=$a COLLATE NOCASE UNION SELECT game_uid FROM ledger_roles),
                daily AS (SELECT rowid,game_uid,ts_ms,num,action,single_mora,count,time_text,action_id,pull_confirmed
                    FROM my_ledger_entry WHERE " + DayEntries + @")
                SELECT d.game_uid,d.ts_ms,d.num,d.action,(SELECT count(*) FROM ledger_roles)=1
                    AND (d.game_uid=$default OR (SELECT count(*) FROM roles)=1),
                    d.single_mora,d.count,d.time_text,d.action_id,d.pull_confirmed,d.rowid FROM daily d
                ORDER BY d.ts_ms,d.rowid";
            cmd.Parameters.AddWithValue("$a",account);
            cmd.Parameters.AddWithValue("$default",MiyousheService.GetDefaultRole(account));
            cmd.Parameters.AddWithValue("$lo",lo);
            cmd.Parameters.AddWithValue("$hi",hi);
            using var reader = cmd.ExecuteReader();
            var rows = new List<Entry>();
            while (reader.Read())
            {
                string uid = reader.GetString(0);
                long? amount = reader.IsDBNull(2) ? null : reader.GetInt64(2);
                string action = reader.GetString(3).Trim();
                bool canAttribute = reader.GetBoolean(4) && uid.Length > 0;
                bool kill = MoraClassifier.IsKillAction(action);
                string timeText = reader.GetString(7);
                int actionId = reader.GetInt32(8);
                bool jar = canAttribute && MoraRouteIncome.IsIndividualJarReceipt(action, amount,
                    reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetInt64(6));
                rows.Add(new(uid, reader.GetInt64(1), amount, canAttribute && kill,
                    JarTimeText: jar ? timeText : null, Action: action, ActionId: actionId, CanAttribute: canAttribute,
                    HasSeconds: (kill || action == "宝箱奖励" || BgiNativeTasks.RewardKind(action) != BgiNativeTasks.ClaimKind.None || actionId == 93)
                        && BgiNativeTasks.HasSeconds(timeText), PullConfirmed: reader.GetBoolean(9), RowId: reader.GetInt64(10)));
            }
            return rows;
        }, null, ct);
    }

    private static async Task<Analysis> AnalyzeEntriesAsync(string account, DateTime day, List<Entry> entries,
        Dictionary<long, KillAssignment>? assignments = null)
    {
        if (entries.Count == 0) return new(new(), new(), new(StringComparer.Ordinal));
        var (lo, hi) = DayRange(day);
        // Route attribution follows the current recorded windows, which can change when the BGI log is backfilled.
        var jarReceipts = entries.Select((entry, index) => (entry, index)).Where(row => row.entry.JarTimeText != null);
        bool hasJars = jarReceipts.Any();
        bool hasChest = entries.Any(entry => entry.CanAttribute && entry.Action == "宝箱奖励");
        bool hasKills = entries.Any(entry => entry.Eligible);
        string? currentRunId = BgiLogCenter.CurrentRunForDisplay(AccountStateCenter.GetByUser(account))?.RunId;
        // A receipt just after midnight can still belong to the previous route in the same run.
        var windows = await RunRecordStore.QueryLedgerWindowsAsync(account, lo,
            hi, forIncrementalLinker: hasJars, includeDogfood: hasChest, currentRunId: currentRunId,
            includeCdLines: hasKills, includeRunHistory: hasKills).ConfigureAwait(false);
        if (windows == null)
        {
            if (assignments != null) return new(new(), new(), new(StringComparer.Ordinal));
            throw new InvalidOperationException("运行窗口查询失败");
        }
        var dogfoodLinks = hasChest && assignments == null ? MoraDogfoodIncome.Match(entries, windows, lo, hi) : null;
        windows.RemoveAll(window => window.Kind == "script");
        if (hasJars)
        {
            if (assignments == null)
            {
                var links = MoraRouteIncome.FindJarLinks(
                    jarReceipts.Select(row => (row.index, row.entry.Minute, row.entry.JarTimeText!)), windows);
                foreach (var (index, link) in links) entries[index] = entries[index] with { Link = link };
            }
            windows.RemoveAll(window => (window.IsOpen && window.RunId != currentRunId) || (!hasKills && window.Kind == "cd_line"));
        }
        var taskLinks = assignments == null && entries.Any(entry => entry.CanAttribute && BgiNativeTasks.RewardKind(entry.Action) != BgiNativeTasks.ClaimKind.None)
            ? BgiNativeTasks.MatchRewards(entries, await BgiNativeTasks.QueryDayAsync(account, day).ConfigureAwait(false)) : null;
        var matcher = hasKills ? await MoraRouteIncome.KillRouteMatcher.CreateAsync(account, windows).ConfigureAwait(false) : null;
        return AttributeAnalysis(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entries, windows,
            taskLinks, dogfoodLinks, matcher, assignments);
    }

    internal static async Task<Dictionary<string, long>?> QueryCalendarDiaryMoraAsync(string account, DateTime day)
    {
        var comparisons = await QueryCalendarDiaryReconciliationsAsync(account, day).ConfigureAwait(false);
        return comparisons?.ToDictionary(pair => pair.Key, pair => pair.Value.Total);
    }

    internal static Task<Dictionary<string, DiaryReconciliation>?> QueryCalendarDiaryReconciliationsAsync(string account, DateTime day)
    {
        var (lo, hi) = DiaryDayRange(day);
        var (_, endFollowingDay) = DiaryDayRange(day.AddDays(1));
        return MiyousheStore.Shared.RunAsync<Dictionary<string, DiaryReconciliation>?>(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"SELECT game_uid,raw_json,fetched_at_ms,day=$day,mora FROM my_ledger_day
                WHERE account=$a COLLATE NOCASE AND source='ys_ledger/monthInfo'
                    AND (day=$day OR day=$tomorrow) AND fetched_at_ms >= $lo AND fetched_at_ms < $end
                ORDER BY fetched_at_ms DESC";
            cmd.Parameters.AddWithValue("$a", account);
            cmd.Parameters.AddWithValue("$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$tomorrow", day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            cmd.Parameters.AddWithValue("$end", endFollowingDay);
            var totals = new Dictionary<string, DiaryReconciliation>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    string uid = reader.GetString(0);
                    bool sameDay = reader.GetInt64(2) < hi;
                    long? amount = ReadSnapshotAmount(reader.GetString(1), sameDay ? "current_mora" : "last_mora");
                    if (amount == null && sameDay && reader.GetBoolean(3) && !reader.IsDBNull(4)) amount = reader.GetInt64(4);
                    if (!totals.ContainsKey(uid) && amount.HasValue)
                        totals.Add(uid, new(amount.Value, null));
                }
            }
            if (totals.Count == 0) return totals;
            cmd.CommandText = @"SELECT game_uid,SUM(num),COUNT(*),COUNT(*)-COUNT(num) FROM my_ledger_entry
                WHERE " + DayEntries + " GROUP BY game_uid";
            using var details = cmd.ExecuteReader();
            while (details.Read())
                if (totals.TryGetValue(details.GetString(0), out var total))
                    totals[details.GetString(0)] = total with
                    {
                        Details = new(details.IsDBNull(1) ? 0 : details.GetInt64(1), details.GetInt32(2), details.GetInt32(3))
                    };
            return totals;
        }, null);
    }

    private static long? ReadSnapshotAmount(string json, string field)
    {
        try
        {
            using var snapshot = JsonDocument.Parse(json);
            return snapshot.RootElement.ValueKind == JsonValueKind.Object
                ? MiyousheClient.Long(snapshot.RootElement, field) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static Task<Dictionary<(string Account, string Role), Total>?> QueryTotalsAsync(
        IReadOnlyList<(string Account, string Role)> accounts, DateTime day, int boundaryHour)
    {
        var (lo, hi) = DayRange(day, boundaryHour);
        return MiyousheStore.Shared.RunAsync<Dictionary<(string Account, string Role), Total>?>(db =>
        {
            using var cmd = db.CreateCommand();
            // A sole known role also covers accounts with imported history and no role selection yet.
            cmd.CommandText = "WITH daily AS (SELECT game_uid,num FROM my_ledger_entry WHERE " + DayEntries + @"),
                roles AS (SELECT game_uid FROM my_role WHERE account=$a COLLATE NOCASE AND game_uid<>''
                    UNION SELECT game_uid FROM daily WHERE game_uid<>'')
                SELECT SUM(num),COUNT(*)-COUNT(num) FROM daily
                WHERE game_uid=COALESCE(NULLIF($uid,''),(SELECT MIN(game_uid) FROM roles HAVING COUNT(*)=1))";
            var accountParam = cmd.Parameters.AddWithValue("$a", "");
            var roleParam = cmd.Parameters.AddWithValue("$uid", "");
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);

            var totals = new Dictionary<(string Account, string Role), Total>();
            foreach (var account in accounts)
            {
                accountParam.Value = account.Account;
                roleParam.Value = account.Role;
                using var reader = cmd.ExecuteReader();
                if (reader.Read() && !reader.IsDBNull(0)) totals[account] = new(reader.GetInt64(0), reader.GetInt64(1) > 0);
            }
            return totals;
        }, null);
    }

    internal static async Task<Dictionary<(string Account, string Role), Total>?> QueryDiaryTotalsAsync(
        IReadOnlyList<(string Account, string Role)> accounts, DateTime day)
    {
        var compositions = await QueryDiaryCompositionsAsync(accounts, day).ConfigureAwait(false);
        return compositions?.Where(pair => pair.Value.Total != null)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Total!);
    }

    internal static async Task<Dictionary<(string Account, string Role), Composition>?> QueryDiaryCompositionsAsync(
        IReadOnlyList<(string Account, string Role)> accounts, DateTime day)
    {
        var scopes = accounts.Distinct().ToArray();
        if (scopes.Length == 0) return [];
        var store = MiyousheStore.Shared;
        var users = scopes.Select(scope => scope.Account).Distinct(StringComparer.Ordinal).ToArray();
        var diaryRevisionTask = store.ReadDiaryRevisionsAsync(scopes);
        var runRevisionTask = RunRecordStore.ReadMoraRevisionsAsync(users);
        await Task.WhenAll(diaryRevisionTask, runRevisionTask).ConfigureAwait(false);
        var diaryRevisions = await diaryRevisionTask.ConfigureAwait(false);
        var runRevisions = await runRevisionTask.ConfigureAwait(false);
        if (diaryRevisions == null || runRevisions == null)
            return (await ReadDiaryCompositionsAsync(store, scopes, day, null).ConfigureAwait(false))?.Results;

        int nativeDays = DateTime.Today > day.Date ? 2 : 1;
        var tasks = scopes.Select(scope =>
        {
            string? run = CurrentRun(scope.Account);
            var key = new CompositionCacheKey(store, scope.Account, scope.Role, day.Date, nativeDays,
                DayRange(day, DogfoodRecordReader.DayBoundaryHour).Start,
                diaryRevisions[scope], runRevisions[scope.Account], run);
            return ReadCachedCompositionAsync(scope, key);
        }).ToArray();
        var values = await Task.WhenAll(tasks).ConfigureAwait(false);
        if (values.Any(value => value == null)) return null;
        var result = new Dictionary<(string Account, string Role), Composition>();
        for (int i = 0; i < scopes.Length; i++)
            if (values[i]!.Value is { } value) result[scopes[i]] = value;
        return result;
    }

    private sealed record CompositionCacheKey(MiyousheStore Store, string Account, string Role, DateTime Day, int NativeDays, long BusinessStart,
        MiyousheStore.DiaryRevision Diary, RunRecordStore.MoraRevision Run, string? CurrentRun);
    private sealed record CompositionRead(Composition? Value, bool Cacheable);
    private sealed record CompositionBatch(Dictionary<(string Account, string Role), Composition> Results, bool Cacheable);
    private static readonly Lock CompositionGate = new();
    private static readonly Dictionary<CompositionCacheKey, Lazy<Task<CompositionRead?>>> Compositions = new();
    private const int CompositionCapacity = 64;

    private static string? CurrentRun(string account) =>
        BgiLogCenter.CurrentRunForDisplay(AccountStateCenter.GetByUser(account))?.RunId;

    private static async Task<CompositionRead?> ReadCachedCompositionAsync((string Account, string Role) scope, CompositionCacheKey key)
    {
        Lazy<Task<CompositionRead?>> pending;
        lock (CompositionGate)
        {
            if (!Compositions.TryGetValue(key, out pending!))
            {
                if (Compositions.Count >= CompositionCapacity)
                {
                    var evict = Compositions.FirstOrDefault(pair => pair.Value.IsValueCreated && pair.Value.Value.IsCompleted);
                    if (evict.Key != null) Compositions.Remove(evict.Key);
                }
                pending = new(() => ReadVerifiedCompositionAsync(scope, key));
                if (Compositions.Count < CompositionCapacity) Compositions.Add(key, pending);
            }
        }
        CompositionRead? result = null;
        try
        {
            result = await pending.Value.ConfigureAwait(false);
            return result;
        }
        finally
        {
            if (result?.Cacheable != true)
            {
                lock (CompositionGate)
                    if (Compositions.TryGetValue(key, out var existing) && ReferenceEquals(existing, pending))
                        Compositions.Remove(key);
            }
        }
    }

    private static async Task<CompositionRead?> ReadVerifiedCompositionAsync((string Account, string Role) scope,
        CompositionCacheKey key)
    {
        var batch = await ReadDiaryCompositionsAsync(key.Store, [scope], key.Day, key).ConfigureAwait(false);
        if (batch == null) return null;
        var composition = batch.Results.GetValueOrDefault(scope);
        if (!batch.Cacheable || composition?.Entries.Count > 4096)
            return new(composition, false);

        // The queries below can span both stores. Cache only a result bracketed by the
        // same committed revisions on each store and the same volatile active-run hint.
        var diary = key.Store.ReadDiaryRevisionsAsync([scope]);
        var run = RunRecordStore.ReadMoraRevisionsAsync([scope.Account]);
        await Task.WhenAll(diary, run).ConfigureAwait(false);
        return new(composition, (await diary.ConfigureAwait(false))?.GetValueOrDefault(scope) == key.Diary &&
            (await run.ConfigureAwait(false))?.GetValueOrDefault(scope.Account) == key.Run &&
            CurrentRun(scope.Account) == key.CurrentRun);
    }

    private static async Task<CompositionBatch?> ReadDiaryCompositionsAsync(MiyousheStore store,
        IReadOnlyList<(string Account, string Role)> accounts, DateTime day, CompositionCacheKey? scope)
    {
        var (lo, hi) = DayRange(day, DogfoodRecordReader.DayBoundaryHour);
        var (diaryStart, diaryEnd) = DiaryDayRange(day);
        var (_, endFollowingDay) = DiaryDayRange(day.AddDays(1));
        var data = await store.RunAsync<Dictionary<(string Account, string Role), (Composition, List<Entry>)>?>(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"WITH daily AS (SELECT rowid,account,game_uid,region,num,ts_ms,action,single_mora,count,action_id,time_text,pull_confirmed
                    FROM my_ledger_entry WHERE " + DayEntries + @"),
                diary_details AS (SELECT game_uid,region,SUM(num) AS amount,COUNT(*) AS records,COUNT(*)-COUNT(num) AS missing
                    FROM my_ledger_entry WHERE account=$a COLLATE NOCASE AND kind=2
                      AND ts_ms >= $diaryStart AND ts_ms < $diaryEnd GROUP BY game_uid,region),
                official AS (SELECT game_uid,mora,primogems,fetched_at_ms,raw_json,day=$day AS matches_day FROM my_ledger_day
                    WHERE account=$a COLLATE NOCASE AND day IN ($day,$tomorrow) AND source='ys_ledger/monthInfo'
                        AND (mora IS NOT NULL OR primogems IS NOT NULL)
                        AND fetched_at_ms >= $diaryStart AND fetched_at_ms < $endFollowingDay),
                roles AS (SELECT game_uid FROM my_role WHERE account=$a COLLATE NOCASE AND game_uid<>''
                    UNION SELECT game_uid FROM daily WHERE game_uid<>''
                    UNION SELECT game_uid FROM diary_details WHERE game_uid<>''
                    UNION SELECT game_uid FROM official WHERE game_uid<>''),
                selected(uid) AS (SELECT COALESCE(NULLIF($uid,''),(SELECT MIN(game_uid) FROM roles HAVING COUNT(*)=1))),
                selected_region(region) AS (SELECT COALESCE(NULLIF($region,''),
                    (SELECT region FROM my_role WHERE account=$a COLLATE NOCASE AND game_uid=(SELECT uid FROM selected)
                        AND region<>'' ORDER BY fetched_at_ms DESC,region LIMIT 1),
                    (SELECT CASE WHEN COUNT(*)<=1 THEN COALESCE(MIN(region),'') END FROM
                        (SELECT DISTINCT region FROM my_ledger_entry WHERE account=$a COLLATE NOCASE
                         AND game_uid=(SELECT uid FROM selected) AND region<>'' LIMIT 2)))),
                ledger_roles AS (SELECT DISTINCT game_uid FROM my_ledger_entry WHERE account=$a COLLATE NOCASE)
                SELECT 0 AS source,mora,fetched_at_ms AS ts_ms,raw_json,NULL,NULL,0 AS rowid,NULL,NULL,0,0,matches_day,primogems
                FROM official WHERE game_uid=(SELECT uid FROM selected) AND (SELECT region FROM selected_region) IS NOT NULL
                UNION ALL
                SELECT 1,d.num,d.ts_ms,d.action,d.single_mora,d.count,d.rowid,d.game_uid,d.time_text,d.action_id,d.pull_confirmed,
                    (SELECT count(*) FROM ledger_roles)=1 AND (d.game_uid=$uid OR (SELECT count(*) FROM roles)=1),NULL FROM daily d
                WHERE d.game_uid=(SELECT uid FROM selected)
                    AND (d.region='' OR (SELECT region FROM selected_region) IN ('',d.region))
                UNION ALL
                SELECT 2,SUM(amount),0,NULL,SUM(records),SUM(missing),0,NULL,NULL,0,0,0,NULL
                FROM diary_details WHERE game_uid=(SELECT uid FROM selected)
                    AND (region='' OR (SELECT region FROM selected_region) IN ('',region))
                GROUP BY game_uid
                ORDER BY source,ts_ms DESC,rowid DESC";
            var accountParam = cmd.Parameters.AddWithValue("$a", "");
            var roleParam = cmd.Parameters.AddWithValue("$uid", "");
            cmd.Parameters.AddWithValue("$region", scope?.Diary.Region ?? "");
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            cmd.Parameters.AddWithValue("$diaryStart", diaryStart);
            cmd.Parameters.AddWithValue("$diaryEnd", diaryEnd);
            cmd.Parameters.AddWithValue("$endFollowingDay", endFollowingDay);
            cmd.Parameters.AddWithValue("$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$tomorrow", day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

            var compositions = new Dictionary<(string Account, string Role), (Composition, List<Entry>)>();
            foreach (var account in accounts)
            {
                accountParam.Value = account.Account;
                roleParam.Value = account.Role;
                using var reader = cmd.ExecuteReader();
                var entries = new List<IncomeEntry>();
                var receipts = new List<Entry>();
                var amounts = new long[Enum.GetValues<IncomeKind>().Length];
                var counts = new int[amounts.Length];
                var monsters = new long[amounts.Length];
                var eliteTiers = new Dictionary<long, int>();
                long? official = null;
                long? primogems = null;
                DiaryDetails? naturalDayDetails = null;
                long recorded = 0;
                int missing = 0;
                while (reader.Read())
                {
                    if (reader.GetInt32(0) == 0)
                    {
                        string snapshot = reader.GetString(3);
                        bool sameDay = reader.GetInt64(2) < diaryEnd;
                        official ??= ReadSnapshotAmount(snapshot, sameDay ? "current_mora" : "last_mora");
                        primogems ??= ReadSnapshotAmount(snapshot, sameDay ? "current_primogems" : "last_primogems");
                        if (sameDay && reader.GetBoolean(11))
                        {
                            official ??= reader.IsDBNull(1) ? null : reader.GetInt64(1);
                            primogems ??= reader.IsDBNull(12) ? null : reader.GetInt64(12);
                        }
                        continue;
                    }
                    if (reader.GetInt32(0) == 2)
                    {
                        naturalDayDetails = new(reader.IsDBNull(1) ? 0 : reader.GetInt64(1), reader.GetInt32(4), reader.GetInt32(5));
                        continue;
                    }
                    long? amount = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                    string action = reader.GetString(3).Trim();
                    long? single = reader.IsDBNull(4) ? null : reader.GetInt64(4);
                    long? count = reader.IsDBNull(5) ? null : reader.GetInt64(5);
                    string uid = reader.GetString(7);
                    bool canAttribute = uid.Length > 0 && reader.GetBoolean(11);
                    string timeText = reader.GetString(8);
                    var (category, eliteTier, monsterCount) = Categorize(action, single, count, amount);
                    entries.Add(new(category, reader.GetInt64(2), action, amount, null));
                    int actionId = reader.GetInt32(9);
                    bool routeSensitiveKill = canAttribute && eliteTier == 600;
                    receipts.Add(new(uid, reader.GetInt64(2), amount, routeSensitiveKill, Action: action, ActionId: actionId,
                        JarTimeText: canAttribute && MoraRouteIncome.IsIndividualJarReceipt(action, amount, single, count) ? timeText : null,
                        CanAttribute: canAttribute,
                        HasSeconds: (routeSensitiveKill || category is IncomeKind.DailyReward or IncomeKind.ResinReward or IncomeKind.Chest || actionId == 93)
                            && BgiNativeTasks.HasSeconds(timeText), PullConfirmed: reader.GetBoolean(10)));
                    counts[(int)category]++;
                    monsters[(int)category] += monsterCount;
                    if (eliteTier is long tier) eliteTiers[tier] = eliteTiers.GetValueOrDefault(tier) + 1;
                    if (amount is long value)
                    {
                        amounts[(int)category] = checked(amounts[(int)category] + value);
                        recorded = checked(recorded + value);
                    }
                    else missing++;
                }
                if (!official.HasValue && !primogems.HasValue && entries.Count == 0) continue;
                Total? total = official is long diary ? new(diary, false)
                    : entries.Count > missing ? new(recorded, true) : null;
                var parts = Enum.GetValues<IncomeKind>().Select(kind => new IncomePart(kind,
                    amounts[(int)kind], counts[(int)kind], monsters[(int)kind])).ToArray();
                var tiers = eliteTiers.OrderByDescending(pair => pair.Key)
                    .Select(pair => new EliteTier(pair.Key, pair.Value)).ToArray();
                compositions[account] = (new(total, recorded, missing, Array.AsReadOnly(parts), entries.AsReadOnly(),
                    Array.AsReadOnly(tiers), primogems, naturalDayDetails), receipts);
            }
            return compositions;
        }, null).ConfigureAwait(false);
        if (data == null) return null;
        var result = new Dictionary<(string Account, string Role), Composition>();
        bool cacheable = true;
        foreach (var (account, (composition, entries)) in data)
        {
            var categories = new Dictionary<int, IncomeKind>();
            var jarRouteNames = new Dictionary<int, string>();
            int additionalEliteMonsters = 0;
            Dictionary<int, BgiNativeTasks.Run>? taskLinks = null;
            if (entries.Any(entry => entry.CanAttribute && BgiNativeTasks.IsVerifiedOtherReceipt(entry))
                && entries.Any(entry => entry.CanAttribute && BgiNativeTasks.RewardKind(entry.Action) != BgiNativeTasks.ClaimKind.None))
            {
                // Native-task attribution can depend on a log file that has not been committed to the run store yet.
                cacheable = false;
                int days = scope?.NativeDays ?? (DateTime.Today > day.Date ? 2 : 1);
                var taskRuns = await BgiNativeTasks.QueryDaysAsync(account.Account, day.Date.AddDays(days - 1), days).ConfigureAwait(false);
                taskLinks = BgiNativeTasks.MatchRewards(entries, taskRuns);
                foreach (int index in taskLinks.Keys)
                    if (entries[index].Action == "其他") categories[index] = IncomeKind.DailyReward;
            }
            foreach (int index in MatchDomainCompanions(entries, taskLinks)) categories[index] = IncomeKind.ResinReward;
            bool hasChest = entries.Any(entry => entry.CanAttribute && entry.Action == "宝箱奖励");
            var indexed = entries.Select((entry, index) => (entry, index));
            var jars = indexed.Where(row => row.entry.JarTimeText != null).ToArray();
            var routeSensitiveKills = indexed.Where(row => row.entry.Eligible).ToArray();
            if (hasChest || jars.Length > 0 || routeSensitiveKills.Length > 0)
            {
                string? currentRunId = routeSensitiveKills.Length == 0 ? null :
                    scope == null ? CurrentRun(account.Account) : scope.CurrentRun;
                var windows = await RunRecordStore.QueryLedgerWindowsAsync(account.Account, lo, hi,
                    forIncrementalLinker: true, includeDogfood: hasChest,
                    currentRunId: currentRunId, includeRunHistory: routeSensitiveKills.Length > 0).ConfigureAwait(false);
                cacheable &= windows != null;
                if (windows != null && hasChest)
                    foreach (int index in MoraDogfoodIncome.Match(entries, windows, lo, hi).Keys)
                        categories[index] = IncomeKind.Dogfood;
                if (windows != null)
                {
                    windows.RemoveAll(window => window.Kind == "script");
                    if (jars.Length > 0)
                    {
                        foreach (var (index, link) in MoraRouteIncome.FindJarLinks(
                            jars.Select(row => (row.index, row.entry.Minute, row.entry.JarTimeText!)), windows))
                        {
                            categories[index] = IncomeKind.Jar;
                            jarRouteNames[index] = link.RouteName;
                        }
                    }
                    if (routeSensitiveKills.Length > 0)
                    {
                        windows.RemoveAll(window => window.IsOpen && window.RunId != currentRunId);
                        var matcher = await MoraRouteIncome.KillRouteMatcher.CreateAsync(account.Account, windows).ConfigureAwait(false);
                        var links = MoraRouteIncome.FindKillLinks(routeSensitiveKills.Select(row =>
                            (row.index, row.entry.Minute, row.entry.HasSeconds && row.entry.PullConfirmed)), windows, matcher);
                        // A route confirmed as legendary adds two monsters to the standard count for a 600 receipt.
                        additionalEliteMonsters = 2 * links.Values.Count(link =>
                            MoraClassifier.ClassifyValue(600, link.RouteName) == MoraClassifier.CatLegendaryElite);
                    }
                }
            }
            result[account] = categories.Count == 0 && additionalEliteMonsters == 0 ? composition
                : MoveIncome(composition, categories, jarRouteNames, additionalEliteMonsters);
        }
        return new(result, cacheable);
    }

    private static Composition MoveIncome(Composition composition, Dictionary<int, IncomeKind> categories,
        Dictionary<int, string> jarRouteNames, int additionalEliteMonsters)
    {
        var entries = composition.Entries.ToArray();
        var parts = composition.Parts.ToArray();
        foreach (var (index, kind) in categories)
        {
            var entry = entries[index];
            entries[index] = entry with { Kind = kind, RouteName = jarRouteNames.GetValueOrDefault(index) ?? entry.RouteName };
            if (entry.Kind == kind) continue;
            var old = parts[(int)entry.Kind];
            var changed = parts[(int)kind];
            parts[(int)entry.Kind] = old with { Amount = old.Amount - (entry.Amount ?? 0), RecordCount = old.RecordCount - 1 };
            parts[(int)kind] = changed with { Amount = changed.Amount + (entry.Amount ?? 0), RecordCount = changed.RecordCount + 1 };
        }
        int eliteIndex = (int)IncomeKind.Elite;
        var elite = parts[eliteIndex];
        parts[eliteIndex] = elite with { MonsterCount = elite.MonsterCount + additionalEliteMonsters };
        return composition with { Parts = Array.AsReadOnly(parts), Entries = Array.AsReadOnly(entries) };
    }

    private static (IncomeKind Kind, long? EliteTier, int MonsterCount) Categorize(string action, long? single,
        long? count, long? amount)
    {
        if (action.Length == 0) return (IncomeKind.Unknown, null, 0);
        if (action == "宝箱奖励") return (IncomeKind.Chest, null, 0);
        var rewardKind = BgiNativeTasks.RewardKind(action);
        if (rewardKind == BgiNativeTasks.ClaimKind.Domain) return (IncomeKind.ResinReward, null, 0);
        if (rewardKind != BgiNativeTasks.ClaimKind.None) return (IncomeKind.DailyReward, null, 0);
        // 国服击杀流水的简版格式每笔仅提供 num。概览与移动端按该笔数值归档。
        long? unitValue = action == "击杀怪物奖励" && !single.HasValue && !count.HasValue
            ? amount : MoraClassifier.ResolveSingleMora(single, count, amount);
        string classification = MoraClassifier.Classify(action, unitValue, null);
        return classification switch
        {
            MoraClassifier.CatLegendaryElite or MoraClassifier.CatElite =>
                (IncomeKind.Elite, unitValue, EliteMonsterCount(unitValue, classification)),
            MoraClassifier.CatLegendaryMinion or MoraClassifier.CatMinion => (IncomeKind.Minion, null, 1),
            MoraClassifier.CatNonKill => (IncomeKind.Other, null, 0),
            _ => (IncomeKind.Unknown, null, 0)
        };
    }

    private static int EliteMonsterCount(long? tier, string classification) => tier switch
    {
        600 when classification == MoraClassifier.CatLegendaryElite => 3,
        800 => 4,
        1200 => 2,
        3000 => 3,
        _ => 1
    };

    private static HashSet<int> MatchDomainCompanions(List<Entry> entries, Dictionary<int, BgiNativeTasks.Run>? taskLinks)
    {
        var anchors = new Dictionary<(string Uid, long Second), BgiNativeTasks.ClaimKind?>();
        foreach (var entry in entries)
        {
            if (!entry.CanAttribute || entry.Uid.Length == 0 || !entry.HasSeconds || !entry.PullConfirmed || entry.Amount is not > 0) continue;
            var kind = BgiNativeTasks.RewardKind(entry.Action);
            if (kind == BgiNativeTasks.ClaimKind.None) continue;
            var key = (entry.Uid, entry.Minute / 1000);
            if (!anchors.TryAdd(key, kind)) anchors[key] = null;
        }

        var companions = new HashSet<int>();
        if (!anchors.ContainsValue(BgiNativeTasks.ClaimKind.Domain)) return companions;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!entry.CanAttribute || entry.Uid.Length == 0 || !BgiNativeTasks.IsVerifiedOtherReceipt(entry)
                || taskLinks?.ContainsKey(i) == true) continue;
            long second = entry.Minute / 1000;
            if (!anchors.TryGetValue((entry.Uid, second), out var anchor))
            {
                // An exact match takes precedence. Otherwise there must be one nearby source without a competing reward.
                bool hasBefore = anchors.TryGetValue((entry.Uid, second - 1), out var before) && SameRewardDay(second, second - 1);
                bool hasAfter = anchors.TryGetValue((entry.Uid, second + 1), out var after) && SameRewardDay(second, second + 1);
                if (hasBefore == hasAfter) continue;
                anchor = hasBefore ? before : after;
            }
            if (anchor == BgiNativeTasks.ClaimKind.Domain) companions.Add(i);
        }
        return companions;
    }

    private static bool SameRewardDay(long firstSecond, long secondSecond)
    {
        // Calendar reports use midnight, while the overview composition uses the diary reset hour.
        DateTime first = DateTimeOffset.FromUnixTimeSeconds(firstSecond).LocalDateTime;
        DateTime second = DateTimeOffset.FromUnixTimeSeconds(secondSecond).LocalDateTime;
        int resetHour = DogfoodRecordReader.DayBoundaryHour;
        return first.Date == second.Date && first.AddHours(-resetHour).Date == second.AddHours(-resetHour).Date;
    }

    // Both inputs are ordered by time. Sweep the windows once and retain only the active minute.
    internal static List<Bin> Attribute(string day, List<Entry> entries, List<RunRecordStore.LedgerWindow> windows)
        => AttributeAnalysis(day, entries, windows, null, null).Bins;

    private static Analysis AttributeAnalysis(string day, List<Entry> entries, List<RunRecordStore.LedgerWindow> windows,
        Dictionary<int, BgiNativeTasks.Run>? taskLinks,
        Dictionary<int, (RunRecordStore.LedgerWindow Run, RunRecordStore.LedgerWindow? Route)>? dogfoodLinks,
        MoraRouteIncome.KillRouteMatcher? matcher = null, Dictionary<long, KillAssignment>? assignments = null)
    {
        var active = new List<RunRecordStore.LedgerWindow>();
        var runs = windows.Where(w => w.RouteId.Length == 0).ToDictionary(w => w.RunId);
        var bins = new Dictionary<(string Uid, string Run, string Route, string Category), Bin>();
        var unassigned = new Dictionary<(string Uid, string Action, string Reason, string Category), Unassigned>();
        var resinCompanions = assignments == null ? MatchDomainCompanions(entries, taskLinks) : null;
        var uncertainRoutes = new HashSet<string>(StringComparer.Ordinal);
        int next = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (assignments != null && !entry.Eligible) continue;
            long start = entry.Minute - entry.Minute % 60_000;
            long end = start + 60_000;
            while (next < windows.Count && windows[next].Start < end) active.Add(windows[next++]);
            active.RemoveAll(w => w.End <= start);
            // Keep the minute-wide sweep for older receipts, including those in the same minute.
            IEnumerable<RunRecordStore.LedgerWindow> candidates = active;
            long second = entry.Minute - entry.Minute % 1000;
            bool exact = entry.HasSeconds && entry.PullConfirmed;
            if (exact)
                candidates = active.Where(window => window.Start < second + 1000 && window.End > second);
            var (run, _) = ResolveWindows(candidates, entry.Eligible);
            var kill = entry.Eligible && matcher != null
                ? matcher.Match(run, exact ? second : start, exact ? second + 1000 : end, exact)
                : MoraRouteIncome.KillMatch.None;
            var route = kill.Route;
            if (assignments != null)
            {
                if (route != null)
                    assignments.Add(entry.RowId, new(route.GroupName, route.RouteName, kill.Confidence, kill.Mark));
                else if (run != null && run.Start <= (exact ? second : start) && run.End >= (exact ? second + 1000 : end))
                    assignments.Add(entry.RowId, new(run.GroupName, "", exact ? "high" : "medium",
                        kill.Mark.Length > 0 ? kill.Mark : "group_only"));
                else if (kill.Mark.Length > 0)
                    assignments.Add(entry.RowId, new("", "", "none", kill.Mark));
                else if (run == null && candidates.Any(window => window.RouteId.Length > 0))
                    assignments.Add(entry.RowId, new("", "", "none", "run_overlap"));
                continue;
            }
            string routeId = route?.RouteId ?? "";
            string routeName = route?.RouteName ?? "";
            string category = "";
            if (entry.Link is { } link && runs.TryGetValue(link.RunId, out var linkedRun))
            {
                run = linkedRun;
                routeId = link.RouteId;
                routeName = link.RouteName;
            }
            if (dogfoodLinks != null && dogfoodLinks.TryGetValue(i, out var dogfood))
            {
                run = dogfood.Run;
                routeId = dogfood.Route?.RouteId ?? "";
                routeName = dogfood.Route?.RouteName ?? "";
                category = "狗粮收益";
            }
            var task = taskLinks?.GetValueOrDefault(i);
            if (task != null) category = task.Name == BgiNativeTasks.DomainTask
                ? BgiNativeTasks.ResinRewardCategory : BgiNativeTasks.DailyRewardCategory;
            var rewardKind = BgiNativeTasks.RewardKind(entry.Action);
            if (routeId.Length == 0 && entry.Amount is not 0
                && (entry.Eligible || MoraClassifier.IsKillAction(entry.Action) || entry.JarTimeText != null
                    || dogfoodLinks?.ContainsKey(i) == true))
            {
                if (entry.Eligible && run != null)
                    uncertainRoutes.UnionWith(kill.PossibleRoutes);
                else
                    foreach (var window in candidates)
                        if (window.RouteId.Length > 0 && (run == null || window.RunId == run.RunId))
                            uncertainRoutes.Add(window.RouteId);
            }
            if (rewardKind == BgiNativeTasks.ClaimKind.Domain || resinCompanions!.Contains(i))
                category = BgiNativeTasks.ResinRewardCategory;
            var key = (entry.Uid, task?.Id ?? run?.RunId ?? "", routeId, category);
            if (!bins.TryGetValue(key, out var bin)) bin = new(day, entry.Uid, key.Item2,
                task?.Name ?? run?.GroupName ?? "", key.Item3, routeName, 0, null, 0, category);
            bins[key] = bin with { RecordCount = bin.RecordCount + 1,
                TotalMorale = AddAmount(bin.TotalMorale, entry.Amount),
                MissingAmountCount = bin.MissingAmountCount + (entry.Amount.HasValue ? 0 : 1) };
            if (key.Item2.Length != 0) continue;
            string reason = !entry.CanAttribute ? "无法唯一确认账目角色"
                : rewardKind != BgiNativeTasks.ClaimKind.None ? "未找到唯一的领取记录"
                : entry.Action == "宝箱奖励" ? "缺少可确认的狗粮运行或拾取路线"
                : entry.Eligible ? "缺少唯一可确认的战斗路线"
                : entry.JarTimeText != null ? "无法唯一匹配配置组或路线"
                : "流水来源不足以匹配运行记录";
            var unassignedKey = (entry.Uid, entry.Action, reason, category);
            if (!unassigned.TryGetValue(unassignedKey, out var row))
                row = new(day, entry.Uid, entry.Action, reason, 0, null, 0, category);
            unassigned[unassignedKey] = row with { RecordCount = row.RecordCount + 1,
                TotalMorale = AddAmount(row.TotalMorale, entry.Amount),
                MissingAmountCount = row.MissingAmountCount + (entry.Amount.HasValue ? 0 : 1) };
        }
        return new(bins.Values.ToList(), unassigned.Values.ToList(), uncertainRoutes);
    }

    private static long? AddAmount(long? total, long? amount)
        => amount.HasValue ? checked((total ?? 0) + amount.Value) : total;

    internal static (RunRecordStore.LedgerWindow? Run, RunRecordStore.LedgerWindow? Route) ResolveWindows(
        IEnumerable<RunRecordStore.LedgerWindow> active, bool eligible)
    {
        if (!eligible) return (null, null);
        var runs = active.Where(w => w.RouteId.Length == 0).Take(2).ToArray();
        if (runs.Length != 1) return (null, null);
        var run = runs[0];
        var routes = active.Where(w => w.RouteId.Length > 0 && w.RunId == run.RunId);
        var files = routes.Where(w => w.Kind != "cd_line").Take(2).ToArray();
        if (files.Length > 0) return (run, files.Length == 1 ? files[0] : null);
        var collectCd = routes.Where(w => w.Kind == "cd_line").Take(2).ToArray();
        return (run, collectCd.Length == 1 ? collectCd[0] : null);
    }
}
