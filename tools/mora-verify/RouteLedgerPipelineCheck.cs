using System.Globalization;
using System.Net;
using System.Text.Json;
using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static class RouteLedgerPipelineCheck
{
    private const string Account = "route-ledger-fixture";
    private const string Uid = "route-role-fixture";
    private const string Region = "cn_gf01";
    private const string Run = "route-ledger-run";
    private const string Previous = "previous-day-route";
    private const string Following = "next-day-route";
    private const string Left = "same-minute-left";
    private const string Right = "same-minute-right";
    private const string CdLine = "cd-line";
    private const string Partial = "partial-minute";

    internal static async Task<int> RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("soullink-route-ledger-check-").FullName;
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root);
        Expect(AppIdentity.DataDir == root, "路线和流水数据库必须隔离");
        var originalStore = MiyousheStore.Shared;
        var store = new MiyousheStore(() => Path.Combine(root, "miyoushe.db"));
        MiyousheStore.Shared = store;
        var day = new DateTime(2026, 11, 20);
        var dayAfter = day.AddDays(1);
        var midnight = new DateTimeOffset(dayAfter);
        var pages = new Pages();
        using var http = new HttpClient(pages);
        var client = new MiyousheClient("route-fixture", http);
        client.ConfigureTestDelay(0);
        try
        {
            await AddRouteWindowsAsync(midnight);
            var delayed = new Receipt(midnight.AddSeconds(2), 200);
            var simultaneous = new Receipt(midnight.AddSeconds(13), 80);
            Receipt[] verified =
            [
                new(midnight.AddMinutes(3), 30, HasSeconds: false),
                new(midnight.AddSeconds(125), 150),
                new(midnight.AddSeconds(95), 135),
                new(midnight.AddSeconds(85), 125),
                new(midnight.AddMinutes(1), 39, HasSeconds: false),
                simultaneous, simultaneous, delayed
            ];
            pages.Receipts = [.. verified, delayed];
            await PullAsync();
            await LinkAsync();
            Expect(await ReadCachedAsync(Previous) == (2, 400),
                "跨午夜的延迟击杀由增量链接写入上一条路线");
            await StoreLegacyWrongLinkAsync();
            var before = await DailyMoraLedger.QueryAnalysisAsync(Account, dayAfter);
            CheckBin(before, Previous, 2, 400);
            CheckBin(before, Following, 2, 160);

            pages.Receipts = verified;
            await PullAsync();
            await LinkAsync();
            var after = await DailyMoraLedger.QueryAnalysisAsync(Account, dayAfter);
            CheckBin(after, Previous, 1, 200);
            var later = await RunMoraDays.LaterReceiptsAsync(Account, day);
            Expect(later.Where(row => row.RouteId == Previous).Sum(row => row.TotalMorale) == 200 &&
                later.Where(row => row.RouteId == Previous).Sum(row => row.RecordCount) == 1,
                "前一天的执行详情可读取次日延迟到账的这一笔收益");
            CheckBin(after, Following, 2, 160);
            CheckBin(after, Right, 1, 135);
            CheckBin(after, CdLine, 1, 150);
            CheckBin(after, "", 3, 194);
            Expect(after.Bins.Sum(row => row.RecordCount) == 8 && after.Bins.Sum(row => row.TotalMorale) == 839 &&
                before.Bins.Sum(row => row.RecordCount) - after.Bins.Sum(row => row.RecordCount) == 1 &&
                before.Bins.Sum(row => row.TotalMorale) - after.Bins.Sum(row => row.TotalMorale) == 200,
                "重复少一笔时，只有相应路线减少原额，真实同秒同额的两笔仍保留");
            Expect(after.UncertainRouteIds.SetEquals([Left, Right, CdLine, Partial]),
                "同一分钟和亚秒路线切换的旧流水不猜归属，部分分钟也不补到路线");
            Expect(await OrphanedRouteCacheAsync() == 0 && await ArchivedAsync() == 1,
                "重复归档与删除该行路线缓存同步完成");

            var filters = await RunRouteFilters.QueryAsync(Account, day, 7);
            Expect(filters.Matches.Any(row => row.RouteId == Previous && !row.FilterIds.Contains("zero_income")) &&
                filters.Matches.Any(row => row.RouteId == Partial && !row.FilterIds.Contains("zero_income")),
                "路线筛选消费日账本，延迟入账和未定收益均不判零收益");

            await PullAsync();
            await LinkAsync();
            var repeated = await DailyMoraLedger.QueryAnalysisAsync(Account, dayAfter);
            Expect(after.Bins.SequenceEqual(repeated.Bins) && await ArchivedAsync() == 1 && await OrphanedRouteCacheAsync() == 0,
                "再次分页不会重建旧链接或重复减少路线收益");
            Expect((await DailyMoraLedger.QueryAnalysisAsync(Account, day)).Bins.Count == 0,
                "跨午夜的延迟入账只计入流水发生的自然日一次");

            var other = new Receipt(midnight.AddSeconds(16), 110);
            await store.SaveLedgerFactsAsync([new(Account, "other-role", Region, "2026-11", 2, 37, "击杀怪物奖励",
                other.Amount, null, null, other.Clock, other.Time.ToUnixTimeMilliseconds(), other.Json,
                "ys_ledger/monthDetail", midnight.ToUnixTimeMilliseconds())], [], stableOccurrences: true);
            var multi = await DailyMoraLedger.QueryAnalysisAsync(Account, dayAfter);
            Expect(multi.Bins.All(row => row.RouteId.Length == 0) && multi.Bins.Sum(row => row.RecordCount) == 9 &&
                multi.Bins.Sum(row => row.TotalMorale) == 949, "两个游戏角色不共用同一账号的路线，流水金额继续完整保留");

            await CheckBackfilledWindowsAsync(store, dayAfter);
            await CheckCombatPhasesAsync(store, dayAfter);
            await LegacyRouteHandoffCheck.RunAsync(store, dayAfter);
            Console.WriteLine("PASS 分页复核、跨午夜延迟入账、路线切换、单路线金额与条数、过期缓存及多角色隔离");
            return 0;
        }
        finally
        {
            client.ConfigureTestDelay(2000);
            await RunRecordStore.ShutdownAsync();
            store.CloseForTest();
            MiyousheStore.Shared = originalStore;
            Directory.Delete(root, recursive: true);
        }

        Task PullAsync() => client.PullLedgerAsync(Account, new() { AccountId = "fixture", CookieToken = "fixture", DeviceId = "fixture" },
            new(Account, Uid, Region, "", 60), day, null, (_, _, _) => Task.CompletedTask, default,
            detailsSince: day, skipMonthInfo: true, detailsUntil: dayAfter.AddDays(1));
        Task LinkAsync() => MoraRouteIncome.UpdateAsync(Account, Uid, default, midnight.AddHours(2));
    }

    private static async Task CheckCombatPhasesAsync(MiyousheStore store, DateTime day)
    {
        const string account = "route-combat-fixture", run = "route-combat-run";
        const string first = "two-fight-route", solo = "no-local-fight-solo", coop = "no-local-fight-coop";
        const string navigation = "navigation-only", failed = "failed-transfer";
        const string priorWithoutTransfer = "unanchored-previous", racingCoopPartner = "unanchored-coop";
        const string oldGroupRoute = "old-group-route", otherRun = "second-combat-run", otherRoute = "other-group-route";
        var begin = new DateTimeOffset(day.AddHours(8));
        long At(double seconds) => begin.AddSeconds(seconds).ToUnixTimeMilliseconds();
        RunRecordStore.AddRun(new() { Account = account, RunId = run, GroupName = "战斗结算验证", State = "Finished",
            StartAtMs = At(0), EndAtMs = At(260) });
        void Route(string id, double start, double end) => RunRecordStore.AddRoute(new()
        {
            RunId = run, RouteId = id, Name = id, Kind = "route", State = "Finished",
            StartAtMs = At(start), EndAtMs = At(end)
        });
        void Evidence(string id, double seconds, BgiRouteEvidenceKind kind)
            => RunRecordStore.AddRouteEvidence(id, At(seconds), kind);
        Route(first, 0, 30);
        Route(solo, 32, 70);
        Route(navigation, 75, 100);
        Route(coop, 106, 140);
        Route(failed, 144, 180);
        Route(priorWithoutTransfer, 190, 205);
        Route(racingCoopPartner, 205, 245);
        Route(oldGroupRoute, 246, 260);
        RunRecordStore.AddRun(new() { Account = account, RunId = otherRun, GroupName = "另一配置组", State = "Finished",
            StartAtMs = At(260), EndAtMs = At(290) });
        RunRecordStore.AddRoute(new() { RunId = otherRun, RouteId = otherRoute, Name = otherRoute, Kind = "route",
            State = "Finished", StartAtMs = At(260), EndAtMs = At(290) });
        Evidence(first, 0, BgiRouteEvidenceKind.Tracking);
        Evidence(first, 5, BgiRouteEvidenceKind.CombatStart);
        Evidence(first, 11, BgiRouteEvidenceKind.CombatEnd);
        Evidence(first, 12, BgiRouteEvidenceKind.TeleportStart);
        Evidence(first, 16, BgiRouteEvidenceKind.TeleportArrival);
        Evidence(first, 20, BgiRouteEvidenceKind.CombatStart);
        Evidence(first, 28, BgiRouteEvidenceKind.CombatEnd);
        Evidence(first, 30, BgiRouteEvidenceKind.RouteCompleted);
        Evidence(solo, 32, BgiRouteEvidenceKind.Tracking);
        Evidence(solo, 33, BgiRouteEvidenceKind.TeleportStart);
        Evidence(solo, 36, BgiRouteEvidenceKind.TeleportRetry);
        Evidence(solo, 38, BgiRouteEvidenceKind.TeleportStart);
        Evidence(solo, 50.5, BgiRouteEvidenceKind.TeleportArrival);
        Evidence(solo, 56, BgiRouteEvidenceKind.CombatIntent);
        Evidence(solo, 70, BgiRouteEvidenceKind.RouteCompleted);
        Evidence(navigation, 75, BgiRouteEvidenceKind.Tracking);
        Evidence(navigation, 100, BgiRouteEvidenceKind.RouteCompleted);
        Evidence(coop, 106, BgiRouteEvidenceKind.CoopTracking);
        Evidence(coop, 108, BgiRouteEvidenceKind.CombatIntent);
        Evidence(coop, 140, BgiRouteEvidenceKind.RouteCompleted);
        Evidence(failed, 144, BgiRouteEvidenceKind.Tracking);
        Evidence(failed, 145, BgiRouteEvidenceKind.TeleportStart);
        Evidence(failed, 170, BgiRouteEvidenceKind.TeleportFailure);
        Evidence(failed, 180, BgiRouteEvidenceKind.RouteStop);
        Evidence(priorWithoutTransfer, 190, BgiRouteEvidenceKind.Tracking);
        Evidence(priorWithoutTransfer, 191, BgiRouteEvidenceKind.CombatStart);
        Evidence(priorWithoutTransfer, 204, BgiRouteEvidenceKind.CombatEnd);
        Evidence(racingCoopPartner, 205, BgiRouteEvidenceKind.CoopTracking);
        Evidence(racingCoopPartner, 207, BgiRouteEvidenceKind.CombatIntent);
        Evidence(oldGroupRoute, 246, BgiRouteEvidenceKind.Tracking);
        Evidence(oldGroupRoute, 247, BgiRouteEvidenceKind.CombatStart);
        Evidence(oldGroupRoute, 259, BgiRouteEvidenceKind.CombatEnd);
        Evidence(oldGroupRoute, 260, BgiRouteEvidenceKind.RouteCompleted);
        Evidence(otherRoute, 260, BgiRouteEvidenceKind.Tracking);
        Evidence(otherRoute, 261, BgiRouteEvidenceKind.TeleportStart);
        Evidence(otherRoute, 280, BgiRouteEvidenceKind.TeleportArrival);
        Evidence(otherRoute, 285, BgiRouteEvidenceKind.CombatIntent);
        await RunRecordStore.FlushAsync();

        MiyousheLedgerEntry Fact(double seconds, long amount)
        {
            var receipt = new Receipt(begin.AddSeconds(seconds), amount);
            return new(account, Uid, Region, "2026-11", 2, 37, "击杀怪物奖励", amount, null, null, receipt.Clock,
                At(seconds), receipt.Json, "ys_ledger/monthDetail", At(290));
        }
        await store.SaveLedgerFactsAsync([
            Fact(6, 10), Fact(8, 15), Fact(14, 20), Fact(25, 25), Fact(31, 30),
            Fact(40, 35), Fact(52, 40), Fact(53, 12), Fact(55, 45), Fact(80, 50), Fact(107, 55),
            Fact(159, 60), Fact(206, 65), Fact(209, 70), Fact(262, 75)
        ], [], stableOccurrences: true);
        await MoraRouteIncome.UpdateAsync(account, Uid, default, begin.AddMinutes(5));
        var results = await DailyMoraLedger.QueryAnalysisAsync(account, day);
        CheckBin(results, first, 7, 175);
        CheckBin(results, solo, 2, 57);
        CheckBin(results, coop, 1, 55);
        CheckBin(results, racingCoopPartner, 1, 70);
        CheckBin(results, navigation, 1, 50);
        Expect(results.Bins.Single(row => row.RunId == run && row.RouteId.Length == 0) is { RecordCount: 2, TotalMorale: 125 },
            "证据不足时保留当前配置组的总账");
        Expect(results.Bins.Single(row => row.RunId == otherRun) is { RouteId.Length: 0, TotalMorale: 75 } &&
            results.Bins.All(row => row.RouteId != oldGroupRoute), "下一配置组的传送不会把流水追贴到旧组");
        Expect(results.UncertainRouteIds.IsSupersetOf([priorWithoutTransfer, racingCoopPartner]),
            "缺少完成传送的联机到账竞争需保留两边候选");
        Expect(await ReadCachedAsync(first) == (7, 175) && await ReadCachedAsync(solo) == (2, 57) &&
            await ReadCachedAsync(coop) == (1, 55), "击杀缓存复用同一个归属判定");
        Expect((await DailyMoraLedger.QueryDiagnosticKillsAsync(account, default)).Values.Count(row => row.RouteName == first) == 7,
            "逐笔诊断与真实路线金额采用同一结算窗口");
    }

    private static async Task CheckBackfilledWindowsAsync(MiyousheStore store, DateTime day)
    {
        const string account = "route-backfill-fixture", run = "route-backfill-run";
        const string first = "原始传奇路线", sibling = "backfilled-overlap", jarRoute = "新路径罐子";
        long begin = new DateTimeOffset(day.AddHours(6)).ToUnixTimeMilliseconds();
        RunRecordStore.AddRun(new()
        {
            Account = account, RunId = run, GroupName = "路线补录", State = "Finished",
            StartAtMs = begin, EndAtMs = begin + 120_000
        });
        void Route(string name, int from, int to) => RunRecordStore.AddRoute(new()
        {
            RunId = run, RouteId = name, Name = name, Kind = "route", State = "Finished",
            StartAtMs = begin + from, EndAtMs = begin + to
        });
        Route(first, 0, 60_000);
        Route(jarRoute, 80_000, 120_000);
        RunRecordStore.AddRouteEvidence(first, begin, BgiRouteEvidenceKind.Tracking);
        RunRecordStore.AddRouteEvidence(first, begin, BgiRouteEvidenceKind.CombatStart);
        RunRecordStore.AddRouteEvidence(first, begin + 60_000, BgiRouteEvidenceKind.CombatEnd);
        await RunRecordStore.FlushAsync();
        MiyousheLedgerEntry Fact(int offset, long amount, bool seconds, string action, int actionId)
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(begin + offset).ToLocalTime();
            var receipt = new Receipt(at, amount, seconds);
            return new(account, Uid, Region, "2026-11", 2, actionId, action, amount, null, null, receipt.Clock,
                begin + offset, JsonSerializer.Serialize(new { time = receipt.Clock, num = amount, action, action_id = actionId }),
                "ys_ledger/monthDetail", begin + 180_000);
        }
        await store.SaveLedgerFactsAsync([
            Fact(0, 600, false, "击杀怪物奖励", 37), Fact(60_000, 150, false, "其他", 93),
            Fact(82_000, 150, true, "其他", 93)
        ], [], stableOccurrences: true);
        await MoraRouteIncome.UpdateAsync(account, Uid, default, DateTimeOffset.FromUnixTimeMilliseconds(begin + 180_000));
        var baseline = await DailyMoraLedger.QueryAnalysisAsync(account, day);
        CheckBin(baseline, first, 1, 600);
        CheckBin(baseline, jarRoute, 1, 150);
        var beforeComposition = (await DailyMoraLedger.QueryDiaryCompositionsAsync([(account, Uid)], day))[(account, Uid)];
        Expect(beforeComposition.Parts.Single(row => row.Kind == DailyMoraLedger.IncomeKind.Elite).MonsterCount == 3,
            "完整覆盖且唯一的传奇路线允许确认 600 档三只");

        // Simulate an old jar link whose route no longer exists, including one link for a minute-only receipt.
        int changed = await store.RunAsync(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"UPDATE my_mora_route_income SET route_id='removed-jar', route_name='已删除罐子'
                WHERE account=$account AND entry_ts_ms >= $jarMinute";
            cmd.Parameters.AddWithValue("$account", account);
            cmd.Parameters.AddWithValue("$jarMinute", begin + 60_000);
            return cmd.ExecuteNonQuery();
        }, -1);
        Expect(changed == 2, "测试应留下两个过期罐子缓存");
        Route(sibling, 30_000, 60_000);
        RunRecordStore.AddRouteEvidence(sibling, begin + 30_000, BgiRouteEvidenceKind.Tracking);
        RunRecordStore.AddRouteEvidence(sibling, begin + 30_000, BgiRouteEvidenceKind.CombatStart);
        RunRecordStore.AddRouteEvidence(sibling, begin + 60_000, BgiRouteEvidenceKind.CombatEnd);
        await RunRecordStore.FlushAsync();

        var current = await DailyMoraLedger.QueryAnalysisAsync(account, day);
        CheckBin(current, jarRoute, 1, 150);
        Expect(current.Bins.All(row => row.RouteId is "" or jarRoute) &&
            current.Bins.Where(row => row.RouteId.Length == 0).Sum(row => row.TotalMorale) == 750 &&
            current.UncertainRouteIds.SetEquals([first, sibling, jarRoute]),
            "新补录的重叠路线使旧分钟缓存失效，分钟罐子保留未归属，秒级罐子进入现存路线");
        var composition = (await DailyMoraLedger.QueryDiaryCompositionsAsync([(account, Uid)], day))[(account, Uid)];
        Expect(composition.Parts.Single(row => row.Kind == DailyMoraLedger.IncomeKind.Jar) is { Amount: 150, RecordCount: 1 } &&
            composition.Parts.Single(row => row.Kind == DailyMoraLedger.IncomeKind.Elite).MonsterCount == 1 &&
            composition.Entries.Single(row => row.Kind == DailyMoraLedger.IncomeKind.Jar).RouteName == jarRoute,
            "摩拉构成显式验证罐子原路线，失效缓存不会产生路线详情");
    }

    private static async Task AddRouteWindowsAsync(DateTimeOffset midnight)
    {
        long At(double seconds) => midnight.AddSeconds(seconds).ToUnixTimeMilliseconds();
        string file = midnight.ToString("'better-genshin-impact'yyyyMMdd'.log'", CultureInfo.InvariantCulture);
        RunRecordStore.AddRun(new()
        {
            Account = Account, RunId = Run, GroupName = "路线流水验证", State = "Finished",
            StartAtMs = At(-240), EndAtMs = At(240)
        });
        void Route(string name, double start, double end, string kind = "route") => RunRecordStore.AddRoute(new()
        {
            RunId = Run, RouteId = name, Name = name, Kind = kind, State = "Finished", SrcFile = file,
            StartAtMs = At(start), EndAtMs = At(end)
        });
        Route(Previous, -240, -180);
        Route(Following, -179, 60);
        Route(Left, 60, 85.5);
        Route(Right, 85.5, 119);
        Route(CdLine, 120, 180, "cd_line");
        Route(Partial, 185, 225);
        void Evidence(string id, double seconds, BgiRouteEvidenceKind kind)
            => RunRecordStore.AddRouteEvidence(id, At(seconds), kind);
        void Fight(string id, double start, double end, double done)
        {
            Evidence(id, start, BgiRouteEvidenceKind.Tracking);
            Evidence(id, start, BgiRouteEvidenceKind.CombatStart);
            Evidence(id, end, BgiRouteEvidenceKind.CombatEnd);
            Evidence(id, done, BgiRouteEvidenceKind.RouteCompleted);
        }
        Fight(Previous, -239, -181, -180);
        Evidence(Following, -179, BgiRouteEvidenceKind.Tracking);
        Evidence(Following, -178, BgiRouteEvidenceKind.TeleportStart);
        Evidence(Following, 10, BgiRouteEvidenceKind.TeleportArrival);
        Evidence(Following, 20, BgiRouteEvidenceKind.CombatStart);
        Evidence(Following, 55, BgiRouteEvidenceKind.CombatEnd);
        Fight(Left, 60, 85, 85.5);
        Fight(Right, 85.5, 115, 119);
        Fight(CdLine, 120, 165, 180);
        Fight(Partial, 185, 220, 225);
        await RunRecordStore.FlushAsync();
    }

    private static void CheckBin(DailyMoraLedger.Analysis result, string route, int count, long amount)
    {
        var bin = result.Bins.SingleOrDefault(row => row.RouteId == route);
        Expect(bin?.RecordCount == count && bin.TotalMorale == amount,
            $"路线 {route} 预期 {count} 条/{amount}，实际 {bin?.RecordCount}/{bin?.TotalMorale}");
    }

    private static Task<(int Count, long Amount)> ReadCachedAsync(string route)
        => MiyousheStore.Shared.RunAsync(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*),COALESCE(SUM(amount),0) FROM my_mora_route_income WHERE route_id=$route";
            cmd.Parameters.AddWithValue("$route", route);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? (reader.GetInt32(0), reader.GetInt64(1)) : (-1, -1L);
        }, (-1, -1L));

    private static Task<int> StoreLegacyWrongLinkAsync()
        => MiyousheStore.Shared.RunAsync(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE my_mora_route_income SET route_id=$following,route_name=$following WHERE route_id=$previous";
            cmd.Parameters.AddWithValue("$following", Following);
            cmd.Parameters.AddWithValue("$previous", Previous);
            return cmd.ExecuteNonQuery();
        }, -1);

    private static Task<int> ArchivedAsync() => CountAsync("SELECT COUNT(*) FROM my_ledger_entry_reconciled");
    private static Task<int> OrphanedRouteCacheAsync() => CountAsync(@"SELECT COUNT(*) FROM my_mora_route_income m
        WHERE NOT EXISTS (SELECT 1 FROM my_ledger_entry e WHERE e.id=m.entry_rowid)");

    private static Task<int> CountAsync(string sql) => MiyousheStore.Shared.RunAsync(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }, -1);

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record Receipt(DateTimeOffset Time, long Amount, bool HasSeconds = true)
    {
        internal string Clock => Time.ToString(HasSeconds ? "yyyy-MM-dd'T'HH:mm:sszzz" : "yyyy-MM-dd'T'HH:mmzzz",
            CultureInfo.InvariantCulture);
        internal string Json => JsonSerializer.Serialize(new { time = Clock, num = Amount, action_id = 37, action = "击杀怪物奖励" });
    }

    private sealed class Pages : HttpMessageHandler
    {
        internal Receipt[] Receipts { get; set; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var query = request.RequestUri.Query[1..].Split('&').Select(item => item.Split('=', 2))
                .ToDictionary(item => item[0], item => item[1]);
            int page = int.Parse(query["page"], CultureInfo.InvariantCulture);
            var receipts = query["type"] == "2" ? Receipts.Skip((page - 1) * 2).Take(2).Select(receipt => receipt.Json) : [];
            string json = "{\"retcode\":0,\"data\":{\"page\":" + page + ",\"list\":[" + string.Join(",", receipts) + "]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
