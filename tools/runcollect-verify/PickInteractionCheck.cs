using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SoulLink.Services;

internal static class PickInteractionCheck
{
    internal static async Task RunAsync()
    {
        string database = Path.Combine(Path.GetTempPath(), $"pick-interaction-{Guid.NewGuid():N}.db");
        var day = DateTime.Today;
        string file = $"better-genshin-impact{day:yyyyMMdd}.log";
        const string account = "pickup-regression-fixture";
        const string legacy = "pickup-legacy-fixture";
        const string route = "pickup-legacy-route";
        const string summaryOnlyRun = "pickup-legacy-summary";
        const string checkpointRun = "pickup-legacy-checkpoint";
        const string checkpointRoute = "checkpoint-route";
        string checkpointPath = Path.Combine(Path.GetTempPath(), file);
        const string namedSkip = "交互或拾取：\"薄荷\"，不交互";
        const string fixture = """
            [06:00:00.000] [INF]
            配置组 "拾取回归" 加载完成，共1个脚本，开始执行
            [06:00:01.000] [INF]
            → 开始执行地图追踪任务: "回归路线.json"
            [06:00:02.000] [INF]
            交互或拾取:"薄荷"
            [06:00:03.000] [INF]
            交互或拾取："不交互"
            [06:00:04.000] [INF]
            交互或拾取："薄荷"，不交互
            [06:00:05.000] [INF]
            识别到“白萝卜”，不交互
            [06:00:06.000] [INF]
            无有效结果，不交互
            [06:00:07.000] [INF]
            交互或拾取：“甜甜花”
            [06:00:08.000] [INF]
            → 脚本执行结束: "回归路线.json"
            [06:00:09.000] [INF]
            配置组 "拾取回归" 执行结束
            """;

        Task UseDatabase() => RunRecordStore.UseIsolatedForTest(database, (tag, error) =>
        {
            if (error != null) Console.WriteLine($"{tag}: {error.Message}");
        });
        await UseDatabase();
        RunRecordCollector.ResetForTest();
        var batch = new BgiLogBatch(fixture + "\n", file);
        Require(batch.PickEvents.Where(item => item.IsPicked).Select(item => item.Item).SequenceEqual(new[] { "薄荷", "甜甜花" }),
            "共享解析保留实际拾取，跳过同名物品不影响后续拾取");
        RunRecordCollector.Feed(account, batch, file);
        var run = (await RunRecordStore.QueryRunDayAsync(account, day)).Single();
        Require(run.Picks == 2 && (await RunRecordStore.QueryGroupsAsync(account)).Single().TotalPicks == 2,
            "当日拾取与配置组聚合只计实际拾取");
        var liveRoute = (await RunRecordStore.QueryRoutesAsync(run.RunId)).Single(item => item.Name == "回归路线.json");
        Require(liveRoute.PickCount == 2 && liveRoute.Skipped == 3 && liveRoute.NoTarget == 1,
            "路线保留拾取、跳过及无目标三类计数");
        var page = await RunRecordStore.QueryPickPageAsync(account, run.RunId, null, "picked", 7, 0, 30, day);
        Require(page?.Items.Count == 2 && page.Counts is { Picked: 2, Skipped: 3, NoTarget: 1 }, "共享分页计数与筛选一致");
        Require((await RunRecordStore.QueryRawEventsAsync(account, file)).Any(row => row.RawText == namedSkip), "跳过日志原文保持完整");

        long at = new DateTimeOffset(day.AddHours(4)).ToUnixTimeMilliseconds();
        RunRecordStore.AddRun(new() { RunId = legacy, Account = account, GroupName = "历史拾取", StartAtMs = at,
            EndAtMs = at + 1000, State = "Finished", Picks = 4 });
        RunRecordStore.AddRoute(new() { RouteId = route, RunId = legacy, Kind = "route", Name = "历史路线.json", StartAtMs = at,
            EndAtMs = at + 1000, State = "Finished", PickCount = 4, Picked = 4, PickDetail = "{\"薄荷\":3,\"不交互\":1}" });
        RunRecordStore.AddPickEvent(new() { RunId = legacy, RouteId = route, Kind = "picked", Item = "薄荷",
            TsMs = at + 100, SrcFile = file, LineNo = 10, ChunkOffset = 1 });
        RunRecordStore.AddPickEvent(new() { RunId = legacy, RouteId = route, Kind = "picked", Item = "薄荷",
            TsMs = at + 200, SrcFile = file, LineNo = 20, ChunkOffset = 1 });
        RunRecordStore.AddPickEvent(new() { RunId = legacy, RouteId = route, Kind = "picked", Item = "不交互",
            TsMs = at + 300, SrcFile = file, LineNo = 30, ChunkOffset = 1 });
        RunRecordStore.AddPickEvent(new() { RunId = legacy, RouteId = route, Kind = "picked", Item = "薄荷",
            TsMs = at + 400, SrcFile = file, LineNo = 120, ChunkOffset = long.MinValue });
        RunRecordStore.AddRawEvents(new[]
        {
            new RawEvent { RawId = "legacy-skip-evidence", Account = account, SrcFile = file,
                TsMs = at + 200, ChunkOffset = 1, LineNo = 20, RawText = namedSkip, RawChars = namedSkip.Length, Anchor = "picked" },
            new RawEvent { RawId = string.Join('\u001f', account, file, "00000000000000000000000000000000", "120", "hash"),
                Account = account, SrcFile = file, TsMs = at + 400, ChunkOffset = 120, LineNo = 120, ByteOffset = 120,
                ByteLength = 46, RawText = namedSkip, RawChars = namedSkip.Length, Anchor = "picked" },
        });
        RunRecordStore.AddRun(new() { RunId = summaryOnlyRun, Account = account, GroupName = "仅旧路线汇总", StartAtMs = at + 2000,
            EndAtMs = at + 3000, State = "Finished", Picks = 3 });
        RunRecordStore.AddRoute(new() { RouteId = "summary-route", RunId = summaryOnlyRun, Kind = "route", Name = "历史汇总路线.json",
            StartAtMs = at + 2000, EndAtMs = at + 3000, State = "Finished", PickCount = 3, Picked = 3,
            PickDetail = "{\"薄荷\":2,\"\\u4e0d\\u4ea4\\u4e92\":1}" });
        RunRecordStore.AddRun(new() { RunId = checkpointRun, Account = account, GroupName = "运行中旧快照", StartAtMs = at + 4000, Picks = 2 });
        RunRecordStore.AddRoute(new() { RouteId = checkpointRoute, RunId = checkpointRun, Kind = "route", Name = "续跑路线.json",
            StartAtMs = at + 4000, PickCount = 2, Picked = 2, PickDetail = "{\"薄荷\":1,\"不交互\":1}" });
        RunRecordStore.AddPickEvent(new() { RunId = checkpointRun, RouteId = checkpointRoute, Kind = "picked", Item = "不交互",
            TsMs = at + 4100, SrcFile = file, LineNo = 50, ChunkOffset = 1 });
        Require((await RunRecordStore.FindRunAsync(legacy))?.Picks == 4, "旧库样例包含错误统计");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO bgi_ingest_progress(account,source_path,identity,fingerprint,byte_offset,file_length,write_ticks,open_run_id,open_state)
                VALUES($account,$path,'test','',100,100,0,$run,$state);
                PRAGMA user_version=2;
                """;
            cmd.Parameters.AddWithValue("$account", account);
            cmd.Parameters.AddWithValue("$path", checkpointPath);
            cmd.Parameters.AddWithValue("$run", checkpointRun);
            cmd.Parameters.AddWithValue("$state", """
                {"Run":{"Picks":2,"Picked":2,"Route":{"RouteId":"checkpoint-route","PickCount":2,"Picked":2,"PickDetail":{"薄荷":1,"不交互":1}},"Detail":"保持原字段"}}
                """);
            cmd.ExecuteNonQuery();
        }
        await UseDatabase();
        using (var state = JsonDocument.Parse(RunRecordStore.ReadIngestCheckpoint(account, checkpointPath)!.Value.OpenState))
        {
            var open = state.RootElement.GetProperty("Run");
            var openRoute = open.GetProperty("Route");
            Require(open.GetProperty("Picks").GetInt32() == 1 && openRoute.GetProperty("PickCount").GetInt32() == 1 &&
                openRoute.GetProperty("Skipped").GetInt32() == 1 && open.GetProperty("Detail").GetString() == "保持原字段",
                "首次读取旧续跑快照会等到历史修复结束，保留业务状态");
        }
        await CheckLegacyAsync();
        await UseDatabase();
        await CheckLegacyAsync();
        await RunRecordStore.ShutdownAsync();
        File.Delete(database);
        Console.WriteLine("PICK-INTERACTION-PASS");

        async Task CheckLegacyAsync()
        {
            Require((await RunRecordStore.FindRunAsync(legacy))?.Picks == 1, "回填扣除旧误计，保留同名实际拾取");
            var oldRoute = (await RunRecordStore.QueryRoutesAsync(legacy)).Single();
            var counts = await RunRecordStore.QueryPickCountsAsync(runId: legacy, day: day);
            Require(oldRoute.PickCount == 1 && oldRoute.Picked == 1 && oldRoute.Skipped == 3 && counts is { Picked: 1, Skipped: 3 },
                "旧路线与分项历史同步修复，重复打开不二次扣减");
            Require((await RunRecordStore.FindRunAsync(summaryOnlyRun))?.Picks == 2 &&
                (await RunRecordStore.QueryRoutesAsync(summaryOnlyRun)).Single() is { PickCount: 2, Skipped: 1 },
                "没有保留分项事实时也可安全扣除旧路线 JSON 中有名的占位项");
            Require((await RunRecordStore.QueryRawEventsAsync(account, file)).Any(row => row.RawId == "legacy-skip-evidence" && row.RawText == namedSkip),
                "修复保留旧库原文");
        }
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}
