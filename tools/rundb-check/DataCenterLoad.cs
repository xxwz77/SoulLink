using System.Diagnostics;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using SoulLink;
using SoulLink.Models;
using SoulLink.RemoteProtocol;
using SoulLink.Services;

internal static class DataCenterLoad
{
    private sealed record Fixture(Account Account, string LogPath, string ExpectedHotkey);
    private sealed record Sample(long Handles, long Managed, long WorkingSet, TimeSpan Cpu, long Pending);

    internal static async Task<int> RunInventoryHotspotAsync()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-InventoryHotspot-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        try
        {
            var cfg = new AppConfig();
            typeof(App).GetProperty("Config", BindingFlags.Static | BindingFlags.Public)!.SetValue(null, cfg);
            var first = Build(root.FullName, cfg, "unused.log", 1);
            var second = Build(root.FullName, cfg, "unused.log", 2);
            const string profile = "profile-0";
            const int profiles = 4, scans = 125;
            DateTime at = DateTime.Today;
            string FilePath(Fixture fixture, string name, int scan) => Path.Combine(
                Path.GetDirectoryName(Path.GetDirectoryName(fixture.LogPath)!)!, "User", "JsScript", "背包扫描",
                "record", name, $"扫描结果-{scan}.txt");
            string Text(DateTime time, int quantity) => FormattableString.Invariant(
                $"背包扫描结果\r\n时间：{time:yyyy-MM-dd HH:mm:ss} 耗时：1.2s\r\n【抽卡资源&摩拉】 1/1 种\r\n摩拉 ×{quantity}\r\n");
            foreach (var fixture in new[] { first, second })
            for (int role = 0; role < profiles; role++)
            for (int scan = 0; scan < scans; scan++)
            {
                string file = FilePath(fixture, $"profile-{role}", scan);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, Text(at.AddMinutes(scan), scan + 1));
            }

            async Task<long?> Latest(Fixture fixture)
            {
                var result = await BgiDataCenter.GetInventoryAsync(fixture.Account.UserName, profile, null);
                if (result.Records.Count != scans) throw new InvalidDataException("Inventory lost a scan after change.");
                return result.Record?.Categories.Single().Items.Single().Count;
            }
            if (await Latest(first) != scans || await Latest(second) != scans)
                throw new InvalidDataException("Inventory fixture parse failed.");
            var timings = new List<double>();
            using var process = Process.GetCurrentProcess();
            var before = ReadSample(process);
            string changed = FilePath(first, profile, scans - 1);
            for (int i = 0; i < 10; i++)
            {
                var time = Stopwatch.StartNew();
                int value = 400 + i;
                string pending = changed + ".partial";
                File.WriteAllText(pending, Text(at.AddMinutes(scans - 1), value));
                File.Move(pending, changed, overwrite: true);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                while (await Latest(first) != value) await Task.Delay(25, deadline.Token);
                timings.Add(time.Elapsed.TotalMilliseconds);
            }
            if (await Latest(second) != scans) throw new InvalidDataException("Another account's same-named inventory changed.");
            var after = ReadSample(process);
            Console.WriteLine($"{profiles * scans} scan files/account, same names across 2 accounts, 10 atomic replacements, CPU {(after.Cpu - before.Cpu).TotalSeconds:F3}s");
            Print("Change to published inventory", timings);
            return 0;
        }
        finally
        {
            BgiDataCenter.StopInventory();
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (root.Parent?.FullName == temp && root.Name.StartsWith("SoulLink-InventoryHotspot-", StringComparison.Ordinal))
                root.Delete(recursive: true);
        }
    }

    internal static async Task<int> RunMoraHotspotAsync(int accounts, bool verifyRevisions)
    {
        if (accounts is not (1 or 4 or 16)) throw new ArgumentOutOfRangeException(nameof(accounts));
        var root = Directory.CreateTempSubdirectory("SoulLink-DataRevisions-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        var mi = new MiyousheStore(() => Path.Combine(root.FullName, "ledger.db"));
        MiyousheStore.Shared = mi;
        try
        {
            DateTime date = DateTime.Today.AddDays(-2);
            DateTime start = date.AddHours(4);
            long AsUnix(DateTime at) => new DateTimeOffset(at).ToUnixTimeMilliseconds();
            var cfg = new AppConfig();
            typeof(App).GetProperty("Config", BindingFlags.Static | BindingFlags.Public)!.SetValue(null, cfg);
            var fixtures = Enumerable.Range(1, accounts).Select(number => Build(root.FullName, cfg, "unused.log", number)).ToArray();
            const string uid = "900000121";
            var scopes = fixtures.Select(fixture => (Account: fixture.Account.UserName, Role: uid)).ToArray();
            var first = scopes[0];
            string region = "cn_fixture";
            MiyousheLedgerEntry Fact((string Account, string Role) scope, string server, DateTime at, long amount) =>
                new(scope.Account, scope.Role, server, at.ToString("yyyy-MM", CultureInfo.InvariantCulture), 2,
                    25, "其他", amount, null, null, at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), AsUnix(at),
                    "{\"source\":\"data-center-load\"}", "fixture", AsUnix(at));

            const int receipts = 800;
            foreach (var (scope, index) in scopes.Select((scope, index) => (scope, index)))
            {
                await mi.SaveRoleAsync(new(scope.Account, scope.Role, region, scope.Account, 60), "{}", AsUnix(start));
                await mi.SaveLedgerFactsAsync(Enumerable.Range(1, receipts)
                    .Select(i => Fact(scope, region, start.AddSeconds(i), index + 1)).ToArray(), []);
            }
            if (verifyRevisions)
            {
                await mi.SaveLedgerFactsAsync([
                    Fact(first, region, start.AddSeconds(-1), 41),
                    Fact(first, region, start.AddDays(1), 850),
                    Fact(first, "os_fixture", start.AddSeconds(5), 9999)
                ], []);
            }
            var warm = await DailyMoraLedger.QueryDiaryCompositionsAsync(scopes, date);
            if (warm?.Count != accounts || scopes.Where((scope, i) => warm[scope].RecordedAmount != receipts * (i + 1)).Any())
                throw new InvalidDataException("Initial per-account/role/region business-day totals are wrong.");

            if (verifyRevisions)
            {
                var repeated = await Task.WhenAll(Enumerable.Range(0, 4)
                    .Select(_ => DailyMoraLedger.QueryDiaryCompositionsAsync(scopes, date)));
                if (repeated.Any(set => scopes.Any(scope => !ReferenceEquals(warm[scope], set[scope]))))
                    throw new InvalidDataException("Unchanged composition did not reuse the committed result.");
                long naturalStart = new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Unspecified), TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
                var expectedNatural = Enumerable.Range(1, receipts)
                    .Select(i => (Time: AsUnix(start.AddSeconds(i)), Qty: 1))
                    .Append((Time: AsUnix(start.AddSeconds(-1)), Qty: 41)).Append((Time: AsUnix(start.AddDays(1)), Qty: 850))
                    .Where(fact => fact.Time >= naturalStart && fact.Time < naturalStart + 86_400_000).Sum(fact => fact.Qty);
                if (warm[first].NaturalDayDetails?.Amount != expectedNatural)
                    throw new InvalidDataException("Chinese natural-day diary differs from expected receipts.");
                var implicitRole = (first.Account, "");
                var inferred = await DailyMoraLedger.QueryDiaryCompositionsAsync([implicitRole], date);
                if (inferred?.GetValueOrDefault(implicitRole)?.RecordedAmount != receipts)
                    throw new InvalidDataException("Implicit single role combined receipts from a different region.");

                await mi.RunAsync(db =>
                {
                    using var tx = db.BeginTransaction();
                    using var cmd = db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE my_ledger_entry SET num=9876 WHERE account=$a;";
                    cmd.Parameters.AddWithValue("$a", first.Account);
                    cmd.ExecuteNonQuery();
                    tx.Rollback();
                    return true;
                }, false);
                if (!ReferenceEquals(warm[first], (await DailyMoraLedger.QueryDiaryCompositionsAsync(scopes, date))[first]))
                    throw new InvalidDataException("A rolled-back ledger write incorrectly invalidated the committed result.");

                await mi.SaveLedgerFactsAsync([Fact(first, region, start.AddSeconds(receipts + 1), 17)], []);
                var next = await DailyMoraLedger.QueryDiaryCompositionsAsync(scopes, date);
                if (next[first].RecordedAmount != receipts + 17 || ReferenceEquals(warm[first], next[first]) ||
                    scopes.Skip(1).Any(scope => !ReferenceEquals(warm[scope], next[scope])))
                    throw new InvalidDataException("A committed ledger change did not invalidate only its own account.");

                RunRecordStore.AddRun(new() { Account = first.Account, RunId = "load-revision", GroupName = "fixture",
                    StartAtMs = AsUnix(start), EndAtMs = AsUnix(start.AddMinutes(2)), State = "Finished" });
                await RunRecordStore.FlushAsync();
                var afterRun = await DailyMoraLedger.QueryDiaryCompositionsAsync(scopes, date);
                if (ReferenceEquals(afterRun[first], next[first]) || scopes.Skip(1).Any(scope => !ReferenceEquals(next[scope], afterRun[scope])))
                    throw new InvalidDataException("A committed run change did not invalidate only its own account.");
                await VerifyRunRevisionTransactionsAsync(first.Account, scopes[1].Account, root.FullName, AsUnix(start));

                string install = Path.GetDirectoryName(Path.GetDirectoryName(fixtures[0].LogPath)!)!;
                string configFile = Path.Combine(install, "User", "config.json");
                if (BgiDataCenter.Get(first.Account).CancelTaskHotkey != fixtures[0].ExpectedHotkey)
                    throw new InvalidDataException("Config initial read failed.");
                string replacement = configFile + ".new";
                File.WriteAllText(replacement, """{"cancelTaskHotkey":"F11"}""");
                File.Move(replacement, configFile, overwrite: true);
                File.Move(Path.Combine(install, "User", "ScriptGroup", "group-0.json"),
                    Path.Combine(install, "User", "ScriptGroup", "changed.json"));
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                while (true)
                {
                    var view = BgiDataCenter.Get(first.Account);
                    if (view.CancelTaskHotkey == "F11" && view.ScriptGroups.Contains("changed") &&
                        !view.ScriptGroups.Contains("group-0")) break;
                    await Task.Delay(20, deadline.Token);
                }
                if (BgiDataCenter.Refresh(first.Account).CancelTaskHotkey != "F11")
                    throw new InvalidDataException("A forced configuration refresh did not read the current config.");
                Console.WriteLine("PASS committed/rolled-back revisions, per-account reuse, region, 04:00/diary day, atomic config replacement and rename.");
                return 0;
            }

            using var process = Process.GetCurrentProcess();
            var before = ReadSample(process);
            var timings = new List<double>();
            var allocationBefore = GC.GetTotalAllocatedBytes();
            for (int i = 0; i < 21; i++)
            {
                long began = Stopwatch.GetTimestamp();
                var parallel = await Task.WhenAll(Enumerable.Range(0, 3)
                    .Select(_ => DailyMoraLedger.QueryDiaryCompositionsAsync(scopes, date)));
                timings.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                if (parallel.Any(result => result?.Count != accounts))
                    throw new InvalidDataException("An entry point got an incomplete composition.");
            }
            var after = ReadSample(process);
            Console.WriteLine($"Accounts {accounts}, {receipts} receipts/account, 63 requests, CPU {(after.Cpu - before.Cpu).TotalSeconds:F3}s, allocated {(GC.GetTotalAllocatedBytes() - allocationBefore) / 1048576.0:F1} MiB");
            Print("3 simultaneous consumer reads", timings);
            return 0;
        }
        finally
        {
            mi.CloseForTest();
            // Cache watchers in the candidate release file handles before the temporary directory is removed.
            typeof(BgiDataCenter).GetMethod("StopConfigurationWatchers", BindingFlags.Static | BindingFlags.NonPublic)?.Invoke(null, null);
            await RunRecordStore.ShutdownAsync();
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (root.Parent?.FullName == temp && root.Name.StartsWith("SoulLink-DataRevisions-", StringComparison.Ordinal))
                root.Delete(recursive: true);
        }
    }

    private static async Task VerifyRunRevisionTransactionsAsync(string user, string other, string root, long now)
    {
        long Revision(string account)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = RunRecordStore.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT revision FROM run_mora_revision WHERE account=$a;";
            query.Parameters.AddWithValue("$a", account);
            return query.ExecuteScalar() is long revision ? revision : 0;
        }
        RunRecordStore.IngestBatch Capture(string rawId, string runId)
        {
            Action collect = () =>
            {
                RunRecordStore.AddRun(new() { Account = user, RunId = runId, GroupName = "committed revision",
                    StartAtMs = now, EndAtMs = now + 100, State = "Finished" });
                RunRecordStore.AddRawEvents([new() { Account = user, RawId = rawId,
                    SrcFile = "fixture.log", TsMs = now, RawText = "revision evidence" }]);
            };
            var capture = typeof(RunRecordStore).GetMethod("CaptureIngest", BindingFlags.Static | BindingFlags.NonPublic)!;
            return (RunRecordStore.IngestBatch)capture.Invoke(null, [collect, user])!;
        }
        var checkpoint = new RunRecordStore.IngestCheckpoint("verify", "prefix", 1, 1, 1);
        string log = Path.Combine(root, "fixture.log");
        long old = Revision(user), unaffected = Revision(other);
        var accepted = Capture("run-revision-one", "run-revision-one");
        if (!await RunRecordStore.CommitIngestAsync(user, log, checkpoint, accepted) ||
            Revision(user) != old + 1 || Revision(other) != unaffected)
            throw new InvalidDataException("Appended raw and run facts must revise the committing account once.");
        var rolledBack = Capture("run-revision-rollback", "run-revision-rollback");
        rolledBack.Writes.Add(_ => throw new InvalidOperationException("Test transaction rollback."));
        if (await RunRecordStore.CommitIngestAsync(user, log, checkpoint, rolledBack) ||
            Revision(user) != old + 1 || Revision(other) != unaffected)
            throw new InvalidDataException("A failed ingest advanced its revision.");
        RunRecordStore.RetryDatabase();
        await RunRecordStore.FlushAsync();
        if (await RunRecordStore.PurgeNoiseRawEventsAsync() != 1 || Revision(user) != old + 2 ||
            Revision(other) != unaffected)
            throw new InvalidDataException("Raw deletion did not revise only its affected account once.");
        Console.WriteLine("PASS run/raw revision shared one commit, rolled-back batch did not revise, scoped raw deletion.");
    }

    internal static async Task<int> RunLogHotspotAsync(int accounts)
    {
        if (accounts is not (1 or 4 or 16)) throw new ArgumentOutOfRangeException(nameof(accounts));
        var root = Directory.CreateTempSubdirectory("SoulLink-LogHotspot-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        try
        {
            DateTime today = DateTime.Today;
            string LogName(DateTime date) => $"better-genshin-impact{date:yyyyMMdd}.log";
            var config = new AppConfig();
            config.Settings.BgiBackfillDays = 7;
            typeof(App).GetProperty("Config", BindingFlags.Static | BindingFlags.Public)!.SetValue(null, config);
            var fixtures = Enumerable.Range(1, accounts)
                .Select(number => Build(root.FullName, config, LogName(today), number)).ToArray();
            foreach (var fixture in fixtures)
            {
                var seed = new StringBuilder();
                AppendRun(seed, fixture, today.AddHours(1), 0);
                File.WriteAllText(fixture.LogPath, seed.ToString());
            }
            string historyFile = Path.Combine(Path.GetDirectoryName(fixtures[0].LogPath)!, LogName(today.AddDays(-1)));
            var history = new StringBuilder(13_000_000);
            for (int i = 0; i < 27_000; i++)
                AppendRun(history, fixtures[0], today.AddDays(-1).AddHours(4).AddSeconds(i), 100_000 + i);
            File.WriteAllText(historyFile, history.ToString());
            long historySize = new FileInfo(historyFile).Length;
            BgiLogCenter.Tick(config.Accounts);
            await RunRecordStore.FlushAsync();
            BgiLogCenter.StopServiceTick();

            var serviceType = typeof(BgiLogCenter);
            var tick = serviceType.GetMethod("ServiceTick", BindingFlags.Static | BindingFlags.NonPublic)!;
            var entries = (IDictionary)serviceType.GetField("Entries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var state = fixtures.Select(fixture => entries[fixture.Account.Id]!).ToArray();
            var entryType = state[0].GetType();
            var dirty = entryType.GetField("Dirty")!;
            var latestTail = entryType.GetField("PublishedTail")!;
            foreach (var entry in state) entryType.GetField("BgiPid")!.SetValue(entry, Environment.ProcessId);
            var samples = new List<double>();
            var ticks = new List<double>();
            var waiting = new Dictionary<(int Fixture, int Marker), long>();
            var measurementGate = new object();
            void TrackPublished()
            {
                lock (measurementGate)
                for (int i = 0; i < state.Length; i++)
                {
                    var tail = (BgiLogTail)latestTail.GetValue(state[i])!;
                    foreach (var pending in waiting.Where(row => row.Key.Fixture == i).ToArray())
                    {
                        string marker = $"配置组 \"{fixtures[i].Account.UserName}-{pending.Key.Marker}\" 执行结束";
                        if (!tail.Lines.Any(line => line.Text.Contains(marker, StringComparison.Ordinal))) continue;
                        samples.Add(Stopwatch.GetElapsedTime(pending.Value).TotalMilliseconds);
                        waiting.Remove(pending.Key);
                    }
                }
            }
            using var process = Process.GetCurrentProcess();
            var before = ReadSample(process);
            const int rounds = 12;
            BgiLogCenter.Changed += TrackPublished;
            try
            {
                for (int round = 1; round <= rounds + 6; round++)
                {
                    long started = Stopwatch.GetTimestamp();
                    if (round <= rounds)
                    for (int i = 0; i < fixtures.Length; i++)
                    {
                        var entry = new StringBuilder();
                        AppendRun(entry, fixtures[i], today.AddHours(2).AddSeconds(round), round);
                        File.AppendAllText(fixtures[i].LogPath, entry.ToString());
                        dirty.SetValue(state[i], 1);
                        lock (measurementGate) waiting.Add((i, round), Stopwatch.GetTimestamp());
                    }
                    tick.Invoke(null, null);
                    ticks.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    await RunRecordStore.FlushAsync();
                    lock (measurementGate)
                        if (round >= rounds && waiting.Count == 0) break;
                    var delay = TimeSpan.FromSeconds(1) - Stopwatch.GetElapsedTime(started);
                    if (delay > TimeSpan.Zero) await Task.Delay(delay);
                }
            }
            finally { BgiLogCenter.Changed -= TrackPublished; }
            var after = ReadSample(process);
            long historyOffset = RunRecordStore.ReadIngestCheckpoint(fixtures[0].Account.Id, historyFile)?.Offset ?? 0;
            Console.WriteLine($"Accounts {accounts}, samples {samples.Count}/{rounds * accounts}, CPU {(after.Cpu - before.Cpu).TotalSeconds:F3}s, history {historyOffset}/{historySize} bytes");
            if (waiting.Count > 0) throw new InvalidDataException("Not all account log markers became visible.");
            Print("Append to Changed event with published log", samples);
            Print("ServiceTick including fixture append", ticks);
            return 0;
        }
        finally
        {
            BgiLogCenter.StopServiceTick();
            BgiLogCenter.Clear();
            await RunRecordStore.ShutdownAsync();
            IngestCursorStore.ShutdownForTest();
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (root.Parent?.FullName == temp && root.Name.StartsWith("SoulLink-LogHotspot-", StringComparison.Ordinal))
                root.Delete(recursive: true);
        }
    }

    internal static async Task<int> CheckLogPaginationAsync()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-LogPagination-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        try
        {
            DateTime date = DateTime.Today;
            string day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string file = "better-genshin-impact" + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log";
            long midnight = new DateTimeOffset(date).ToUnixTimeMilliseconds();
            long start = midnight + 3_600_000;
            string[] accounts = ["log-page-one", "log-page-two"];
            RawEvent Row(string user, int second, string level = "INF") => new()
            {
                Account = user, RawId = $"{user}-{second}", SourceDay = day, SrcFile = file,
                TsMs = start + second * 1000L, ChunkOffset = second, LineNo = second,
                RawText = $"{user} line {second}", Level = level
            };
            foreach (string user in accounts)
            {
                RunRecordStore.AddRun(new()
                {
                    Account = user, RunId = user + "-run", GroupName = "Synthetic log page",
                    StartAtMs = start, EndAtMs = start + 30_000, StartDay = day, EndDay = day,
                    SrcFileStart = file, SrcFileEnd = file, State = "Finished"
                });
                RunRecordStore.AddRawEvents(new[] { Row(user, 5), Row(user, 10, "WRN"), Row(user, 15, "DBG"),
                    Row(user, 20, "error") });
            }
            string staleRun = accounts[0] + "-older-open-run";
            DateTime staleDate = date.AddDays(-5);
            RunRecordStore.AddRun(new()
            {
                Account = accounts[0], RunId = staleRun, GroupName = "Older run",
                StartAtMs = new DateTimeOffset(staleDate.AddHours(1)).ToUnixTimeMilliseconds(),
                StartDay = staleDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                SrcFileStart = "better-genshin-impact" + staleDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log"
            });
            await RunRecordStore.FlushAsync();

            async Task<RunRecordStore.RunLogPage> Page(string user, RunRecordStore.RunLogCursor after = null, int offset = 0,
                BgiLogLevel levels = BgiLogLevel.All)
                => await RunRecordStore.ReadRunLogAsync(user, user + "-run", null, day, file,
                    midnight, midnight + 86_400_000, offset, 2, after, levels)
                    ?? throw new InvalidDataException("Log page unavailable.");
            void Expect(RunRecordStore.RunLogPage page, string user, bool hasMore, params int[] positions)
            {
                if ((page.Next != null) != hasMore || !page.Items.Select(row => row.text)
                    .SequenceEqual(positions.Select(second => $"{user} line {second}")))
                    throw new InvalidDataException("Log page content or continuation did not match.");
            }

            var first = await Task.WhenAll(accounts.Select(user => Page(user)));
            for (int i = 0; i < accounts.Length; i++) Expect(first[i], accounts[i], true, 5, 10);
            Expect(await Page(accounts[0], offset: 2), accounts[0], false, 15, 20);
            var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes("log-page fixture"));
            if (!RemoteFeatureRoutes.TryMatch("GET", "/api/bgi/runs/log", out var route)
                || !RemoteFeatureRoutes.TryNormalizeQuery(route, "?user=" + accounts[0] + "&after=" + Uri.EscapeDataString(cursor),
                    out _, out var query) || query["after"] != cursor)
                throw new InvalidDataException("The relay did not preserve an encoded log continuation.");

            // Simulate older lines discovered by incremental collection while both pages are open.
            foreach (string user in accounts)
                RunRecordStore.AddRawEvents(new[] { Row(user, 7), Row(user, 17, "FATAL") });
            await RunRecordStore.FlushAsync();
            var next = await Task.WhenAll(accounts.Select((user, index) => Page(user, first[index].Next)));
            for (int i = 0; i < accounts.Length; i++)
            {
                Expect(next[i], accounts[i], true, 15, 17);
                Expect(await Page(accounts[i], next[i].Next), accounts[i], false, 20);
            }
            Console.WriteLine("PASS isolated concurrent account pages, offset compatibility, and continuation across earlier backfill.");
            const BgiLogLevel important = BgiLogLevel.Warning | BgiLogLevel.Error | BgiLogLevel.Critical;
            var filtered = await Page(accounts[1], levels: important);
            Expect(filtered, accounts[1], true, 10, 17);
            Expect(await Page(accounts[1], filtered.Next, levels: important), accounts[1], false, 20);
            Expect(await Page(accounts[1], levels: BgiLogLevel.None), accounts[1], false);
            Console.WriteLine("PASS archived log level aliases, filtering before pagination, and an empty selection.");

            RunRecordStore.AddRoute(new()
            {
                RunId = staleRun, RouteId = staleRun + "-route", Name = "Shared source route", Kind = "script",
                StartAtMs = start + 10_000, EndAtMs = start + 17_000, SrcFile = file, State = "Finished"
            });
            RunRecordStore.AddRun(new()
            {
                Account = accounts[0], RunId = accounts[0] + "-same-source-run", GroupName = "Same source run",
                StartAtMs = start + 20_000, StartDay = day, SrcFileStart = file
            });
            await RunRecordStore.FlushAsync();
            Expect(await Page(accounts[0]), accounts[0], false, 5, 7);
            Expect(await Page(accounts[1]), accounts[1], true, 5, 7);
            Console.WriteLine("PASS different source files do not suppress logs; shared file windows stay ambiguous at inclusive boundaries.");

            void AddPick(string user, string kind, string item, int second) =>
                RunRecordStore.AddPickEvent(new()
                {
                    RunId = user + "-run", Kind = kind, Item = item, TsMs = start + second * 1000L,
                    LineNo = second, SrcFile = file
                });
            string firstUser = accounts[0], secondUser = accounts[1];
            AddPick(firstUser, "picked", "first pick", 5);
            AddPick(firstUser, "picked", BgiLogParser.Investigation, 6);
            AddPick(firstUser, "skipped", "skipped item", 7);
            AddPick(secondUser, "no_target", "other account", 8);

            // The queue reads both results before advancing to the following insert.
            var beforePick = RunRecordStore.QueryPickPageAsync(firstUser, null, null, "picked", 1, 0, 1, date);
            AddPick(firstUser, "picked", "second pick", 9);
            var afterPick = RunRecordStore.QueryPickPageAsync(firstUser, null, null, "picked", 1, 1, 1, date);
            var otherPick = RunRecordStore.QueryPickPageAsync(secondUser, null, null, "", 1, 0, 1, date);
            var snapshots = await Task.WhenAll(beforePick, afterPick, otherPick);
            var expected = new[] { (1L, 0L, 1L, "first pick"), (2L, 0L, 1L, "second pick"), (0L, 1L, 0L, "other account") };
            for (int i = 0; i < snapshots.Length; i++)
            {
                var page = snapshots[i] ?? throw new InvalidDataException("Pick page unavailable.");
                if ((page.Counts.Picked, page.Counts.NoTarget, page.Counts.Skipped, page.Items.Single().Item) != expected[i])
                    throw new InvalidDataException("Pick page and counts did not match the same account snapshot.");
            }
            Console.WriteLine("PASS pick page and counts share one snapshot, with account and item filters preserved across a queued insert.");
            return 0;
        }
        finally
        {
            await RunRecordStore.ShutdownAsync();
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (root.Parent?.FullName == temp && root.Name.StartsWith("SoulLink-LogPagination-", StringComparison.Ordinal))
                root.Delete(recursive: true);
        }
    }

    internal static async Task<int> RunAsync(int seconds)
    {
        if (seconds is < 1 or > 3600) throw new ArgumentOutOfRangeException(nameof(seconds));
        var root = Directory.CreateTempSubdirectory("SoulLink-DataCenterLoad-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        try
        {
            DateTime day = DateTime.Today;
            DateTime firstTimestamp = day.AddHours(1);
            long midnight = new DateTimeOffset(day).ToUnixTimeMilliseconds();
            string dayText = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string logFile = "better-genshin-impact" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log";
            var config = new AppConfig();
            config.Settings.RunDbRetentionDays = 7;
            typeof(App).GetProperty("Config", BindingFlags.Static | BindingFlags.Public)!.SetValue(null, config);

            var fixtures = Enumerable.Range(1, 4).Select(number => Build(root.FullName, config, logFile, number)).ToArray();
            foreach (var fixture in fixtures)
            {
                var initial = new StringBuilder();
                for (int i = 0; i < 100; i++) AppendRun(initial, fixture, firstTimestamp.AddSeconds(i), i);
                File.WriteAllText(fixture.LogPath, initial.ToString());
            }
            BgiLogCenter.Tick(config.Accounts);
            await RunRecordStore.FlushAsync();
            for (int i = 0; i < 3; i++)
            {
                BgiLogCenter.Tick(config.Accounts);
                await RunRecordStore.FlushAsync();
            }
            using var process = Process.GetCurrentProcess();
            Sample before = ReadSample(process);
            Console.WriteLine($"Warmed four independent fixtures, duration {seconds}s, starting " + Format(before));

            var timer = Stopwatch.StartNew();
            var tickTimes = new List<double>(seconds);
            var queries = new List<double>(seconds);
            var cachedReads = new List<double>(seconds);
            var peak = before;
            int rawPages = 0, checkedLines = 0;
            for (int i = 0; i < seconds; i++)
            {
                DateTime stamp = firstTimestamp.AddSeconds(100 + i);
                foreach (var fixture in fixtures)
                {
                    var payload = new StringBuilder();
                    AppendRun(payload, fixture, stamp, 100 + i);
                    File.AppendAllText(fixture.LogPath, payload.ToString());
                }

                long start = Stopwatch.GetTimestamp();
                BgiLogCenter.Tick(config.Accounts);
                tickTimes.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);

                start = Stopwatch.GetTimestamp();
                await RunRecordStore.FlushAsync();
                var allRuns = await Task.WhenAll(fixtures.Select(fixture =>
                    RunRecordStore.QueryRunsAsync(fixture.Account.UserName, 2)));
                var pages = fixtures.SelectMany((fixture, index) =>
                {
                    var runs = allRuns[index];
                    if (runs.Count == 0 || runs.Any(r => r.Account != fixture.Account.UserName))
                        throw new InvalidDataException("Unscoped or missing run data.");
                    return Enumerable.Range(0, 2).Select(async page =>
                    {
                        var pageResult = await RunRecordStore.ReadRunLogAsync(fixture.Account.UserName,
                            runs[0].RunId, null, dayText, logFile, midnight, midnight + 86_400_000, page * 3, 3)
                            ?? throw new InvalidDataException("Run log database unavailable.");
                        if (pageResult.Items.Any(row => !row.text.Contains(fixture.Account.UserName, StringComparison.Ordinal)))
                            throw new InvalidDataException("Log page did not match its fixture account.");
                        return pageResult.Items.Count;
                    });
                });
                int[] counts = await Task.WhenAll(pages);
                rawPages += counts.Length;
                checkedLines += counts.Sum();
                queries.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);

                start = Stopwatch.GetTimestamp();
                foreach (var fixture in fixtures)
                {
                    for (int read = 0; read < 10; read++)
                    {
                        var configSnapshot = BgiDataCenter.Get(fixture.Account.UserName);
                        if (configSnapshot.ScriptGroups.Count != 48
                            || configSnapshot.CancelTaskHotkey != fixture.ExpectedHotkey)
                            throw new InvalidDataException("Config directory snapshot changed unexpectedly.");
                    }
                }
                cachedReads.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);

                if (i % 10 == 0 || i + 1 == seconds)
                {
                    Sample snapshot = ReadSample(process);
                    peak = Peak(peak, snapshot);
                    if (i % 60 == 0 || i + 1 == seconds) Console.WriteLine($"sample {i + 1}/{seconds}: " + Format(snapshot));
                }
                TimeSpan delay = TimeSpan.FromSeconds(i + 1) - timer.Elapsed;
                if (delay > TimeSpan.Zero) await Task.Delay(delay);
            }

            await RunRecordStore.FlushAsync();
            foreach (var fixture in fixtures)
            {
                var snap = BgiLogCenter.Snapshot(fixture.Account.Id);
                if (snap == null || snap.Cursor != new FileInfo(fixture.LogPath).Length)
                    throw new InvalidDataException("The ingest cursor did not reach the fixture EOF.");
            }
            Sample after = ReadSample(process);
            Console.WriteLine($"Elapsed {timer.Elapsed.TotalSeconds:F1}s, CPU {(after.Cpu - before.Cpu).TotalSeconds:F3}s");
            Console.WriteLine($"Verified {rawPages} account-scoped page reads, {checkedLines} returned lines");
            Print("Tick", tickTimes);
            Print("SQLite flush, 4 run lists and 8 log pages", queries);
            Print("40 cached config reads", cachedReads);
            Console.WriteLine("Final " + Format(after) + "; sampled peak " + Format(Peak(peak, after)));
            Console.WriteLine("SQLite main + WAL bytes " + Directory.EnumerateFiles(root.FullName, "*.db*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length));
            return 0;
        }
        finally
        {
            BgiLogCenter.StopServiceTick();
            BgiLogCenter.Clear();
            await RunRecordStore.ShutdownAsync();
            IngestCursorStore.ShutdownForTest();
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (root.Parent?.FullName == temp && root.Name.StartsWith("SoulLink-DataCenterLoad-", StringComparison.Ordinal))
                root.Delete(recursive: true);
        }
    }

    private static Fixture Build(string root, AppConfig config, string logFile, int number)
    {
        string name = "load-fixture-" + number;
        string install = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        string logs = Directory.CreateDirectory(Path.Combine(install, "log")).FullName;
        string groups = Directory.CreateDirectory(Path.Combine(install, "User", "ScriptGroup")).FullName;
        string dragons = Directory.CreateDirectory(Path.Combine(install, "User", "OneDragon")).FullName;
        string hotkey = $"F{number}";
        File.WriteAllText(Path.Combine(install, "User", "config.json"), $$"""{"cancelTaskHotkey":"{{hotkey}}"}""");
        for (int i = 0; i < 48; i++)
        {
            File.WriteAllText(Path.Combine(groups, $"group-{i}.json"), "{}");
            File.WriteAllText(Path.Combine(dragons, $"dragon-{i}.json"), "{}");
        }
        var account = new Account { Id = "fixture-" + number, UserName = name };
        config.Accounts.Add(account);
        string executable = Path.Combine(install, "BetterGI.exe");
        File.WriteAllBytes(executable, []);
        config.Settings.BgiPaths[name] = executable;
        config.Settings.BgiPinnedUsers.Add(name);
        return new(account, Path.Combine(logs, logFile), hotkey);
    }

    private static void AppendRun(StringBuilder text, Fixture fixture, DateTime at, int run)
    {
        string group = fixture.Account.UserName + "-" + run;
        Line(at, $"配置组 \"{group}\" 加载完成，共1个脚本，开始执行");
        for (int line = 1; line <= 5; line++)
            Line(at.AddMilliseconds(line * 100), $"交互或拾取:\"白萝卜\" {fixture.Account.UserName}");
        Line(at.AddMilliseconds(650), $"配置组 \"{group}\" 执行结束");
        void Line(DateTime time, string body) => text.Append('[')
            .Append(time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append("] [INF] ").AppendLine(body);
    }

    private static Sample ReadSample(Process process)
    {
        process.Refresh();
        long handles = GetProcessHandleCount(process.Handle, out uint value) ? value : -1;
        return new(handles, GC.GetTotalMemory(false), process.WorkingSet64, process.TotalProcessorTime,
            RunRecordStore.PendingWriteCount);
    }

    private static string Format(Sample s) => $"handles {s.Handles}, managed {s.Managed / 1048576.0:F1} MiB, working set {s.WorkingSet / 1048576.0:F1} MiB, queue {s.Pending}";

    private static Sample Peak(Sample a, Sample b) =>
        new(Math.Max(a.Handles, b.Handles), Math.Max(a.Managed, b.Managed),
            Math.Max(a.WorkingSet, b.WorkingSet), b.Cpu, Math.Max(a.Pending, b.Pending));

    private static void Print(string label, List<double> values)
    {
        values.Sort();
        double At(double p) => values[(int)Math.Ceiling(values.Count * p) - 1];
        Console.WriteLine($"{label}: p50 {At(.50):F2}ms, p95 {At(.95):F2}ms, p99 {At(.99):F2}ms, max {values[^1]:F2}ms");
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessHandleCount(IntPtr process, out uint handles);
}
