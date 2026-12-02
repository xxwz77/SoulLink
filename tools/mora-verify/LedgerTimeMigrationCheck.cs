using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static class LedgerTimeMigrationCheck
{
    private const string Account = "ledger-time-fixture";
    private const string Role = "ledger-time-uid";
    private const string Region = "cn_fixture";
    private const string Source = "ys_ledger/monthDetail";

    internal static async Task<int> RunAsync(string dbDir)
    {
        string path = Path.Combine(dbDir, "miyoushe", "miyoushe.db");
        var original = MiyousheStore.Shared;
        int failures = 0;
        void Check(bool ok, string scenario)
        {
            Console.WriteLine((ok ? "  PASS " : "  FAIL ") + scenario);
            if (!ok) failures++;
        }

        const int migratedVersion = 6;
        var day = new DateTime(2026, 11, 24);
        long At(int hour, int offset, int seconds = 0) =>
            new DateTimeOffset(day.AddHours(hour).AddSeconds(seconds), TimeSpan.FromHours(offset)).ToUnixTimeMilliseconds();
        MiyousheLedgerEntry Row(int id, int amount, string time, long? stored, string source = Source, string month = "2026-11")
            => new(Account, Role, Region, month, 2, id, "击杀怪物奖励", amount, null, null, time, stored,
                JsonSerializer.Serialize(new { time, action_id = id, action = "击杀怪物奖励", num = amount }), source, At(23, 8));

        var legacyLocal = Row(11, 150, "11/24 20:00:02", At(20, -5, 2));
        var facts = new[]
        {
            legacyLocal,
            Row(12, 80, "2026-11-24 07:00:00", At(7, -5)),
            Row(13, 90, "2026-11-24T11:00:03+01:00", At(11, -5, 3)),
            Row(14, 100, "2026-11-24T11:00:03Z", At(11, 0, 3)),
            Row(15, 40, "11/24 10:00:04-02:00", null),
            Row(16, 60, "09:33:33", At(9, -5)),
            Row(17, 50, "11/24 20:00:02", At(20, -5, 2), source: "fixture"),
            Row(18, 55, "11/24 20:00:02", At(20, -5, 2), month: "legacy-unknown-year-11")
        };
        Check(await original.SaveLedgerFactsAsync(facts, new[]
        {
            new MiyousheLedgerDay(Account, Role, "2026-11-24", 2, null, 800, """{"sum":800}""", Source, At(23, 8)),
            new MiyousheLedgerDay(Account, Role, "2026-11-25", 0, null, 700, """{"current_mora":700}""",
                "ys_ledger/monthInfo", At(23, 8)),
            new MiyousheLedgerDay(Account, Role, "2026-11-10", 2, null, 900, """{"sum":900}""", Source, At(23, 8))
        }, stableOccurrences: true) == facts.Length, "建立按旧主机时区写入的隔离数据库");

        var seeded = await original.RunAsync(db =>
        {
            using var sql = db.CreateCommand();
            sql.CommandText = """
                CREATE TABLE my_mora_class(entry_rowid INTEGER PRIMARY KEY);
                CREATE TABLE my_mora_summary(account TEXT,game_uid TEXT);
                INSERT INTO my_mora_class SELECT id FROM my_ledger_entry;
                INSERT INTO my_mora_summary SELECT DISTINCT account,game_uid FROM my_ledger_entry;
                INSERT INTO my_mora_summary VALUES('unaffected','other');
                INSERT INTO my_mora_route_income(entry_rowid,account,game_uid,entry_ts_ms,amount,route_id,checked_at_ms)
                   SELECT id,account,game_uid,ts_ms,num,'old-route',fetched_at_ms FROM my_ledger_entry WHERE ts_ms IS NOT NULL;
                INSERT INTO my_ledger_cursor(account,game_uid,region,year_month,kind,window_start_ms,window_end_ms,page,state_json,generation)
                   VALUES('ledger-time-fixture','ledger-time-uid','cn_fixture','2026-11',2,0,1,1,'{}','affected'),
                   ('unaffected','other','cn_fixture','2026-11',2,0,1,1,'{}','unaffected');
                INSERT INTO my_ledger_stage VALUES('affected',1,'[]',0),('unaffected',1,'[]',0);
                PRAGMA user_version=5;
                """;
            sql.ExecuteNonQuery();
            return true;
        }, false);
        Check(seeded, "为受影响与无关流水建立派生缓存和断点");

        async Task<Dictionary<int, (long Id, long? Time, string Raw, string OriginalTime, string Date)>> Read(MiyousheStore store)
            => await store.RunAsync(db =>
            {
                using var sql = db.CreateCommand();
                sql.CommandText = "SELECT action_id,id,ts_ms,raw_json,time_text,fetched_date FROM my_ledger_entry";
                using var reader = sql.ExecuteReader();
                var rows = new Dictionary<int, (long, long?, string, string, string)>();
                while (reader.Read())
                    rows.Add(reader.GetInt32(0), (reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2),
                        reader.GetString(3), reader.GetString(4), reader.GetString(5)));
                return rows;
            }, null);

        var before = await Read(original);
        var upgraded = new MiyousheStore(() => path);
        MiyousheStore.Shared = upgraded;
        var after = await Read(upgraded);
        Func<int, long> expected = id => id switch
        {
            11 => At(20, 8, 2),
            12 => At(7, 8),
            13 => At(11, 1, 3),
            14 => At(11, 0, 3),
            15 => At(10, -2, 4),
            _ => before[id].Time.Value
        };
        Check(after != null && after.Count == facts.Length &&
            after.All(pair => pair.Value.Time == expected(pair.Key) &&
                (pair.Value.Id,pair.Value.Raw,pair.Value.OriginalTime) ==
                (before[pair.Key].Id,before[pair.Key].Raw,before[pair.Key].OriginalTime)) &&
            after[11].Date == "2026-11-24" && before[11].Date == "2026-11-25",
            "无偏移按 +08:00 修正日期，显式偏移和 Z 共用解析，身份与原文保留，无法识别的时间保留");

        var cache = await upgraded.RunAsync(db =>
        {
            using var sql = db.CreateCommand();
            sql.CommandText = """
                SELECT (SELECT user_version FROM pragma_user_version),
                  (SELECT COUNT(*) FROM my_mora_route_income),
                  (SELECT COUNT(*) FROM my_mora_class),
                  (SELECT COUNT(*) FROM my_mora_summary WHERE account='unaffected'),
                  (SELECT COUNT(*) FROM my_mora_summary WHERE account='ledger-time-fixture'),
                  (SELECT COUNT(*) FROM my_ledger_stage WHERE generation='unaffected'),
                  (SELECT COUNT(*) FROM my_ledger_stage WHERE generation='affected'),
                  (SELECT COUNT(*) FROM my_ledger_cursor),
                  (SELECT COUNT(*) FROM my_ledger_day WHERE day='2026-11-24'),
                  (SELECT COUNT(*) FROM my_ledger_day WHERE day='2026-11-25' AND mora=700),
                  (SELECT COUNT(*) FROM my_ledger_day WHERE day='2026-11-10' AND mora=900);
                """;
            using var reader = sql.ExecuteReader();
            if (!reader.Read()) return Array.Empty<int>();
            return Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt32).ToArray();
        }, []);
        Check(cache.SequenceEqual(new[] { migratedVersion, 4, 4, 1, 0, 1, 0, 1, 0, 1, 1 }),
            "只清理受影响的归属、分类、明细日汇总与分页缓存，保留官方快照和其他日期");

        var reopened = new MiyousheStore(() => path);
        MiyousheStore.Shared = reopened;
        var persisted = await Read(reopened);
        Check(after != null && persisted.SequenceEqual(after), "重新打开迁移后的库保持原结果");

        using var http = new HttpClient(new StablePage(legacyLocal.RawJson));
        var client = new MiyousheClient("fixture", http);
        client.ConfigureTestDelay(0);
        int inserted = -1;
        var naturalDay = new DateTimeOffset(day, TimeSpan.FromHours(8));
        await client.PullLedgerAsync(Account, new() { AccountId = "fixture", DeviceId = "fixture", CookieToken = "fixture" },
            new(Account, Role, Region, "", 60), day, diaryDay: null, (_, added, _) =>
            {
                inserted = added;
                return Task.CompletedTask;
            }, default, detailsSince: naturalDay.LocalDateTime, detailsUntil: naturalDay.AddDays(1).LocalDateTime, skipMonthInfo: true);
        Check(inserted == 0 && (await Read(reopened)).SequenceEqual(after),
            "重拉同一条上游短日期原始记录命中原有 ID，流水未重复入账");
        return failures;
    }

    private sealed class StablePage(string receipt) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string query = request.RequestUri!.Query;
            string item = query.Contains("type=2", StringComparison.Ordinal) && query.Contains("page=1", StringComparison.Ordinal)
                ? receipt : "";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"retcode\":0,\"data\":{\"list\":[" + item + "]}}", Encoding.UTF8, "application/json")
            });
        }
    }
}
