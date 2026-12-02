using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using SoulLink;
using SoulLink.Models;
using SoulLink.RemoteProtocol;
using SoulLink.Services;

internal static class DataCenterLoad
{
    private sealed record Fixture(Account Account, string LogPath, string ExpectedHotkey);
    private sealed record Sample(long Handles, long Managed, long WorkingSet, TimeSpan Cpu, long Pending);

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
            RawEvent Row(string user, int second) => new()
            {
                Account = user, RawId = $"{user}-{second}", SourceDay = day, SrcFile = file,
                TsMs = start + second * 1000L, ChunkOffset = second, LineNo = second,
                RawText = $"{user} line {second}"
            };
            foreach (string user in accounts)
            {
                RunRecordStore.AddRun(new()
                {
                    Account = user, RunId = user + "-run", GroupName = "Synthetic log page",
                    StartAtMs = start, EndAtMs = start + 30_000, StartDay = day, EndDay = day,
                    SrcFileStart = file, SrcFileEnd = file, State = "Finished"
                });
                RunRecordStore.AddRawEvents(new[] { Row(user, 5), Row(user, 10), Row(user, 15), Row(user, 20) });
            }
            await RunRecordStore.FlushAsync();

            async Task<RunRecordStore.RunLogPage> Page(string user, RunRecordStore.RunLogCursor after = null, int offset = 0)
                => await RunRecordStore.ReadRunLogAsync(user, user + "-run", null, day, file,
                    midnight, midnight + 86_400_000, offset, 2, after)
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
                RunRecordStore.AddRawEvents(new[] { Row(user, 7), Row(user, 17) });
            await RunRecordStore.FlushAsync();
            var next = await Task.WhenAll(accounts.Select((user, index) => Page(user, first[index].Next)));
            for (int i = 0; i < accounts.Length; i++)
            {
                Expect(next[i], accounts[i], true, 15, 17);
                Expect(await Page(accounts[i], next[i].Next), accounts[i], false, 20);
            }
            Console.WriteLine("PASS isolated concurrent account pages, offset compatibility, and continuation across earlier backfill.");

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
