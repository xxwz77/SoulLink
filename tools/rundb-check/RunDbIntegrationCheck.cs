using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using SoulLink;
using SoulLink.Models;
using SoulLink.Services;

/// <summary>
/// 集成验收（t4）：RunRecordHost（启动重建 / 留存清理）+ BgiLogCenter 挂载点 + 只读查询落库结果。
///
/// ★ 只用产品代码（ProjectReference SoulLink.csproj），不复制实现、不做桩替换。
/// ★ 隔离：SOULLINK_DATA_DIR / SOULLINK_CONFIG 由调用方指向 %TEMP% 沙箱；
///   账号绑定的 BGI 路径也指向 %TEMP% 假目录（log 下放真实日志内容的副本）。
///
/// 用法：
///   RunDbCheck.exe hostonly
///   RunDbCheck.exe feed  &lt;账号&gt; &lt;假BGI.exe&gt; [expectPicks]
///   RunDbCheck.exe purge &lt;账号&gt; &lt;假BGI.exe&gt;
/// </summary>
public static class RunDbIntegrationCheck
{
    static int fails;
    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + what);
        if (!ok) fails++;
    }

    private static int CheckRunResume()
    {
        var at = new DateTime(2026, 1, 12, 12, 10, 15, 123, DateTimeKind.Local);
        long start = new DateTimeOffset(at).ToUnixTimeMilliseconds();
        var history = new RunRecord
        {
            RunId = "first", GroupName = "同名配置组", StartAtMs = start, State = "Interrupted",
            EndAtMs = start + 5000, DurMs = 5000, Detail = "中断"
        };
        var active = new BgiLogCenter.CurrentGroupLog(history.GroupName, at, history.RunId) { RuntimeConfirmed = true };
        Check(active.ForDisplay(history) is { State: "Running", EndAtMs: null, DurMs: 0, Detail: "" },
            "同一轮恢复后显示运行中");
        Check(history.State == "Interrupted" && history.EndAtMs == start + 5000, "没有改写历史");
        Check(!active.MatchesActiveRecord(history with { RunId = "another" }), "同名不同运行 ID 不合并");
        Check(!active.MatchesActiveRecord(history with { DaySplit = true }), "跨天分段保持原状");
        Check(!active.MatchesActiveRecord(history with { State = "Finished" }) &&
              !active.MatchesActiveRecord(history with { State = "Failed" }), "完成和失败保留终态");
        Check(!(active with { RuntimeConfirmed = false }).MatchesActiveRecord(history), "没有运行时确认不能恢复中断");
        var unnamed = active with { RunId = null };
        Check(unnamed.MatchesActiveRecord(history) &&
              !unnamed.MatchesActiveRecord(history with { StartAtMs = start + 1 }) &&
              !(unnamed with { StartedAt = DateTime.MinValue }).MatchesActiveRecord(history),
            "没有运行 ID 时，同名且起始时间精确一致才恢复中断");
        return fails == 0 ? 0 : 1;
    }

    private static int CheckTrayRestore()
    {
        // Two isolated configurations avoid running a real Windows session scan in this test process.
        var serviceConfig = typeof(AccountStateCenter).GetField("_timerConfig", BindingFlags.NonPublic | BindingFlags.Static)!;
        serviceConfig.SetValue(null, new AppConfig());
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        int notifications = 0;
        int uiThread = Environment.CurrentManagedThreadId;
        int callbackThread = uiThread;
        void Observer()
        {
            callbackThread = Environment.CurrentManagedThreadId;
            if (Interlocked.Increment(ref notifications) == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                serviceConfig.SetValue(null, new AppConfig());
            }
            else
            {
                serviceConfig.SetValue(null, null);
                done.Set();
            }
        }
        AccountStateCenter.Changed += Observer;
        try
        {
            AccountStateCenter.SetUiVisible(false);
            AccountStateCenter.SetUiVisible(true);
            if (!entered.Wait(TimeSpan.FromSeconds(5)) || callbackThread == uiThread) return 1;
            for (int i = 0; i < 20; i++)
            {
                AccountStateCenter.SetUiVisible(false);
                AccountStateCenter.SetUiVisible(true);
            }
            release.Set();
            if (!done.Wait(TimeSpan.FromSeconds(5)) || notifications != 2) return 1;
            Console.WriteLine("PASS restore returns before a blocked snapshot subscriber, 20 restores coalesced into one follow-up");
            return 0;
        }
        finally
        {
            release.Set();
            serviceConfig.SetValue(null, null);
            AccountStateCenter.Changed -= Observer;
        }
    }

    static void UseConfig(string user, int retention)
    {
        var cfg = new AppConfig();
        cfg.Settings.RunDbRetentionDays = retention;
        if (!string.IsNullOrEmpty(user)) cfg.Accounts.Add(new Account { Id = "acc-" + user, UserName = user });
        typeof(App).GetProperty("Config", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, cfg);
    }

    public static int Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("SOULLINK_LAN_TEST_HELPER") == "1" && args.Length == 0)
        { Thread.Sleep(TimeSpan.FromSeconds(75)); return 0; }
        if (args.Length == 2 && args[0] == "lan-agent") return LanAgentRoundTrip.RunAsync(args[1]).GetAwaiter().GetResult();
        string mode = args.Length > 0 ? args[0] : "hostonly";
        try
        {
            if (mode == "missing-log") return MissingLog();
            if (mode == "incremental-log") return IncrementalLog();
            if (mode == "incremental-commit") return IncrementalCommit();
            if (mode == "archive-routes") return ArchiveRoutes();
            if (mode == "db-lifecycle") return DbLifecycle();
            if (mode == "coop-gains") return CoopGains();
            if (mode == "dogfood-settlement") return DogfoodSettlement(args[1]);
            if (mode == "data-center-load") return DataCenterLoad.RunAsync(args.Length > 1 ? int.Parse(args[1]) : 960).GetAwaiter().GetResult();
            if (mode == "log-hotspot") return DataCenterLoad.RunLogHotspotAsync(int.Parse(args[1])).GetAwaiter().GetResult();
            if (mode == "picked-items") return PickedItemsBenchmark.RunAsync().GetAwaiter().GetResult();
            if (mode == "mora-hotspot") return DataCenterLoad.RunMoraHotspotAsync(int.Parse(args[1]), false).GetAwaiter().GetResult();
            if (mode == "inventory-hotspot") return DataCenterLoad.RunInventoryHotspotAsync().GetAwaiter().GetResult();
            if (mode == "data-revisions") return DataCenterLoad.RunMoraHotspotAsync(4, true).GetAwaiter().GetResult();
            if (mode == "log-pagination") return DataCenterLoad.CheckLogPaginationAsync().GetAwaiter().GetResult();
            if (mode == "binding-access") return BindingAccess();
            if (mode == "run-resume") return CheckRunResume();
            if (mode == "module-layout") return ModuleLayoutCheck.Run();
            if (mode == "experimental-module") return ExperimentalModuleRepositoryCheck.Run(args.Skip(1).ToArray());
            if (mode == "community-sdk") return CommunityDeveloperKitCheck.RunAsync().GetAwaiter().GetResult();
            if (mode == "flow-delivery") return FlowNotificationDeliveryCheck.RunAsync().GetAwaiter().GetResult();
            if (mode == "qq-rdp") return QqRdpCommandCheck.RunAsync().GetAwaiter().GetResult();
            if (mode == "web-cache") return WebIndexCacheCheck.Run(args[1]);
            if (mode == "workbench-relay") return WorkbenchRelayCheck.Run();
            if (mode == "stream-buffer") return StreamBufferCheck.Run();
            if (mode == "tray-restore") return CheckTrayRestore();
            if (mode == "web-access") return WebAccess(args.ElementAtOrDefault(1));
            if (mode == "hostonly") return HostOnly();
            if (mode == "feed") return Feed(args[1], args[2],
                args.Length > 3 && args[3].Equals("expectPicks", StringComparison.OrdinalIgnoreCase));
            if (mode == "purge") return Purge(args[1], args[2]);
            if (mode == "web") return Web(args[1], args[2], int.Parse(args[3]), args[4]);
            Console.WriteLine("unknown mode: " + mode);
            return 2;
        }
        catch (Exception ex)
        {
            Console.WriteLine("EXCEPTION: " + ex);
            return 3;
        }
    }

    static int ArchiveRoutes()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-ArchiveRoutes-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        const string run = "historic", user = "archive-user", date = "2026-12-01", file = "better-genshin-impact20261201.log";
        var start = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        RunRecordStore.AddRun(new() { Account=user, GroupName="档案路线验证", RunId=run, StartAtMs=start, EndAtMs=start+100_000,
            SrcFileStart=file, SrcFileEnd=file, StartDay=date, EndDay=date, State="Finished" });
        RunRecordStore.AddRoute(new() { RunId=run, RouteId="keep-id", Name="A.json", Kind="route",
            StartAtMs=start+1_000, SrcFile=file, State="Running", PickCount=7 });
        RunRecordStore.AddRoute(new() { RunId=run, RouteId="conflict", Name="other.json", Kind="route",
            StartAtMs=start+32_000, EndAtMs=start+38_000, SrcFile=file, State="Finished" });
        var raw = new List<RawEvent>();
        void Line(int second, string tag, string message) => raw.Add(new() { Account=user,
            SrcFile=file, SourceDay=date, TsMs=start+1000*second, RawId="line-"+second, LineOffset=second,
            Anchor=tag, RawText=message });
        void Map(int begins, int ends, string name)
        {
            Line(begins,"map_tracking",$"→ 开始执行地图追踪任务: \"{name}.json\"");
            Line(ends,"script_end",$"→ 脚本执行结束: \"{name}.json\"");
        }
        Line(1,"route_start","进入路线循环 count=1 route=\"A.json\"");
        Map(2,10,"A"); Map(11,20,"B"); Map(31,39,"C");
        Line(41,"map_tracking","→ 开始执行地图追踪任务: \"unclosed.json\"");
        Line(45,"script_end","→ 脚本执行结束: \"different.json\"");
        RunRecordStore.AddRawEvents(raw);
        RunRecordStore.FlushAsync().GetAwaiter().GetResult();
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=RunRecordStore.DatabasePath, Pooling=false }.ToString()))
        {
            db.Open();
            using var old = db.CreateCommand(); old.CommandText="PRAGMA user_version=1"; old.ExecuteNonQuery();
            BgiRouteArchiveRepair.Upgrade(db);
            BgiRouteArchiveRepair.Upgrade(db);
        }
        var routes = RunRecordStore.QueryRoutesAsync(run).GetAwaiter().GetResult();
        Check(routes.Any(r => r.RouteId=="keep-id" && r.EndAtMs==start+10_000 && r.PickCount==7),
            "legacy open route closed without changing its ID or picks");
        Check(routes.Any(r => r.RouteId==RunRecordStore.MakeRouteId(run,"route","B.json",start+11_000) &&
            r.EndAtMs==start+20_000), "missing, fully witnessed execution recovered");
        Check(routes.Count==3, "conflicting, mismatched and duplicate executions excluded");
        RunRecordStore.ShutdownAsync().GetAwaiter().GetResult();
        root.Delete(recursive: true);
        return fails;
    }

    // ── ① 宿主启动 + 配置归一 ───────────────────────────────────────
    // Run from a fresh process: product config, SQLite and the fake install all stay under TEMP.
    static int MissingLog()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-Ingest-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        const string user = "offline-log-fixture";
        UseConfig(user, 7);
        var cfg = App.Config;
        var acc = cfg.Accounts[0];
        string exe = Path.Combine(root.FullName, "BetterGI.exe");
        cfg.Settings.BgiPaths[user] = exe;
        cfg.Settings.BgiPinnedUsers.Add(user);
        string log = Path.Combine(root.FullName, "log", "better-genshin-impact" + DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".log");
        int changes = 0;
        BgiLogCenter.Changed += () => changes++;
        void Tick() => BgiLogCenter.Tick(new[] { acc });
        try
        {
            for (int i = 0; i < 30; ++i) Tick();
            Check(changes == 1 && BgiLogCenter.Snapshot(acc.Id)?.LogFile == "", "30 missing ticks: only initial state change");
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            File.WriteAllText(log, "[01:02:03] [INF] offline fixture first line\n");
            Thread.Sleep(30_100); // exercise real backoff via the normal entry point
            Tick();
            var first = BgiLogCenter.Snapshot(acc.Id);
            Check(first?.LogFile == log && first.Cursor == new FileInfo(log).Length && first.Tail.Count == 1, "recovered file parsed to EOF");
            File.Delete(log);
            // The live reader finishes its queued write before detaching the deleted source on the next tick.
            RunRecordStore.FlushAsync().GetAwaiter().GetResult();
            Tick();
            Check(BgiLogCenter.Snapshot(acc.Id)?.LogFile == "", "deletion detaches active file");
            File.WriteAllText(log, "[02:03:04] [INF] new file prefix\n[02:03:05] [INF] new file suffix\n");
            Thread.Sleep(30_100);
            Tick();
            var rebuilt = BgiLogCenter.Snapshot(acc.Id);
            Check(rebuilt?.Tail.Count == 2 && rebuilt.Tail[0].Text.Contains("new file prefix"), "larger same-name replacement parsed from byte zero");
            Tick();
            Check(BgiLogCenter.Snapshot(acc.Id)?.LastSeq == rebuilt?.LastSeq, "unchanged file does not replay lines");
            return fails;
        }
        finally
        {
            BgiLogCenter.StopServiceTick();
            BgiLogCenter.Clear();
            try { root.Delete(true); } catch (IOException) { Console.WriteLine("temp fixture: " + root.FullName); }
        }
    }

    static int IncrementalLog()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-Ingest-Integration-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        const string user = "incremental-log-fixture";
        UseConfig(user, 7);
        var config = App.Config;
        var accounts = config.Accounts;
        var today = DateTime.Today;

        string Install(string directory, DateTime day, string text)
        {
            string logDirectory = Directory.CreateDirectory(Path.Combine(root.FullName, directory, "log")).FullName;
            string file = Path.Combine(logDirectory, $"better-genshin-impact{day:yyyyMMdd}.log");
            File.WriteAllText(file, text);
            return file;
        }

        void Bind(string name) => config.Settings.BgiPaths[user] = Path.Combine(root.FullName, name, "BetterGI.exe");
        void Tick() => BgiLogCenter.Tick(accounts);
        BgiLogSnapshot Snapshot() => BgiLogCenter.Snapshot(accounts[0].Id);
        bool TailContains(string text, bool last = false) => Snapshot()?.Tail is { Count: > 0 } tail &&
            (last ? tail[^1] : tail[0]).Text.Contains(text, StringComparison.Ordinal);

        try
        {
            const string incomplete = "[01:01:02] [INF] 第二";
            string original = Install("original", today, "[01:01:01] [INF] 第一行\n" + incomplete);
            _ = Install("original", today.AddDays(-1),
                "[00:10:00.000] [INF] 配置组 \"历史残尾\" 加载完成，共1个脚本，开始执行\n历史半行");
            Bind("original");
            config.Settings.BgiPinnedUsers.Add(user);

            Tick();
            Check(Snapshot()?.Tail.Count == 1, "live EOF keeps the unfinished line out of the published snapshot");
            RunRecordStore.FlushAsync().GetAwaiter().GetResult();
            File.AppendAllText(original, "行\n");
            Tick();
            Check(TailContains("第二行", last: true), "live append completes the same line");

            File.AppendAllText(original, "[01:01:03.400] [DBG] TaskControl\n");
            Tick();
            File.AppendAllText(original, "first body\nsecond body\n[01:01:04] [WARNING] header\nwarn body\n[01:01:05] next\nplain body\n");
            Tick();
            var levels = Snapshot().Tail.TakeLast(7).ToArray();
            Check(levels.Select(line => line.DisplayLevel).SequenceEqual(new[] { "DBG", "DBG", "DBG", "WARNING", "WARNING", "", "" }),
                "display level follows the header across chunks and resets on an untagged timestamp");
            Check(levels[1].Level == "" && levels[1].Original == "first body" && levels[4].Level == "",
                "continuation display does not rewrite trigger level or raw log");

            RunRecordStore.FlushAsync().GetAwaiter().GetResult();
            var history = RunRecordStore.QueryRunsAsync(user, 7).GetAwaiter().GetResult();
            Check(history.Any(run => run.GroupName == "历史残尾" && run.EndAtMs.HasValue),
                "historical EOF closes its open run even when the last line is unfinished");

            string replacement = Path.Combine(root.FullName, "replacement.log");
            string oldText = File.ReadAllText(original);
            File.WriteAllText(replacement, oldText.Replace("第一行", "新首行").Replace("第二行", "新末行"));
            File.SetLastWriteTime(replacement, File.GetLastWriteTime(original));
            File.Move(replacement, original, overwrite: true);
            Tick();
            Check(TailContains("新首行"),
                "same-path, same-length replacement starts from its new first line");
            RunRecordStore.FlushAsync().GetAwaiter().GetResult();

            _ = Install("other", today, "[02:01:01] [INF] 独立日志文件首行\n[02:01:02] [INF] 独立日志文件末行\n");
            Bind("other");
            Tick();
            Check(TailContains("独立日志文件首行"),
                "rebinding the same daily filename in a different directory starts from byte zero");
            return fails;
        }
        finally
        {
            BgiLogCenter.StopServiceTick();
            BgiLogCenter.Clear();
            RunRecordHost.Shutdown();
            try { root.Delete(true); } catch (IOException) { Console.WriteLine("temp fixture: " + root.FullName); }
        }
    }

    static int IncrementalCommit()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-Ingest-Commit-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        const string user = "commit-fixture";
        UseConfig(user, 7);
        var config = App.Config;
        config.Settings.BgiPinnedUsers.Add(user);
        config.Settings.BgiPaths[user] = Path.Combine(root.FullName, "BetterGI.exe");
        string logDirectory = Directory.CreateDirectory(Path.Combine(root.FullName, "log")).FullName;
        string path = Path.Combine(logDirectory, $"better-genshin-impact{DateTime.Today:yyyyMMdd}.log");
        File.WriteAllText(path, "[01:00:00.001] [WRN] first committed warning 中文\n");
        long oldOffset = new FileInfo(path).Length;

        long ReadOrExecute(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = RunRecordStore.DatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        void Tick() => BgiLogCenter.Tick(config.Accounts);
        void Flush() => RunRecordStore.FlushAsync().GetAwaiter().GetResult();
        long Offset() => ReadOrExecute("SELECT byte_offset FROM bgi_ingest_progress");
        long RawCount() => ReadOrExecute("SELECT COUNT(*) FROM raw_event");
        long PickCount() => ReadOrExecute("SELECT COUNT(*) FROM pick_event");

        try
        {
            Tick();
            Flush();
            Check(Offset() == oldOffset && RawCount() == 1, "first batch commits its raw row and cursor together");

            _ = ReadOrExecute("""
                CREATE TRIGGER stop_fixture_pick BEFORE INSERT ON pick_event
                BEGIN SELECT RAISE(ABORT, 'fixture write failure'); END;
                """);
            File.AppendAllText(path, """
                [01:00:01.001] [INF] 配置组 "事务测试" 加载完成，共1个脚本，开始执行
                [01:00:02.001] [INF] 交互或拾取:"白萝卜"
                [01:00:03.001] [INF] 配置组 "事务测试" 执行结束
                """ + "\n");
            long nextOffset = new FileInfo(path).Length;
            Tick();
            try { Flush(); } catch (InvalidOperationException) { }
            Check(!RunRecordStore.IsHealthy && Offset() == oldOffset && RawCount() == 1 && PickCount() == 0 &&
                ReadOrExecute("SELECT COUNT(*) FROM run") == 0,
                "a failed pick insert rolls back its preceding raw rows and run together with the cursor");

            _ = ReadOrExecute("DROP TRIGGER stop_fixture_pick");
            RunRecordStore.RetryDatabase();
            Flush();
            Tick();
            Flush();
            long rawBeforeRestart = RawCount();
            Check(Offset() == nextOffset && rawBeforeRestart > 1 && PickCount() == 1,
                "database recovery retries the same batch once and commits the saved byte boundary");

            // Re-create the in-memory reader before its diagnostic cursor mirror is refreshed.
            BgiLogCenter.Clear();
            File.AppendAllText(path, "[01:00:04.001] [WRN] warning after restart\n");
            Tick();
            Flush();
            Check(Offset() == new FileInfo(path).Length && RawCount() == rawBeforeRestart + 1 && PickCount() == 1,
                "restart resumes at the authoritative cursor and does not discard the first new raw row");
            Check(ReadOrExecute("SELECT byte_offset FROM raw_event WHERE raw_text LIKE '%warning after restart%'") == nextOffset,
                "the archived warning stores its absolute byte position");

            BgiLogCenter.ForceFullRescan(user);
            Tick();
            Flush();
            Check(RawCount() == rawBeforeRestart + 1 && PickCount() == 1,
                "replaying the file in a different chunk layout keeps raw and pick keys stable");

            long activeStart = new DateTimeOffset(DateTime.Today.AddHours(1).AddSeconds(5)).ToUnixTimeMilliseconds();
            RunRecordStore.AddRun(new RunRecord
            {
                Account = user, GroupName = "恢复组", StartAtMs = activeStart,
                RunId = RunRecordStore.MakeRunId(user, "恢复组", activeStart), SrcFileStart = Path.GetFileName(path)
            });
            Flush();
            long beforeEnd = Offset();
            _ = ReadOrExecute("""
                CREATE TRIGGER stop_fixture_end BEFORE UPDATE OF end_at_ms ON run
                WHEN OLD.group_name='恢复组' BEGIN SELECT RAISE(ABORT, 'fixture terminal failure'); END;
                """);
            File.AppendAllText(path, "[01:00:06.000] [INF] 配置组 \"恢复组\" 执行结束\n");
            Tick();
            try { Flush(); } catch (InvalidOperationException) { }
            Check(!RunRecordStore.IsHealthy && Offset() == beforeEnd &&
                ReadOrExecute("SELECT COUNT(*) FROM run WHERE group_name='恢复组' AND end_at_ms IS NULL") == 1,
                "closing a restored run participates in the same checkpoint transaction");
            _ = ReadOrExecute("DROP TRIGGER stop_fixture_end");
            RunRecordStore.RetryDatabase();
            Flush();
            Tick();
            Flush();
            Check(Offset() == new FileInfo(path).Length &&
                ReadOrExecute("SELECT COUNT(*) FROM run WHERE group_name='恢复组' AND end_at_ms IS NOT NULL") == 1,
                "the recovered terminal record closes the stored run before advancing its cursor");

            File.AppendAllText(path, """
                [01:00:07.000] [INF] 配置组 "路线续采" 加载完成，共1个脚本，开始执行
                [01:00:08.000] [INF] → 开始执行地图追踪任务: "断点路线.json"
                [01:00:09.000] [INF] 交互或拾取:"白萝卜"
                """ + "\n");
            Tick();
            Flush();
            var running = RunRecordStore.QueryRunsAsync(user, 7).GetAwaiter().GetResult().Single(run => run.GroupName == "路线续采");
            var route = RunRecordStore.QueryRoutesAsync(running.RunId).GetAwaiter().GetResult().Single();
            Check(!route.EndAtMs.HasValue &&
                RunRecordStore.QueryPickEventsAsync(running.RunId, route.RouteId).GetAwaiter().GetResult().Count == 1,
                "first pickup is committed against the open route before the simulated restart");

            BgiLogCenter.StopServiceTick();
            BgiLogCenter.Clear();
            typeof(RunRecordCollector).GetMethod("ResetForTest", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            File.AppendAllText(path, """
                [01:00:10.000] [INF] 交互或拾取:"薄荷"
                [01:00:11.000] [INF] → 脚本执行结束: "断点路线.json"
                [01:00:12.000] [INF] 配置组 "路线续采" 执行结束
                """ + "\n");
            Tick();
            Flush();
            var resumed = RunRecordStore.QueryRoutesAsync(running.RunId).GetAwaiter().GetResult().Single();
            var picks = RunRecordStore.QueryPickEventsAsync(running.RunId, route.RouteId).GetAwaiter().GetResult();
            Check(resumed.RouteId == route.RouteId && resumed.EndAtMs.HasValue && resumed.State == "Finished" &&
                resumed.PickCount == 2 && picks.Select(pick => pick.Item).SequenceEqual(new[] { "白萝卜", "薄荷" }),
                "rebuilding the collector restores the exact route and both pickups before closing it");
            return fails;
        }
        finally
        {
            BgiLogCenter.StopServiceTick();
            BgiLogCenter.Clear();
            RunRecordHost.Shutdown();
            try { root.Delete(true); } catch (IOException) { Console.WriteLine("temp fixture: " + root.FullName); }
        }
    }

    static int HostOnly()
    {
        UseConfig("A4", 7);
        Console.WriteLine("==== 配置归一（RunRecordHost.NormalizeRetentionDays）====");
        Check(RunRecordHost.NormalizeRetentionDays(7) == 7, "留存 7 原样");
        Check(RunRecordHost.NormalizeRetentionDays(0) == 7, "旧配置缺字段/0 → 默认 7");
        Check(RunRecordHost.NormalizeRetentionDays(-5) == 7, "留存负数 → 默认 7");
        Check(RunRecordHost.NormalizeRetentionDays(365) == 365, "留存 365 保留");
        Check(RunRecordHost.NormalizeRetentionDays(9999) == 365, "留存 >365 → 365");

        Console.WriteLine("==== 宿主启动（幂等）====");
        RunRecordHost.Start();
        RunRecordHost.Start();
        Check(RunRecordHost.StartCount == 1, "RunRecordHost.Start 幂等（StartCount=1）");
        Check(RunRecordHost.RetentionDays == 7, "RetentionDays 读到配置 7");

        // 缺失字段的老配置行为：默认值 7（属性初始值，JsonSerializer 缺失即保留）
        var json = "{\"Version\":1,\"Settings\":{}}";
        var parsed = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json);
        Check(parsed!.Settings.RunDbRetentionDays == 7, "反序列化旧配置（无该字段）→ 默认 7");

        Thread.Sleep(1500);
        Console.WriteLine("purge@start rows=" + RunRecordHost.LastPurgedRows
            + " at=" + RunRecordHost.LastPurgeAt.ToString("HH:mm:ss") + " healthy=" + RunRecordStore.IsHealthy);
        Console.WriteLine("db=" + RunRecordStore.DatabasePath);
        Check(RunRecordStore.IsHealthy, "数据库健康（建库成功）");
        RunRecordHost.Shutdown();
        Console.WriteLine(fails == 0 ? "ALL PASSED" : "FAILURES=" + fails);
        return fails;
    }

    // ── ② 走唯一日志入口驱动采集，然后回查库 ─────────────────────────
    static int Feed(string user, string fakeExe, bool expectPicks)
    {
        UseConfig(user, 7);
        RunRecordHost.Start();
        Thread.Sleep(800);

        Console.WriteLine("==== 绑定与唯一入口 ====");
        BgiPathResolver.Pin(user, fakeExe);
        Check(BgiPathResolver.IsPinned(user), "账号 " + user + " 已绑定（IsPinned=true）");
        string todayLog = BgiLogWatcher.FindTodayLog(fakeExe);
        Check(todayLog.Length > 0, "FindTodayLog 命中今天日志: " + todayLog);

        var accounts = new List<Account> { App.Config.Accounts[0] };
        for (int i = 0; i < 12; i++) { BgiLogCenter.Tick(accounts); Thread.Sleep(250); }
        RunRecordStore.FlushAsync().Wait(10000);

        Console.WriteLine("==== 查库（RunRecordStore 查询门面）====");
        var runs = RunRecordStore.QueryRunsAsync(user, 7).Result;
        Console.WriteLine("runs=" + runs.Count);
        foreach (var r in runs)
            Console.WriteLine("  RUN group=" + r.GroupName + " start=" + Ms(r.StartAtMs)
                + " end=" + (r.EndAtMs.HasValue ? Ms(r.EndAtMs.Value) : "-")
                + " state=" + r.State + " scripts=" + r.ScriptCount + " picks=" + r.Picks
                + " exp=" + r.Exp + " mora=" + r.Mora + " cross=" + r.IsCrossDay
                + " backfill=" + r.IsBackfilled + " durSec=" + (r.DurMs / 1000));
        Check(runs.Count > 0, "挂载点产出运行记录（run 行 > 0）");

        int routes = 0, withPicks = 0, errs = 0, totalPicks = 0;
        foreach (var r in runs)
        {
            foreach (var rt in RunRecordStore.QueryRoutesAsync(r.RunId).Result)
            {
                routes++; totalPicks += rt.PickCount;
                if (rt.PickCount > 0) withPicks++;
                Console.WriteLine("  ROUTE kind=" + rt.Kind + " name=" + Trunc(rt.Name, 42)
                    + " state=" + rt.State + " picks=" + rt.PickCount
                    + " detail=" + Trunc(rt.PickDetail, 70)
                    + " parent=" + (string.IsNullOrEmpty(rt.ParentRouteId) ? "-" : "y")
                    + " durSec=" + (rt.DurMs / 1000));
            }
            foreach (var e in RunRecordStore.QueryErrorsAsync(r.RunId).Result)
            {
                errs++;
                Console.WriteLine("  ERR " + e.Level + " type=" + Trunc(e.ExceptionType, 40)
                    + " msg=" + Trunc(e.Message, 56) + " detailLen=" + e.Detail.Length);
            }
        }
        Console.WriteLine("routes=" + routes + " routesWithPicks=" + withPicks
            + " totalPicks=" + totalPicks + " errors=" + errs);
        Check(routes > 0, "路线/脚本明细落库（route 行 > 0）");
        Check(errs > 0, "报错详情落库（err 行 > 0）");
        if (expectPicks) Check(withPicks > 0, "逐路线拾取详情落库（pickCount>0 的路线存在）");

        Console.WriteLine("==== 重启重扫幂等 ====");
        int runsBefore = runs.Count, routesBefore = routes, errsBefore = errs;
        BgiLogCenter.Clear();
        for (int i = 0; i < 12; i++) { BgiLogCenter.Tick(accounts); Thread.Sleep(250); }
        RunRecordStore.FlushAsync().Wait(10000);
        int runsAfter = 0, routesAfter = 0, errsAfter = 0;
        foreach (var r in RunRecordStore.QueryRunsAsync(user, 7).Result)
        {
            runsAfter++;
            routesAfter += RunRecordStore.QueryRoutesAsync(r.RunId).Result.Count;
            errsAfter += RunRecordStore.QueryErrorsAsync(r.RunId).Result.Count;
        }
        Console.WriteLine("after rescan runs=" + runsAfter + " routes=" + routesAfter + " errs=" + errsAfter);
        Check(runsAfter == runsBefore, "重扫后 run 行数不变 (" + runsBefore + ")");
        Check(routesAfter == routesBefore, "重扫后 route 行数不变 (" + routesBefore + ")");
        Check(errsAfter == errsBefore, "重扫后 err 行数不变 (" + errsBefore + ")");

        RunRecordHost.Shutdown();
        Console.WriteLine(fails == 0 ? "ALL PASSED" : "FAILURES=" + fails);
        return fails;
    }

    // ── ③ 留存清理：造 7 天前与 7 天内的数据，跑一次 PurgeOlderThan ──
    static int Purge(string user, string fakeExe)
    {
        UseConfig(user, 7);
        RunRecordHost.Start();

        // 等启动清理跑完，再播种 —— 否则「启动清理」和「显式清理」会抢同一批行，
        // 删除数被前一次吃掉（这是测试竞态，不是产品缺陷）。
        var waitStart = DateTime.UtcNow;
        while (RunRecordHost.LastPurgeAt == DateTime.MinValue && DateTime.UtcNow - waitStart < TimeSpan.FromSeconds(15))
            Thread.Sleep(100);
        Console.WriteLine("启动清理已完成: rows=" + RunRecordHost.LastPurgedRows
            + " at=" + RunRecordHost.LastPurgeAt.ToString("HH:mm:ss"));
        RunRecordStore.FlushAsync().Wait(10000);

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long day = 86_400_000L;

        // 有意造三组：8 天前（该删）、6 天前（该留）、10 天前的陈旧 open 行（该删）
        Seed(user, "旧·八天前", now - 8 * day, now - 8 * day + 3_000_000L, "Finished");
        Seed(user, "新·六天前", now - 6 * day, now - 6 * day + 3_000_000L, "Finished");
        Seed(user, "陈旧·十天前未结束", now - 10 * day, null, "Running");
        RunRecordStore.FlushAsync().Wait(10000);

        var before = RunRecordStore.QueryRunsAsync(user, 365).Result;
        Console.WriteLine("清理前 run 行=" + before.Count);
        foreach (var r in before)
            Console.WriteLine("  " + r.GroupName + " end=" + (r.EndAtMs.HasValue ? Ms(r.EndAtMs.Value) : "open")
                + " state=" + r.State);

        int deleted = RunRecordHost.PurgeOnceAsync("验收").GetAwaiter().GetResult();
        RunRecordStore.FlushAsync().Wait(10000);
        var after = RunRecordStore.QueryRunsAsync(user, 365).Result;
        Console.WriteLine("PurgeOlderThanAsync(7) 删除行=" + deleted
            + "  LastPurgedRows=" + RunRecordHost.LastPurgedRows);
        Console.WriteLine("清理后 run 行=" + after.Count);
        foreach (var r in after)
            Console.WriteLine("  " + r.GroupName + " end=" + (r.EndAtMs.HasValue ? Ms(r.EndAtMs.Value) : "open")
                + " state=" + r.State);

        Check(deleted >= 2, "8 天前 + 10 天前 open 行被删除（deleted>=2，实际 " + deleted + "）");
        bool kept6 = false, removed8 = true, removedOpen = true;
        foreach (var r in after)
        {
            if (r.GroupName == "新·六天前") kept6 = true;
            if (r.GroupName == "旧·八天前") removed8 = false;
            if (r.GroupName == "陈旧·十天前未结束") removedOpen = false;
        }
        Check(kept6, "6 天前的记录保留（在留存期内）");
        Check(removed8, "8 天前的记录已删除（超出 7 天留存）");
        Check(removedOpen, "10 天前的陈旧 open 行已删除");

        // 幂等：再跑一次不应再删任何东西
        int again = RunRecordHost.PurgeOnceAsync("验收-幂等").GetAwaiter().GetResult();
        Console.WriteLine("再跑一次删除行=" + again);
        Check(again == 0, "清理幂等（第二次删除 0 行）");

        RunRecordHost.Shutdown();
        Console.WriteLine(fails == 0 ? "ALL PASSED" : "FAILURES=" + fails);
        return fails;
    }

    // ── ④ 起网页服务，供 curl / Invoke-WebRequest 实测只读 API ─────────
    static int Web(string user, string fakeExe, int port, string password)
    {
        UseConfig(user, 7);
        App.Config.Settings.WebPort = port;
        App.Config.Settings.WebPassword = password;      // 特意设口令：验证新接口确实走鉴权
        App.Config.Settings.UseBrokerChannel = false;

        RunRecordHost.Start();
        Thread.Sleep(800);
        BgiPathResolver.Pin(user, fakeExe);

        var accounts = new List<Account> { App.Config.Accounts[0] };
        for (int i = 0; i < 12; i++) { BgiLogCenter.Tick(accounts); Thread.Sleep(250); }
        RunRecordStore.FlushAsync().Wait(10000);

        int runs = RunRecordStore.QueryRunsAsync(user, 7).Result.Count;
        Console.WriteLine("seeded runs=" + runs + " user=" + user);

        WebServer.Apply(port);
        Console.WriteLine("webPort=" + WebServer.RunningPort + " lan=" + WebServer.LanUrl(port));
        if (WebServer.RunningPort != port) { Console.WriteLine("FAIL 网页服务没起来"); return 1; }

        Console.WriteLine("READY");     // 外部脚本看到这行就开始请求
        Thread.Sleep(TimeSpan.FromSeconds(150));
        WebServer.Stop();
        RunRecordHost.Shutdown();
        Console.WriteLine("done");
        return 0;
    }

    static int BindingAccess()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-DataBinding-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        UseConfig("binding-one", 7);
        var first = App.Config.Accounts[0];
        var second = new Account { Id = "binding-two-id", UserName = "binding-two" };
        App.Config.Accounts.Add(second);
        int changes = 0;
        void ObserveChange() => Interlocked.Increment(ref changes);
        BgiLogCenter.Changed += ObserveChange;
        try
        {
            for (int i = 0; i < 30; i++) BgiLogCenter.Tick(App.Config.Accounts);
            Check(changes == 0, "unbound accounts produce no idle log-update notifications");
            string exe = Path.Combine(root.FullName, "BetterGI.exe");
            BgiPathResolver.Pin(first.UserName, exe);
            BgiPathResolver.Pin(second.UserName, Path.Combine(root.FullName, "AnotherBetterGI.exe"));
            BgiLogCenter.Tick(App.Config.Accounts);
            var snapshots = new[] { BgiLogCenter.Snapshot(first.Id), BgiLogCenter.Snapshot(second.Id) };
            Check(snapshots.All(snapshot => snapshot?.Error.Contains("无法确认日志归属") == true && snapshot.LogFile == ""),
                "the log collector refuses shared directories for both accounts");
            for (int i = 0; i < 30; i++) BgiLogCenter.Tick(App.Config.Accounts);
            Check(changes == 1, "a persistent shared binding produces one notification");
            Check(!MiyousheImporter.Probe(first.UserName, "").Ok, "default credential import refuses a shared account directory");
            BgiPathResolver.Pin(second.UserName, Path.Combine(root.FullName, "other", "BetterGI.exe"));
            string configFile = Path.Combine(root.FullName, "config-fixture.json");
            File.WriteAllText(configFile, """{"otherConfig":{"miyousheConfig":{"cookie":"account_id=fixture"}}}""");
            Check(MiyousheImporter.Probe(first.UserName, configFile).Ok, "an explicitly selected local fixture can be probed");
            Check(!MiyousheImporter.Probe(second.UserName, "").Ok, "blank path cannot fall back to a different account's explicit import");
            Check(!MiyousheImporter.Probe(first.UserName, "config-fixture.json").Ok, "a relative import path is rejected");
            return fails == 0 ? 0 : 1;
        }
        finally
        {
            BgiLogCenter.Changed -= ObserveChange;
            BgiLogCenter.StopServiceTick();
            BgiLogCenter.Clear();
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    static int CoopGains()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-CoopGains-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        const string account = "coop-gain-test";
        const string solo = "AAA-Artifacts-Bulk-Supply";
        const string coop = "ArtifactsGroupPurchasing";
        long from = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();

        void Add(string id, long start, long finish, long exp, long mora, string script, string state = "Finished",
            string user = account)
        {
            RunRecordStore.AddRun(new()
            {
                RunId = id, Account = user, GroupName = "independent group name", StartAtMs = from + start,
                EndAtMs = from + finish, State = state, DogfoodExp = exp, DogfoodMora = mora,
            });
            RunRecordStore.AddRoute(new() { RouteId = id + "-script", RunId = id, Kind = "script", Name = script });
        }

        try
        {
            Add("solo", 10, 20, 100, 200, solo);
            Add("solo replay", 10, 20, 100, 200, solo);
            Add("coop", 20, 30, 300, 400, coop);
            Add("before role binding", -20, 15, 999, 999, solo);
            Add("still running", 10, 31, 999, 999, solo, "Running");
            Add("other account", 10, 32, 999, 999, solo, user: "other-account");
            Add("unclassified", 10, 35, 999, 999, "any other script");
            Add("mixed", 20, 36, 999, 999, solo);
            RunRecordStore.AddRoute(new() { RouteId = "mixed-coop", RunId = "mixed", Kind = "script", Name = coop });
            Add("conflict one", 30, 40, 100, 100, solo);
            Add("conflict two", 30, 40, 200, 100, solo);
            Add("after read window", 40, 60, 999, 999, coop);
            RunRecordStore.FlushAsync().GetAwaiter().GetResult();

            var rows = RunRecordStore.ReadCoopDogfoodGainsAsync(account, from, from, "", from + 50, default)
                .GetAwaiter().GetResult();
            Check(rows is [{ Mode: "solo", Experience: 100, Mora: 200 }, { Mode: "coop", Experience: 300, Mora: 400 }],
                "Data Center exports only completed, unambiguous, deduplicated rewards inside the known account binding");
            var next = RunRecordStore.ReadCoopDogfoodGainsAsync(account, from, from + 20, "solo", from + 50, default)
                .GetAwaiter().GetResult();
            Check(next is [{ Mode: "coop", CompletedAtMs: var end }] && end == from + 30,
                "cursor resumes after the last confirmed reward");
            return fails == 0 ? 0 : 1;
        }
        finally
        {
            RunRecordStore.ShutdownAsync().GetAwaiter().GetResult();
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    static int DogfoodSettlement(string fixtureDirectory)
    {
        string root = Directory.CreateDirectory(fixtureDirectory).FullName;
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root, "config.json"));
        const string account = "dogfood-settlement-fixture";
        UseConfig(account, 7);
        var cfg = App.Config;
        cfg.Settings.BgiPaths[account] = Path.Combine(root, "BetterGI.exe");
        cfg.Settings.BgiPinnedUsers.Add(account);
        var day = DateTime.Today;
        string source = $"better-genshin-impact{day:yyyyMMdd}.log";
        string file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "log")).FullName, source);

        long At(int minutes) => new DateTimeOffset(day.AddHours(4).AddMinutes(minutes)).ToUnixTimeMilliseconds();
        string Id(string group, int minute) => RunRecordStore.MakeRunId(account, group, At(minute));
        RunRecord Run(string group, int minute) => RunRecordStore.FindRunAsync(Id(group, minute)).GetAwaiter().GetResult();
        void Flush() => RunRecordStore.FlushAsync().GetAwaiter().GetResult();

        const string live = """
            [04:00:00] [INF] 配置组 "独立配置一" 加载完成，共1个脚本，开始执行
            [04:01:00] [INF] 分解可获得经验: 70000
            [04:02:00] [INF] 分解可获得经验: 160000
            [04:03:00] [INF] 某脚本收益：经验 90000，摩拉 19000
            [04:03:00] [INF] JS 通知关闭，消息被拦截: 某脚本收益：经验 90000，摩拉 19000
            [04:04:00] [INF] 分解可获得经验: 170000
            [04:05:00] [INF] 配置组 "独立配置一" 执行结束
            [04:06:00] [INF] 某脚本收益：经验 999，摩拉 999
            [04:10:00] [INF] 配置组 "独立配置二" 加载完成，共1个脚本，开始执行
            [04:11:00] [INF] 狗粮路线获取狗粮经验: 1000
            [04:12:00] [INF] 狗粮路线获取摩拉: 100
            [04:13:00] [INF] 某脚本收益：经验 0，摩拉 0
            [04:14:00] [INF] 分解可获得经验: 170000
            [04:15:00] [INF] 配置组 "独立配置二" 执行结束
            [04:20:00] [INF] 配置组 "独立配置三" 加载完成，共1个脚本，开始执行
            [04:21:00] [INF] 分解可获得经验: 100
            [04:22:00] [INF] 分解可获得经验: 250
            [04:23:00] [INF] 某脚本收益：经验 未识别，摩拉 15
            [04:25:00] [INF] 配置组 "独立配置三" 执行结束
            """;
        const string archived = """
            [04:30:00] [INF] 配置组 "历史配置" 加载完成，共1个脚本，开始执行
            [04:31:00] [INF] 分解可获得经验: 1700
            [04:32:00] [INF] 某脚本收益：经验 800，摩拉 6
            [04:33:00] [INF] 某脚本收益：经验 800，摩拉 6
            [04:35:00] [INF] 配置组 "历史配置" 执行结束
            [04:40:00] [INF] 配置组 "历史配置" 加载完成，共1个脚本，开始执行
            [04:41:00] [INF] 某脚本收益：经验 0，摩拉 0
            [04:45:00] [INF] 配置组 "历史配置" 执行结束
            [04:50:00] [INF] 配置组 "历史配置" 加载完成，共1个脚本，开始执行
            [04:51:00] [INF] 某脚本收益：经验 17，摩拉 2
            """;

        void SeedLegacy(string owner, int start, int end) => RunRecordStore.AddRun(new()
        {
            RunId = RunRecordStore.MakeRunId(owner, "历史配置", At(start)), Account = owner, GroupName = "历史配置",
            StartAtMs = At(start), EndAtMs = At(end), State = "Finished", SrcFileStart = source, SrcFileEnd = source,
            DogfoodExp = 1700, DogfoodMora = 3, Picks = 4, Detail = "历史属性",
        });

        try
        {
            RunRecordCollector.Feed(account, live + "\n", file);
            Flush();
            Check(Run("独立配置一", 0) is { DogfoodExp: 90000, DogfoodMora: 19000 },
                "script settlement has priority over inventory estimates and repeated notification");
            Check(Run("独立配置二", 10) is { DogfoodExp: 0, DogfoodMora: 0, ArtifactExp: 0, Exp: > 0 },
                "verified zero clears every reward consumer's previous amount");
            Check(Run("独立配置三", 20) is { DogfoodExp: 250, DogfoodMora: 15 },
                "unrecognized experience preserves the legacy inventory estimate");

            SeedLegacy(account, 30, 35);
            SeedLegacy(account, 40, 45);
            SeedLegacy(account, 50, 55);
            SeedLegacy(account, 56, 58);
            SeedLegacy("other-dogfood-account", 30, 35);
            Flush();
            File.WriteAllText(file, archived + "\n");
            using (var input = File.OpenRead(file))
            {
                var checkpoint = new RunRecordStore.IngestCheckpoint(BgiLogFileIdentity.Read(input),
                    BgiLogFileIdentity.Fingerprint(input, input.Length), input.Length, input.Length,
                    File.GetLastWriteTime(file).Ticks);
                Check(RunRecordStore.CommitIngestAsync(cfg.Accounts[0].Id, file, checkpoint,
                    RunRecordStore.CaptureIngest(() => { })).GetAwaiter().GetResult(), "legacy ingest checkpoint accepted");
            }
            BgiLogCenter.Tick(cfg.Accounts);
            Check(SpinWait.SpinUntil(() => Run("历史配置", 30)?.DogfoodExp == 800, TimeSpan.FromSeconds(5)),
                "normal data-center tick repairs an already-ingested source without reimport");
            Check(Run("历史配置", 30) is { DogfoodExp: 800, DogfoodMora: 6, Picks: 4, Detail: "历史属性" } &&
                Run("历史配置", 40) is { DogfoodExp: 0, DogfoodMora: 0, Picks: 4, Detail: "历史属性" },
                "repair preserves other projections and accepts settled zero");
            Check(Run("历史配置", 50) is { DogfoodExp: 1700, DogfoodMora: 3 } &&
                RunRecordStore.FindRunAsync(RunRecordStore.MakeRunId("other-dogfood-account", "历史配置", At(30)))
                    .GetAwaiter().GetResult() is { DogfoodExp: 1700, DogfoodMora: 3 },
                "archive repair requires the same account and observed run boundaries");
            Check(RunRecordStore.ReadIngestCheckpoint(cfg.Accounts[0].Id, file)?.Offset == new FileInfo(file).Length,
                "archive repair leaves live ingest checkpoint untouched");

            using (RunRecordCollector.EnterBackfillMode())
            {
                RunRecordCollector.Feed(account, live + "\n", file);
                RunRecordCollector.Feed(account, archived + "\n" + """
                    [04:56:00] [INF] 配置组 "历史配置" 加载完成，共1个脚本，开始执行
                    [04:57:00] [INF] 某脚本收益：经验 333，摩拉 9
                    [04:58:00] [INF] 配置组 "历史配置" 执行结束
                    """ + "\n", file);
            }
            Flush();
            Check(Run("独立配置一", 0) is { DogfoodExp: 90000, DogfoodMora: 19000 } &&
                Run("历史配置", 30) is { DogfoodExp: 800, DogfoodMora: 6, Picks: 4, Detail: "历史属性" } &&
                Run("历史配置", 56) is { DogfoodExp: 333, DogfoodMora: 9, Picks: 4, Detail: "历史属性" },
                "full replay repairs unresolved purchases and preserves verified rewards and run metadata");
            return fails == 0 ? 0 : 1;
        }
        finally
        {
            BgiLogCenter.Clear();
            RunRecordStore.ShutdownAsync().GetAwaiter().GetResult();
        }
    }

    static int DbLifecycle()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-RunDbLifecycle-");
        var store = new RunRecordStore.RunRecordStoreCore(() => Path.Combine(root.FullName, "isolated.db"));
        using var started = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        bool canceledQueryRan = false;
        bool lastWriteRan = false;
        try
        {
            Check(store.EnqueueWrite(db =>
            {
                started.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }), "first writer operation accepted");
            Check(started.Wait(TimeSpan.FromSeconds(5)), "isolated writer operation started");
            var canceledQuery = store.EnqueueQuery(db => { canceledQueryRan = true; return 1; }, -1, cancel.Token);
            Check(store.EnqueueWrite(db => lastWriteRan = true), "subsequent writer operation accepted");
            cancel.Cancel();
            var firstStop = store.ShutdownAsync();
            var secondStop = store.ShutdownAsync();
            Check(!store.EnqueueWrite(db => throw new InvalidOperationException()), "shutdown closes admission");
            resume.Set();
            Check(firstStop.Wait(TimeSpan.FromSeconds(5)) && secondStop.Wait(TimeSpan.FromSeconds(5)),
                "concurrent shutdown callers finish after the accepted queue drains");
            Check(canceledQuery.IsCanceled && !canceledQueryRan && lastWriteRan, "canceled query skipped while accepted write drained");
            return fails == 0 ? 0 : 1;
        }
        finally
        {
            resume.Set();
            store.ShutdownAsync().GetAwaiter().GetResult();
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    static int WebAccess(string fixtureDirectory)
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-WebAccess-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        const string account = "data-audit-example";
        const string hidden = "data-audit-unconfigured";
        UseConfig(account, 7);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string hiddenRun = RunRecordStore.MakeRunId(hidden, "fixture", now - 6000);
        Seed(hidden, "fixture", now - 6000, now, "Finished");
        RunRecordStore.FlushAsync().GetAwaiter().GetResult();
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        WebServer.Apply(port);
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(5)
            };
            using var first = http.GetAsync("/api/bgi/runs?user=" + account).GetAwaiter().GetResult();
            Check(first.IsSuccessStatusCode, "same Windows user opens local API without a password");
            Check(!first.Headers.Contains("Set-Cookie"), "implicit local access does not mint a shared cookie");
            App.Config.Settings.WebPassword = "isolated-fixture-password";
            using var login = http.GetAsync("/api/login?pw=isolated-fixture-password").GetAwaiter().GetResult();
            string session = login.Headers.GetValues("Set-Cookie").Single();
            Check(session.EndsWith("; HttpOnly", StringComparison.Ordinal), "the browser receives an HttpOnly session cookie");
            session = session.Split(';', 2)[0];

            HttpResponseMessage Request(HttpMethod method, string path, bool cookie, string origin = null, string site = null,
                HttpContent content = null)
            {
                using var request = new HttpRequestMessage(method, path);
                if (cookie) request.Headers.TryAddWithoutValidation("Cookie", session);
                if (origin != null) request.Headers.TryAddWithoutValidation("Origin", origin);
                if (site != null) request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", site);
                request.Content = content;
                return http.Send(request);
            }
            using var crossSite = Request(HttpMethod.Get, "/api/bgi/runs?user=" + account, false, site: "cross-site");
            Check(crossSite.StatusCode == HttpStatusCode.Unauthorized, "cross-site requests cannot obtain local implicit authorization");
            using var withCookie = Request(HttpMethod.Get, "/api/bgi/runs?user=" + account, true, site: "cross-site");
            Check(withCookie.IsSuccessStatusCode, "an authenticated bridge request uses its explicit session");
            using var getRescan = Request(HttpMethod.Get, "/api/bgi/ingest/rescan?user=" + account, true);
            Check(getRescan.StatusCode == HttpStatusCode.MethodNotAllowed, "GET cannot start an ingest rescan");
            using var crossRescan = Request(HttpMethod.Post, "/api/bgi/ingest/rescan?user=" + account, true);
            Check(crossRescan.StatusCode == HttpStatusCode.Forbidden, "an ingest rescan requires a matching Origin");
            string origin = http.BaseAddress.GetLeftPart(UriPartial.Authority);
            using var missingAccount = Request(HttpMethod.Post, "/api/bgi/ingest/rescan", true, origin, "same-origin");
            Check(missingAccount.StatusCode == HttpStatusCode.BadRequest, "an ingest rescan requires an explicit configured account");
            using var validRescan = Request(HttpMethod.Post, "/api/bgi/ingest/rescan?user=" + account, true, origin, "same-origin");
            Check(validRescan.IsSuccessStatusCode, "same-origin rescan accepts the selected fixture account");
            using var crossMiyoushe = Request(HttpMethod.Post, "/api/miyoushe/import", true);
            Check(crossMiyoushe.StatusCode == HttpStatusCode.Forbidden, "Miyoushe writes require a matching Origin");
            HttpContent ImportProbe() => new StringContent($$"""{"user":"{{account}}","probeOnly":true}""",
                System.Text.Encoding.UTF8, "application/json");
            using var nativeMiyoushe = Request(HttpMethod.Post, "/api/miyoushe/import", true, content: ImportProbe());
            Check(nativeMiyoushe.IsSuccessStatusCode, "a native JSON client can write using its explicit session");
            using var browserMiyoushe = Request(HttpMethod.Post, "/api/miyoushe/import", true,
                site: "cross-site", content: ImportProbe());
            Check(browserMiyoushe.StatusCode == HttpStatusCode.Forbidden, "a browser cannot use native JSON authorization across origins");
            using var hiddenDetail = Request(HttpMethod.Get, "/api/bgi/runs/detail?id=" + Uri.EscapeDataString(hiddenRun), true);
            using var detailJson = JsonDocument.Parse(hiddenDetail.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            Check(!detailJson.RootElement.GetProperty("found").GetBoolean(), "id-only run details honor the configured account scope");

            if (fixtureDirectory != null)
            {
                File.WriteAllText(Path.Combine(fixtureDirectory, "ready.txt"), port.ToString());
                string done = Path.Combine(fixtureDirectory, "done.txt");
                DateTime stop = DateTime.UtcNow.AddSeconds(30);
                while (!File.Exists(done) && DateTime.UtcNow < stop) Thread.Sleep(100);
                Check(File.Exists(done), "external Windows principal finished the access check");
            }
            return fails == 0 ? 0 : 1;
        }
        finally
        {
            WebServer.Stop();
            RunRecordStore.ShutdownAsync().GetAwaiter().GetResult();
            ConfigStore.Flush();
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    static void Seed(string account, string group, long startMs, long? endMs, string state)
    {
        string runId = RunRecordStore.MakeRunId(account, group, startMs);
        RunRecordStore.AddRun(new RunRecord
        {
            RunId = runId, Account = account, GroupName = group, StartAtMs = startMs,
            EndAtMs = endMs, State = state, DurMs = endMs.HasValue ? endMs.Value - startMs : 0,
            SrcFileStart = "seed.log",
        });
        string routeId = RunRecordStore.MakeRouteId(runId, "script", "种子脚本", startMs);
        RunRecordStore.AddRoute(new RouteRecord
        {
            RouteId = routeId, RunId = runId, Kind = "script", Name = "种子脚本",
            StartAtMs = startMs, EndAtMs = endMs, State = state, PickCount = 3,
            PickDetail = "{\"种子\":3}", SrcFile = "seed.log",
        });
        RunRecordStore.AddError(new ErrorRecord
        {
            RunId = runId, RouteId = routeId, TsMs = startMs + 1000, Level = "ERR",
            ExceptionType = "SeedException", Message = "种子报错", Detail = "seed stack",
            Source = "Seed", SrcFile = "seed.log",
        });
    }

    static string Ms(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("MM-dd HH:mm:ss.fff");
    static string Trunc(string s, int n) { s = s ?? ""; return s.Length <= n ? s : s.Substring(0, n) + "…"; }
}
