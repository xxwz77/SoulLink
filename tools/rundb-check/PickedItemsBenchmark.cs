using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SoulLink;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Views;

internal static class PickedItemsBenchmark
{
    private sealed record Sample(double Milliseconds, long BytesAllocated, int Requests, long PayloadBytes);
    private sealed record Counts(Dictionary<string, Dictionary<string, long>> Items, int Requests, long PayloadBytes = 0);
    private const int DesktopPageSize = 10_000;
    private const int HttpPageSize = 500;
    private static readonly int[] Volume = [12_800, 8_100, 5_400, 4_300, 3_000, 2_400, 1_600, 900, 0];
    private static readonly string[] Names = ["薄荷", "甜甜花", "禽肉", "松果", "兽肉", "日落果", "白萝卜", "胡萝卜", "金鱼草",
        "雾虚花粉", "白铁块", "水晶块", "蘑菇", "风车菊", "清心", "琉璃袋", "星螺", "石珀", "海灵芝", "落落莓"];

    internal static async Task<int> RunAsync()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("SoulLink-PickedItems-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        var day = DateTime.Today.AddDays(-2);
        var accounts = Enumerable.Range(0, Volume.Length).Select(index => new Account
            { Id = $"pickup-fixture-id-{index}", UserName = $"Pickup-Fixture-{index}" }).ToArray();
        var config = new AppConfig();
        config.Accounts.AddRange(accounts);
        typeof(App).GetProperty("Config", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, config);
        string[] users = accounts.Select(LanAgentLogs.RecordAccountFor).ToArray();
        try
        {
            string path = RunRecordStore.DatabasePath;
            Require(Path.GetFullPath(path).StartsWith(root.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "isolated database location");
            RunRecordStore.DiagnosticSink = (tag, error) => { if (error != null) Console.Error.WriteLine($"{tag}: {error}"); };
            await RunRecordStore.FlushAsync();
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Pooling = false }.ToString());
            db.Open();
            var expected = Seed(db, users, day);
            Require(Same(expected, await RunRecordStore.QueryPickedItemsAsync(users, day)), "database vs independently counted fixture");
            Require(Same(expected, (await ReadOldDesktopAsync(users, day)).Items), "old desktop paging vs fixture");
            var displayed = await DesktopRunHistory.ReadPickedItemsAsync(accounts.Append(accounts[0]).ToArray(), day, default);
            Require(displayed.Count == accounts.Length && accounts.Select((account, i) => SameItems(expected[users[i]], displayed[account.Id])).All(x => x),
                "desktop adapter maps storage account to ID once, retains empty account");
            var adjacent = await RunRecordStore.QueryPickedItemsAsync([users[0]], day.AddDays(1));
            Require(adjacent[users[0]].ContainsKey("报告日次日零点") && !adjacent[users[0]].ContainsKey("报告日零点"), "date boundary and cross-day run attribution");
            var previous = await RunRecordStore.QueryPickedItemsAsync([users[0]], day.AddDays(-1));
            Require(previous[users[0]].ContainsKey("报告日前一毫秒") && !previous[users[0]].ContainsKey("报告日零点"), "previous day isolation");
            var alias = await RunRecordStore.QueryPickedItemsAsync([users[0].ToUpperInvariant()], day);
            Console.WriteLine("Uppercase account alias matches stored case: " + (alias.Values.Single().Count != 0));
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try
            {
                await RunRecordStore.QueryPickedItemsAsync(users, day, canceled.Token);
                throw new InvalidDataException("Canceled query was not canceled.");
            }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }

            Console.WriteLine($"Fixture: {accounts.Length} accounts, 3 days, {expected.Values.Sum(items => items.Values.Sum()):N0} valid target-day pickups, " +
                $"{expected[users[0]].Values.Sum():N0} from busiest account; seven paired warmed desktop samples.");
            await CompareAsync("Desktop, all accounts", 7,
                () => ReadOldDesktopAsync(users, day), async () => new(await RunRecordStore.QueryPickedItemsAsync(users, day), 1));
            await CompareAsync("Desktop, busiest account", 7,
                () => ReadOldDesktopAsync([users[0]], day), async () => new(await RunRecordStore.QueryPickedItemsAsync([users[0]], day), 1));

            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            WebServer.Apply(port);
            using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, UseProxy = false })
                { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
            string query = $"/api/bgi/picks?user={Uri.EscapeDataString(accounts[0].UserName)}&kind=picked&date={day:yyyy-MM-dd}";
            var oldHttp = await ReadHttpAsync(http, query, users[0], summary: false);
            var summary = await ReadHttpAsync(http, query, users[0], summary: true);
            Require(summary.Requests == 1 && SameItems(expected[users[0]], summary.Items[users[0]]) &&
                SameItems(oldHttp.Items[users[0]], summary.Items[users[0]]), "HTTP summary vs entire detail pagination");
            foreach (string invalid in new[] { query + "&offset=1", query + "&run=fixture", query + "&route=fixture",
                query.Replace("kind=picked", "kind=skipped"), query[..query.IndexOf("&date=", StringComparison.Ordinal)],
                query.Replace(accounts[0].UserName, "unconfigured-fixture") })
            {
                using var rejected = JsonDocument.Parse(await http.GetByteArrayAsync(invalid + "&summary=items"));
                Require(!rejected.RootElement.GetProperty("ok").GetBoolean(), "API rejects unsupported or unauthorized summary scope");
            }
            await CompareAsync("HTTP loopback, busiest account", 5,
                () => ReadHttpAsync(http, query, users[0], summary: false), () => ReadHttpAsync(http, query, users[0], summary: true));
            WebServer.Stop();

            TestQueryPlans(db, [users[0]], day, expected);
            return 0;
        }
        finally
        {
            WebServer.Stop();
            await RunRecordStore.ShutdownAsync();
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (root.Parent?.FullName == temp && root.Name.StartsWith("SoulLink-PickedItems-", StringComparison.Ordinal))
                root.Delete(recursive: true);
        }
    }

    private static async Task<Counts> ReadOldDesktopAsync(string[] users, DateTime day)
    {
        var result = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        int requests = 0;
        foreach (string user in users)
        {
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);
            for (int offset = 0; ; offset += DesktopPageSize)
            {
                var items = await RunRecordStore.QueryPickFactsAsync(kind: "picked", account: user, offset: offset,
                    limit: DesktopPageSize, day: day);
                requests++;
                foreach (var pick in items)
                    if (pick.Item.Length > 0) Count(counts, pick.Item);
                if (items.Count < DesktopPageSize) break;
            }
            result.Add(user, counts);
        }
        return new(result, requests);
    }

    private static async Task<Counts> ReadHttpAsync(HttpClient http, string query, string user, bool summary)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        long payloadBytes = 0;
        int requests = 0;
        for (int offset = 0; ; offset += HttpPageSize)
        {
            string path = query + (summary ? "&summary=items" : $"&limit={HttpPageSize}&offset={offset}");
            byte[] payload = await http.GetByteArrayAsync(path);
            payloadBytes += payload.Length;
            requests++;
            using var response = JsonDocument.Parse(payload);
            var root = response.RootElement;
            if (!root.GetProperty("ok").GetBoolean()) throw new InvalidDataException(root.GetRawText());
            var rows = root.GetProperty("items");
            foreach (var row in rows.EnumerateArray())
            {
                string item = row.GetProperty("item").GetString();
                if (item.Length == 0) continue;
                if (summary) counts.Add(item, row.GetProperty("count").GetInt64());
                else Count(counts, item);
            }
            if (summary)
            {
                Require(root.GetProperty("summary").GetString() == "items" && root.GetProperty("count").GetInt32() == counts.Count &&
                    root.GetProperty("counts").GetProperty("picked").GetInt64() == counts.Values.Sum(), "HTTP summary response fields");
                break;
            }
            if (rows.GetArrayLength() < HttpPageSize) break;
        }
        return new(new(StringComparer.Ordinal) { [user] = counts }, requests, payloadBytes);
    }

    private static async Task CompareAsync(string label, int repeats, Func<Task<Counts>> old, Func<Task<Counts>> grouped)
    {
        Require(Same((await old()).Items, (await grouped()).Items), label + " warmed outputs");
        var before = new List<Sample>(repeats);
        var after = new List<Sample>(repeats);
        for (int round = 0; round < repeats; round++)
        {
            if (round % 2 == 0) { before.Add(await MeasureAsync(old)); after.Add(await MeasureAsync(grouped)); }
            else { after.Add(await MeasureAsync(grouped)); before.Add(await MeasureAsync(old)); }
        }
        Print(label + " old", before);
        Print(label + " grouped", after);
    }

    private static async Task<Sample> MeasureAsync(Func<Task<Counts>> action)
    {
        long bytes = GC.GetTotalAllocatedBytes(precise: true);
        long start = Stopwatch.GetTimestamp();
        var result = await action();
        return new(Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetTotalAllocatedBytes(precise: true) - bytes,
            result.Requests, result.PayloadBytes);
    }

    private static void Print(string label, List<Sample> samples)
    {
        int median = samples.Count / 2;
        Console.WriteLine($"{label}: {samples.Select(s => s.Milliseconds).Order().ElementAt(median):F2} ms, " +
            $"{samples.Select(s => s.BytesAllocated).Order().ElementAt(median):N0} B allocated, " +
            $"{samples[0].Requests} queries/requests, {samples[0].PayloadBytes:N0} B HTTP JSON body; n={samples.Count}");
    }

    private static void TestQueryPlans(SqliteConnection db, string[] one, DateTime day,
        Dictionary<string, Dictionary<string, long>> expected)
    {
        const string dateFirst = "FROM pick_event p CROSS JOIN run r ON r.run_id=p.run_id";
        const string accountFirst = "FROM json_each($accounts) a CROSS JOIN run r ON r.account=a.value CROSS JOIN pick_event p ON p.run_id=r.run_id";
        const string where = """
            WHERE p.kind='picked' AND p.ts_ms >= $start AND p.ts_ms < $end AND p.item NOT IN ('','调查')
              AND p.ts_ms >= r.start_at_ms AND (r.end_at_ms IS NULL OR p.ts_ms <= r.end_at_ms)
            """;
        string DateFirst() => "SELECT r.account,p.item,COUNT(*) " + dateFirst + " " + where +
            " AND r.account IN (SELECT value FROM json_each($accounts)) GROUP BY r.account,p.item";
        string AccountFirst() => "SELECT r.account,p.item,COUNT(*) " + accountFirst + " " + where +
            " AND r.start_at_ms<$end AND (r.end_at_ms IS NULL OR r.end_at_ms>=$start) GROUP BY r.account,p.item";
        string[] all = expected.Keys.ToArray();
        using var index = db.CreateCommand();
        string[] sparse = [all[^2]];
        long before = UsedBytes();
        MeasurePlan("SQLite current plan, one", DateFirst(), one);
        MeasurePlan("SQLite current plan, sparse", DateFirst(), sparse);
        MeasurePlan("SQLite current plan, all", DateFirst(), all);
        MeasurePlan("SQLite account-first, existing indexes, one", AccountFirst(), one);
        MeasurePlan("SQLite account-first, existing indexes, sparse", AccountFirst(), sparse);
        MeasurePlan("SQLite account-first, existing indexes, all", AccountFirst(), all);
        index.CommandText = "CREATE INDEX bench_pick_running_item ON pick_event(run_id,kind,ts_ms,item);";
        index.ExecuteNonQuery();
        Console.WriteLine($"Candidate covering index adds {UsedBytes() - before:N0} fixture database bytes.");
        MeasurePlan("SQLite account-first plus covering index, one", AccountFirst(), one);
        MeasurePlan("SQLite account-first plus covering index, all", AccountFirst(), all);
        index.CommandText = "DROP INDEX bench_pick_running_item;";
        index.ExecuteNonQuery();
        long beforePartial = UsedBytes();
        index.CommandText = "CREATE INDEX bench_pick_counted_item ON pick_event(run_id,ts_ms,item) WHERE kind='picked' AND item NOT IN ('','调查');";
        index.ExecuteNonQuery();
        Console.WriteLine($"Candidate partial covering index adds {UsedBytes() - beforePartial:N0} fixture database bytes.");
        MeasurePlan("SQLite account-first plus partial index, one", AccountFirst(), one);
        MeasurePlan("SQLite account-first plus partial index, sparse", AccountFirst(), sparse);
        MeasurePlan("SQLite account-first plus partial index, all", AccountFirst(), all);

        long UsedBytes() => (Pragma("page_count") - Pragma("freelist_count")) * Pragma("page_size");
        long Pragma(string pragma)
        {
            index.CommandText = "PRAGMA " + pragma;
            return Convert.ToInt64(index.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        void MeasurePlan(string label, string sql, string[] users)
        {
            using var cmd = db.CreateCommand();
            cmd.Parameters.AddWithValue("$start", Unix(day));
            cmd.Parameters.AddWithValue("$end", Unix(day.AddDays(1)));
            cmd.Parameters.AddWithValue("$accounts", JsonSerializer.Serialize(users));
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            var plan = new List<string>();
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) plan.Add(reader.GetString(3));
            cmd.CommandText = sql;
            var check = users.ToDictionary(user => user, _ => new Dictionary<string, long>(StringComparer.Ordinal), StringComparer.Ordinal);
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) check[reader.GetString(0)].Add(reader.GetString(1), reader.GetInt64(2));
            Require(users.All(user => SameItems(check[user], expected[user])), label + " outputs");
            var samples = new List<double>();
            for (int i = 0; i < 7; i++)
            {
                long start = Stopwatch.GetTimestamp();
                using (var reader = cmd.ExecuteReader()) while (reader.Read()) { _ = reader.GetInt64(2); }
                samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            Console.WriteLine($"{label}: {samples.Order().ElementAt(samples.Count / 2):F2} ms; {string.Join(" / ", plan)}");
        }
    }
    private static long Unix(DateTime at) => new DateTimeOffset(at).ToUnixTimeMilliseconds();
    private static void Count(Dictionary<string, long> items, string item) => items[item] = items.GetValueOrDefault(item) + 1;
    private static bool Same(Dictionary<string, Dictionary<string, long>> left, Dictionary<string, Dictionary<string, long>> right)
        => right != null && left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var items) && SameItems(pair.Value, items));
    private static bool SameItems(Dictionary<string, long> left, Dictionary<string, long> right)
        => left.Count == right.Count && left.All(pair => right.GetValueOrDefault(pair.Key) == pair.Value);
    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException(detail);
    }

    private static Dictionary<string, Dictionary<string, long>> Seed(SqliteConnection db, string[] users, DateTime day)
    {
        var expected = users.ToDictionary(user => user, _ => new Dictionary<string, long>(StringComparer.Ordinal), StringComparer.Ordinal);
        using var transaction = db.BeginTransaction();
        using var run = db.CreateCommand();
        run.Transaction = transaction;
        run.CommandText = "INSERT INTO run(run_id,account,group_name,start_at_ms,end_at_ms,state) VALUES($id,$user,'采集',$start,$end,'Finished');";
        foreach (string parameter in new[] { "$id", "$user", "$start", "$end" }) run.Parameters.AddWithValue(parameter, "");
        using var fact = db.CreateCommand();
        fact.Transaction = transaction;
        fact.CommandText = """
            INSERT INTO pick_event(run_id,route_id,kind,item,ts_ms,line_no,line_offset,src_file,chunk_offset)
            VALUES($id,$route,$kind,$item,$time,$line,0,'better-genshin-impact-fixture.log',1);
            """;
        foreach (string parameter in new[] { "$id", "$route", "$kind", "$item", "$time", "$line" }) fact.Parameters.AddWithValue(parameter, "");
        run.Prepare();
        fact.Prepare();
        int line = 0;
        for (int offset = -1; offset <= 1; offset++)
        for (int account = 0; account < users.Length; account++)
        for (int runIndex = 0; runIndex < 8; runIndex++)
        {
            string user = users[account], id = $"{user}-{offset}-{runIndex}";
            long start = Unix(day.AddDays(offset).AddHours(runIndex * 2 + 1));
            long end = start + 3_600_000;
            InsertRun(id, user, start, end);
            for (int index = runIndex; index < Volume[account]; index += 8)
            {
                string kind = index % 47 == 0 ? "no_target" : index % 11 == 0 ? "skipped" : "picked";
                string item = index % 31 == 0 ? "调查" : index % 67 == 0 ? "" : Names[(index + account + offset + 1) % Names.Length];
                if (kind == "no_target") item = "无有效结果";
                if (kind == "skipped" && index % 2 == 0) item = "不交互";
                InsertFact(id, kind, item, start + index / 8 * 1100);
                if (offset == 0 && kind == "picked" && item.Length > 0 && item != "调查") Count(expected[user], item);
            }
        }
        long midnight = Unix(day);
        InsertRun("window-fixture", users[0], midnight - 20_000, midnight + 40_000);
        InsertFact("window-fixture", "picked", "报告日前一毫秒", midnight - 1);
        InsertFact("window-fixture", "picked", "报告日零点", midnight);
        InsertFact("window-fixture", "picked", "结束时刻仍属于运行", midnight + 40_000);
        InsertFact("window-fixture", "picked", "结束后一毫秒", midnight + 40_001);
        long tomorrow = Unix(day.AddDays(1));
        InsertRun("cross-day-fixture", users[0], tomorrow - 10_000, tomorrow + 10_000);
        InsertFact("cross-day-fixture", "picked", "报告日最后一毫秒", tomorrow - 1);
        InsertFact("cross-day-fixture", "picked", "报告日次日零点", tomorrow);
        foreach (string item in new[] { "报告日零点", "结束时刻仍属于运行", "报告日最后一毫秒" }) Count(expected[users[0]], item);
        // Valid facts exist for a separate unconfigured owner, so a bad scope check would expose them.
        InsertRun("hidden-run", "unconfigured-fixture", midnight + 1, midnight + 10_000);
        InsertFact("hidden-run", "picked", "未授权物品", midnight + 1000);
        transaction.Commit();
        return expected;

        void InsertRun(string id, string user, long start, long end)
        {
            run.Parameters["$id"].Value = id;
            run.Parameters["$user"].Value = user;
            run.Parameters["$start"].Value = start;
            run.Parameters["$end"].Value = end;
            run.ExecuteNonQuery();
        }
        void InsertFact(string id, string kind, string item, long time)
        {
            fact.Parameters["$id"].Value = id;
            fact.Parameters["$route"].Value = id + "-route";
            fact.Parameters["$kind"].Value = kind;
            fact.Parameters["$item"].Value = item;
            fact.Parameters["$time"].Value = time;
            fact.Parameters["$line"].Value = ++line;
            fact.ExecuteNonQuery();
        }
    }
}
