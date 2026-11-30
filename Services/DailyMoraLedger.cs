using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace SoulLink.Services;

/// <summary>只读日账本。金额取米游社原始流水 num，run/route 只提供归属窗口。</summary>
internal static class DailyMoraLedger
{
    internal sealed record RouteLink(string RunId, string RouteId, string RouteName);
    internal sealed record Entry(string Uid, long Minute, long? Amount, bool Eligible, RouteLink? Link = null,
        string? JarTimeText = null, string Action = "", int ActionId = 0, bool CanAttribute = false,
        bool HasSeconds = false, bool PullConfirmed = false);
    internal sealed record Bin(string Day, string GameUid, string RunId, string GroupName, string RouteId,
        string RouteName, int RecordCount, long? TotalMorale, int MissingAmountCount, string IncomeCategory = "");
    internal sealed record Unassigned(string Day, string GameUid, string Action, string Reason,
        int RecordCount, long? TotalMorale, int MissingAmountCount, string IncomeCategory = "");
    internal sealed record Analysis(List<Bin> Bins, List<Unassigned> Unassigned, HashSet<string> UncertainRouteIds);
    private sealed record RouteTransition(RunRecordStore.LedgerWindow Previous, long ArrivedAt);
    private const long KillReceiptTransitionMs = 5_000;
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
    internal sealed record Composition(Total? Total, long RecordedAmount, int MissingAmountCount,
        IReadOnlyList<IncomePart> Parts, IReadOnlyList<IncomeEntry> Entries, IReadOnlyList<EliteTier> EliteTiers,
        long? Primogems);

    private const string DayEntries = "account=$a COLLATE NOCASE AND kind=2 AND ts_ms >= $lo AND ts_ms < $hi";

    private static (long Start, long End) DayRange(DateTime day, int boundaryHour = 0)
    {
        var start = day.Date.AddHours(boundaryHour);
        return (new DateTimeOffset(start).ToUnixTimeMilliseconds(),
            new DateTimeOffset(start.AddDays(1)).ToUnixTimeMilliseconds());
    }

    internal static async Task<List<Bin>> QueryAsync(string account, DateTime day)
        => (await QueryAnalysisAsync(account, day).ConfigureAwait(false)).Bins;

    internal static async Task<Analysis> QueryAnalysisAsync(string account, DateTime day)
    {
        var (lo, hi) = DayRange(day);
        var entries = await MiyousheStore.Shared.RunAsync<List<Entry>?>(db =>
        {
            using var cmd = db.CreateCommand();
            // BGI 窗口只记 Windows 账号。选中的默认角色可排除没有流水的绑定角色。
            cmd.CommandText = @"WITH ledger_roles AS (SELECT DISTINCT game_uid FROM my_ledger_entry WHERE account=$a COLLATE NOCASE),
                roles AS (SELECT game_uid FROM my_role WHERE account=$a COLLATE NOCASE UNION SELECT game_uid FROM ledger_roles),
                daily AS (SELECT rowid,account,game_uid,ts_ms,num,action,single_mora,count,time_text,action_id,pull_confirmed
                    FROM my_ledger_entry WHERE " + DayEntries + @")
                SELECT d.game_uid,d.ts_ms,d.num,d.action,(SELECT count(*) FROM ledger_roles)=1
                    AND (d.game_uid=$default OR (SELECT count(*) FROM roles)=1),
                    m.run_id,m.route_id,m.route_name,d.single_mora,d.count,d.time_text,d.action_id,d.pull_confirmed FROM daily d
                LEFT JOIN my_mora_route_income m ON m.entry_rowid=d.rowid AND m.account=d.account
                    AND m.game_uid=d.game_uid AND m.entry_ts_ms=d.ts_ms AND m.amount=d.num AND m.route_id<>''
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
                bool jar = canAttribute && MoraRouteIncome.IsIndividualJarReceipt(action, amount,
                    reader.IsDBNull(8) ? null : reader.GetInt64(8), reader.IsDBNull(9) ? null : reader.GetInt64(9));
                RouteLink? link = null;
                if (canAttribute && !reader.IsDBNull(5) && !reader.IsDBNull(7))
                {
                    string routeName = reader.GetString(7);
                    if (kill || (jar && MoraRouteIncome.IsJarRoute(routeName)))
                        link = new(reader.GetString(5), reader.GetString(6), routeName);
                }
                string timeText = reader.GetString(10);
                rows.Add(new(uid, reader.GetInt64(1), amount, canAttribute && kill, link,
                    jar && link == null ? timeText : null, action, reader.GetInt32(11), canAttribute,
                    (kill || action == "宝箱奖励" || BgiNativeTasks.RewardKind(action) != BgiNativeTasks.ClaimKind.None || reader.GetInt32(11) == 93)
                    && BgiNativeTasks.HasSeconds(timeText), reader.GetBoolean(12)));
            }
            return rows;
        }, null).ConfigureAwait(false) ?? throw new InvalidOperationException("米游社流水查询失败");
        if (entries.Count == 0) return new(new(), new(), new(StringComparer.Ordinal));
        var unlinkedJars = entries.Select((entry, index) => (entry, index)).Where(row => row.entry.JarTimeText != null);
        bool hasUnlinkedJars = unlinkedJars.Any();
        bool hasChest = entries.Any(entry => entry.CanAttribute && entry.Action == "宝箱奖励");
        string? currentRunId = BgiLogCenter.CurrentRunForDisplay(AccountStateCenter.GetByUser(account))?.RunId;
        var windows = await RunRecordStore.QueryLedgerWindowsAsync(account, lo, hi, forIncrementalLinker: hasUnlinkedJars,
            includeDogfood: hasChest, currentRunId: currentRunId).ConfigureAwait(false)
            ?? throw new InvalidOperationException("运行窗口查询失败");
        var dogfoodLinks = hasChest ? MoraDogfoodIncome.Match(entries, windows, lo, hi) : null;
        windows.RemoveAll(window => window.Kind == "script");
        if (hasUnlinkedJars)
        {
            var links = MoraRouteIncome.FindJarLinks(
                unlinkedJars.Select(row => (row.index, row.entry.Minute, row.entry.JarTimeText!)), windows);
            foreach (var (index, link) in links) entries[index] = entries[index] with { Link = link };
            windows.RemoveAll(window => (window.IsOpen && window.RunId != currentRunId) || window.Kind == "cd_line");
        }
        var taskLinks = entries.Any(entry => entry.CanAttribute && BgiNativeTasks.RewardKind(entry.Action) != BgiNativeTasks.ClaimKind.None)
            ? BgiNativeTasks.MatchRewards(entries, await BgiNativeTasks.QueryDayAsync(account, day).ConfigureAwait(false)) : null;
        var transitions = await QueryRouteTransitionsAsync(account, entries, windows).ConfigureAwait(false);
        return AttributeAnalysis(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entries, windows,
            taskLinks, dogfoodLinks, transitions);
    }

    internal static Task<Dictionary<string, long>?> QueryCalendarDiaryMoraAsync(string account, DateTime day)
    {
        var (lo, hi) = DayRange(day);
        var (_, endFollowingDay) = DayRange(day.AddDays(1));
        return MiyousheStore.Shared.RunAsync<Dictionary<string, long>?>(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"SELECT game_uid,raw_json,fetched_at_ms FROM my_ledger_day
                WHERE account=$a COLLATE NOCASE AND source='ys_ledger/monthInfo'
                    AND (day=$day OR day=$tomorrow) AND fetched_at_ms >= $lo AND fetched_at_ms < $end
                ORDER BY fetched_at_ms DESC";
            cmd.Parameters.AddWithValue("$a", account);
            cmd.Parameters.AddWithValue("$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$tomorrow", day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$end", endFollowingDay);
            using var reader = cmd.ExecuteReader();
            var totals = new Dictionary<string, long>();
            while (reader.Read())
            {
                string uid = reader.GetString(0);
                string field = reader.GetInt64(2) < hi ? "current_mora" : "last_mora";
                if (!totals.ContainsKey(uid) && ReadSnapshotAmount(reader.GetString(1), field) is long amount)
                    totals.Add(uid, amount);
            }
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
        var (lo, hi) = DayRange(day, DogfoodRecordReader.DayBoundaryHour);
        var (_, midnight) = DayRange(day);
        var data = await MiyousheStore.Shared.RunAsync<Dictionary<(string Account, string Role), (Composition, List<Entry>)>?>(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"WITH daily AS (SELECT rowid,account,game_uid,num,ts_ms,action,single_mora,count,action_id,time_text,pull_confirmed
                    FROM my_ledger_entry WHERE " + DayEntries + @"),
                official AS (SELECT game_uid,mora,primogems,fetched_at_ms,raw_json FROM my_ledger_day
                    WHERE account=$a COLLATE NOCASE AND day=$day AND source='ys_ledger/monthInfo'
                        AND (mora IS NOT NULL OR primogems IS NOT NULL)
                        AND fetched_at_ms >= $lo AND fetched_at_ms < $hi),
                roles AS (SELECT game_uid FROM my_role WHERE account=$a COLLATE NOCASE AND game_uid<>''
                    UNION SELECT game_uid FROM daily WHERE game_uid<>''
                    UNION SELECT game_uid FROM official WHERE game_uid<>''),
                selected(uid) AS (SELECT COALESCE(NULLIF($uid,''),(SELECT MIN(game_uid) FROM roles HAVING COUNT(*)=1))),
                ledger_roles AS (SELECT DISTINCT game_uid FROM my_ledger_entry WHERE account=$a COLLATE NOCASE)
                SELECT 0 AS source,mora,fetched_at_ms AS ts_ms,raw_json,NULL,NULL,NULL,0 AS rowid,NULL,NULL,0,0,0,primogems FROM (
                    SELECT mora,primogems,fetched_at_ms,raw_json FROM official WHERE game_uid=(SELECT uid FROM selected)
                    ORDER BY fetched_at_ms DESC LIMIT 1)
                UNION ALL
                SELECT 1,d.num,d.ts_ms,d.action,d.single_mora,d.count,m.route_name,d.rowid,d.game_uid,d.time_text,d.action_id,d.pull_confirmed,
                    (SELECT count(*) FROM ledger_roles)=1 AND (d.game_uid=$uid OR (SELECT count(*) FROM roles)=1),NULL FROM daily d
                LEFT JOIN my_mora_route_income m ON m.entry_rowid=d.rowid AND m.account=d.account
                    AND m.game_uid=d.game_uid AND m.entry_ts_ms=d.ts_ms AND m.amount=d.num AND m.route_id<>''
                WHERE d.game_uid=(SELECT uid FROM selected)
                ORDER BY source,ts_ms DESC,rowid DESC";
            var accountParam = cmd.Parameters.AddWithValue("$a", "");
            var roleParam = cmd.Parameters.AddWithValue("$uid", "");
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            cmd.Parameters.AddWithValue("$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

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
                long recorded = 0;
                int missing = 0;
                while (reader.Read())
                {
                    if (reader.GetInt32(0) == 0)
                    {
                        official = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                        primogems = reader.IsDBNull(13) ? null : reader.GetInt64(13);
                        if (reader.GetInt64(2) >= midnight)
                        {
                            string snapshot = reader.GetString(3);
                            official = ReadSnapshotAmount(snapshot, "last_mora") ?? official;
                            primogems = ReadSnapshotAmount(snapshot, "last_primogems") ?? primogems;
                        }
                        continue;
                    }
                    long? amount = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                    string action = reader.GetString(3).Trim();
                    long? single = reader.IsDBNull(4) ? null : reader.GetInt64(4);
                    long? count = reader.IsDBNull(5) ? null : reader.GetInt64(5);
                    string? routeName = reader.IsDBNull(6) ? null : reader.GetString(6);
                    var (category, eliteTier, monsterCount) = Categorize(action, single, count, amount, routeName);
                    entries.Add(new(category, reader.GetInt64(2), action, amount,
                        category == IncomeKind.Jar ? routeName : null));
                    int actionId = reader.GetInt32(10);
                    string uid = reader.GetString(8);
                    receipts.Add(new(uid, reader.GetInt64(2), amount, false, Action: action, ActionId: actionId,
                        CanAttribute: uid.Length > 0 && reader.GetBoolean(12),
                        HasSeconds: (category is IncomeKind.DailyReward or IncomeKind.ResinReward or IncomeKind.Chest || actionId == 93)
                            && BgiNativeTasks.HasSeconds(reader.GetString(9)), PullConfirmed: reader.GetBoolean(11)));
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
                compositions[account] = (new(total, recorded, missing, parts, entries, tiers, primogems), receipts);
            }
            return compositions;
        }, null).ConfigureAwait(false);
        if (data == null) return null;
        var result = new Dictionary<(string Account, string Role), Composition>();
        foreach (var (account, (composition, entries)) in data)
        {
            var categories = new Dictionary<int, IncomeKind>();
            Dictionary<int, BgiNativeTasks.Run>? taskLinks = null;
            if (entries.Any(entry => entry.CanAttribute && BgiNativeTasks.IsVerifiedOtherReceipt(entry))
                && entries.Any(entry => entry.CanAttribute && BgiNativeTasks.RewardKind(entry.Action) != BgiNativeTasks.ClaimKind.None))
            {
                int days = DateTime.Today > day.Date ? 2 : 1;
                var taskRuns = await BgiNativeTasks.QueryDaysAsync(account.Account, day.Date.AddDays(days - 1), days).ConfigureAwait(false);
                taskLinks = BgiNativeTasks.MatchRewards(entries, taskRuns);
                foreach (int index in taskLinks.Keys)
                    if (entries[index].Action == "其他") categories[index] = IncomeKind.DailyReward;
            }
            foreach (int index in MatchDomainCompanions(entries, taskLinks)) categories[index] = IncomeKind.ResinReward;
            if (entries.Any(entry => entry.CanAttribute && entry.Action == "宝箱奖励"))
            {
                var windows = await RunRecordStore.QueryLedgerWindowsAsync(account.Account, lo, hi,
                    forIncrementalLinker: true, includeDogfood: true).ConfigureAwait(false);
                if (windows != null)
                    foreach (int index in MoraDogfoodIncome.Match(entries, windows, lo, hi).Keys)
                        categories[index] = IncomeKind.Dogfood;
            }
            result[account] = categories.Count == 0 ? composition : MoveIncome(composition, categories);
        }
        return result;
    }

    private static Composition MoveIncome(Composition composition, Dictionary<int, IncomeKind> categories)
    {
        var entries = composition.Entries.ToArray();
        var parts = composition.Parts.ToArray();
        foreach (var (index, kind) in categories)
        {
            var entry = entries[index];
            entries[index] = entry with { Kind = kind };
            var old = parts[(int)entry.Kind];
            var changed = parts[(int)kind];
            parts[(int)entry.Kind] = old with { Amount = old.Amount - (entry.Amount ?? 0), RecordCount = old.RecordCount - 1 };
            parts[(int)kind] = changed with { Amount = changed.Amount + (entry.Amount ?? 0), RecordCount = changed.RecordCount + 1 };
        }
        return composition with { Parts = parts, Entries = entries };
    }

    private static (IncomeKind Kind, long? EliteTier, int MonsterCount) Categorize(string action, long? single,
        long? count, long? amount, string? routeName)
    {
        if (action.Length == 0) return (IncomeKind.Unknown, null, 0);
        if (action == "宝箱奖励") return (IncomeKind.Chest, null, 0);
        var rewardKind = BgiNativeTasks.RewardKind(action);
        if (rewardKind == BgiNativeTasks.ClaimKind.Domain) return (IncomeKind.ResinReward, null, 0);
        if (rewardKind != BgiNativeTasks.ClaimKind.None) return (IncomeKind.DailyReward, null, 0);
        if (MoraRouteIncome.IsJarReceipt(action, amount) && MoraRouteIncome.IsJarRoute(routeName))
            return (IncomeKind.Jar, null, 0);

        // 国服击杀流水的简版格式每笔仅提供 num。概览与移动端按该笔数值归档。
        long? unitValue = action == "击杀怪物奖励" && !single.HasValue && !count.HasValue
            ? amount : MoraClassifier.ResolveSingleMora(single, count, amount);
        string classification = MoraClassifier.Classify(action, unitValue, routeName);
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

    private static async Task<Dictionary<string, RouteTransition>?> QueryRouteTransitionsAsync(string account,
        List<Entry> entries, List<RunRecordStore.LedgerWindow> windows)
    {
        var killSeconds = entries.Where(entry => entry.Eligible && entry.HasSeconds && entry.PullConfirmed && entry.Link == null)
            .Select(entry => entry.Minute - entry.Minute % 1000).ToHashSet();
        if (killSeconds.Count == 0) return null;

        var previousByRoute = new Dictionary<string, RunRecordStore.LedgerWindow>(StringComparer.Ordinal);
        var choices = new List<RunRecordStore.LedgerWindow>();
        foreach (var group in windows.Where(window => window.Kind == "route").GroupBy(window => window.RunId))
        {
            RunRecordStore.LedgerWindow? previous = null;
            foreach (var route in group)
            {
                if (!route.IsOpen && previous is { IsOpen: false }
                    && previous.End <= route.Start && route.Start < previous.End + KillReceiptTransitionMs)
                {
                    long firstSecond = route.Start - route.Start % 1000;
                    long until = Math.Min(route.End, previous.End + KillReceiptTransitionMs);
                    for (long second = firstSecond; second + 1000 <= until; second += 1000)
                    {
                        if (!killSeconds.Contains(second)) continue;
                        previousByRoute.Add(route.RouteId, previous);
                        choices.Add(route);
                        break;
                    }
                }
                previous = route;
            }
        }
        if (choices.Count == 0) return null;

        var arrived = await RunRecordStore.QueryInitialRouteTeleportsAsync(account, choices).ConfigureAwait(false);
        return arrived?.ToDictionary(pair => pair.Key, pair => new RouteTransition(previousByRoute[pair.Key], pair.Value),
            StringComparer.Ordinal);
    }

    // Both inputs are ordered by time. Sweep the windows once and retain only the active minute.
    internal static List<Bin> Attribute(string day, List<Entry> entries, List<RunRecordStore.LedgerWindow> windows)
        => AttributeAnalysis(day, entries, windows, null, null).Bins;

    private static Analysis AttributeAnalysis(string day, List<Entry> entries, List<RunRecordStore.LedgerWindow> windows,
        Dictionary<int, BgiNativeTasks.Run>? taskLinks,
        Dictionary<int, (RunRecordStore.LedgerWindow Run, RunRecordStore.LedgerWindow? Route)>? dogfoodLinks,
        Dictionary<string, RouteTransition>? transitions = null)
    {
        var active = new List<RunRecordStore.LedgerWindow>();
        var runs = windows.Where(w => w.RouteId.Length == 0).ToDictionary(w => w.RunId);
        var bins = new Dictionary<(string Uid, string Run, string Route, string Category), Bin>();
        var unassigned = new Dictionary<(string Uid, string Action, string Reason, string Category), Unassigned>();
        var resinCompanions = MatchDomainCompanions(entries, taskLinks);
        var uncertainRoutes = new HashSet<string>(StringComparer.Ordinal);
        int next = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            long start = entry.Minute - entry.Minute % 60_000;
            long end = start + 60_000;
            while (next < windows.Count && windows[next].Start < end) active.Add(windows[next++]);
            active.RemoveAll(w => w.End <= start);
            // Keep the minute-wide sweep for older receipts, including those in the same minute.
            IEnumerable<RunRecordStore.LedgerWindow> candidates = active;
            long second = entry.Minute - entry.Minute % 1000;
            if (entry.HasSeconds && entry.PullConfirmed)
                candidates = active.Where(window => window.Start < second + 1000 && window.End > second);
            var (run, route) = ResolveWindows(candidates, entry.Eligible);
            if (entry.Eligible && entry.Link == null && entry.HasSeconds && entry.PullConfirmed && route != null
                && transitions?.TryGetValue(route.RouteId, out var edge) == true
                && second >= edge.Previous.End && second + 1000 <= edge.Previous.End + KillReceiptTransitionMs
                && second + 1000 <= edge.ArrivedAt)
                route = edge.Previous;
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
                foreach (var window in candidates)
                    if (window.RouteId.Length > 0 && (run == null || window.RunId == run.RunId))
                        uncertainRoutes.Add(window.RouteId);
            }
            if (rewardKind == BgiNativeTasks.ClaimKind.Domain || resinCompanions.Contains(i))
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
                : entry.Eligible || entry.JarTimeText != null ? "无法唯一匹配配置组或路线"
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
