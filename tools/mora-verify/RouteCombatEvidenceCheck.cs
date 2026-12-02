using System.Globalization;
using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static class RouteCombatEvidenceCheck
{
    internal static async Task<int> RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("soullink-combat-evidence-").FullName;
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root);
        var day = DateTime.Today.AddDays(-1);
        string file = Path.Combine(root, day.ToString("'better-genshin-impact'yyyyMMdd'.log'", CultureInfo.InvariantCulture));
        long At(int min, int sec) => new DateTimeOffset(day.AddHours(12).AddMinutes(min).AddSeconds(sec)).ToUnixTimeMilliseconds();
        const string account = "combat-evidence-fixture";
        try
        {
            RunRecordCollector.Feed(account, """
                [12:00:00.000] [INF] 配置组 "战斗路线组" 加载完成，共2个脚本，开始执行
                [12:00:01.000] [INF] [联机] 上报路线列表: 2 条
                [12:00:02.000] [INF] [多世界] 第 1/2 轮，房主: "示例角色"，我是"成员"
                [12:00:03.000] [INF] → 开始执行JS脚本: "父脚本"
                [12:00:04.000] [DBG] 进入路线循环，count=1，route="同名路线.json"
                [12:00:07.000] [INF] → 开始执行地图追踪任务: "同名路线.json"
                [12:00:08.000] [INF] 开始传送："示例锚点"
                [12:02:20.000] [INF] 传送完成，用时 132.00 秒
                [12:02:21.000] [INF] 执行 "自动战斗"
                [12:02:22.000] [INF] 开始战斗!
                [12:02:23.000] [INF] 未识别到战斗结束yellow55,40,38
                [12:02:24.000] [INF] 检测到战斗结束，结束战斗操作线程
                [12:02:27.000] [INF] 开始传送："路线内锚点"
                [12:02:29.000] [WRN] 传送失败，重试 1 次
                [12:02:30.000] [INF] 开始传送："路线内锚点"
                [12:02:35.000] [INF] 传送完成，返回主界面
                [12:02:36.000] [INF] 开始战斗!
                [12:02:38.000] [INF] 战斗超时结束
                [12:02:41.000] [INF] 开始战斗!
                [12:02:44.000] [INF] 二次检查：战斗结束。
                [12:02:50.000] [INF] 完成第 1/2 条线路: "同名路线.json"
                [12:02:53.000] [INF] [多世界] 第 2/2 轮，房主: "示例角色"，我是"成员"
                [12:02:54.000] [INF] → 开始执行JS脚本: "另一父脚本"
                [12:02:55.000] [INF] → 开始执行地图追踪任务: "同名路线.json"
                [12:02:56.000] [INF] 执行 "自动战斗"
                [12:02:58.000] [INF] 开始传送："被中断锚点"
                [12:02:59.000] [INF] 检测到您配置的停止快捷键F11按下，停止当前执行任务
                [12:03:00.000] [INF] 取消执行配置组: "战斗路线组"
                """ + "\n", file);
            await RunRecordStore.FlushAsync();

            var run = (await RunRecordStore.QueryRunsAsync(account, 3)).Single();
            var rows = await RunRecordStore.QueryRoutesAsync(run.RunId);
            var routes = rows.Where(row => row.Kind == "route").ToArray();
            Expect(routes.Length == 2 && routes.All(row => row.EndAtMs.HasValue), "同名执行各有唯一落库路线，追踪与路线循环不重开");
            Expect(routes[0].StartAtMs == At(0, 4) && routes[0].ParentRouteId == rows.Single(row => row.Name == "父脚本").RouteId &&
                routes[1].ParentRouteId == rows.Single(row => row.Name == "另一父脚本").RouteId,
                "实际追踪在路线循环与 JS 内独立执行时都对齐到真实路线和父脚本 ID");
            var candidates = routes.Select(row => new RunRecordStore.LedgerWindow(row.RunId, run.GroupName, row.RouteId,
                row.Name, row.StartAtMs, row.EndAtMs ?? At(4, 0), row.Kind)).ToArray();
            var evidence = await RunRecordStore.QueryRouteCombatAsync(account, candidates);
            var first = evidence[routes[0].RouteId];
            Expect(first.TrackingStartedAtMs == At(0, 7) && first.CoopTrackingStartedAtMs == At(0, 7) &&
                first.RoundStartedAtMs == At(0, 2), "路线的实际开始、同组联机及第一轮有各自可核对证据");
            Expect(first.InitialTeleportStartedAtMs == At(0, 8) && first.InitialTeleportArrivedAtMs == At(2, 20) &&
                first.Teleports.Count == 3 && first.Teleports[1].StopKind == RunRecordStore.TeleportStopKind.Retry &&
                first.Teleports[2].ArrivedAtMs == At(2, 35), "长传送无截断，重试结束原尝试，随后重启区间独立配对");
            Expect(first.Points.Count == 3 && first.Points[0] == new RunRecordStore.CombatWindow(At(2, 22), At(2, 24)) &&
                first.Points[1] == new RunRecordStore.CombatWindow(At(2, 36), null, At(2, 38)) &&
                first.Points[2] == new RunRecordStore.CombatWindow(At(2, 41), At(2, 44)), "多个战斗点、未识别、超时及确认结束保持区别");
            Expect(first.CompletionKind == RunRecordStore.RouteCompletionKind.ExplicitRouteCompleted && first.CompletedAtMs == At(2, 50),
                "明确线路成功保留来源，证据与战斗确认结束分开");
            var second = evidence[routes[1].RouteId];
            Expect(second.IsCombatRoute && second.CombatIntentAtMs == At(2, 56) && second.Points.Count == 0 &&
                second.RoundStartedAtMs == At(2, 53) && second.TerminatedAtMs == At(2, 59) &&
                second.CompletedAtMs == null && second.Teleports.Single().StopKind == RunRecordStore.TeleportStopKind.Interrupted,
                "第二轮独立保留战斗意图、实际中断边界与未确认传送");
            Expect((await RunRecordStore.QueryRouteCombatAsync("other-account", candidates)).Count == 0, "跨账号不共享路线证据");
            await CheckLegacyAsync(day, At(5, 0), file);
            Console.WriteLine("PASS BGI 战斗、联机、传送、终止及路线 ID 证据");
            return 0;
        }
        finally
        {
            await RunRecordStore.ShutdownAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckLegacyAsync(DateTime day, long start, string path)
    {
        const string account = "old-combat-evidence", run = "old-run", route = "old-route", name = "旧路线.json";
        string file = Path.GetFileName(path);
        string sourceDay = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        RunRecordStore.AddRun(new() { Account = account, RunId = run, GroupName = "旧组", State = "Finished",
            StartAtMs = start - 5000, EndAtMs = start + 60000, SrcFileStart = file });
        RunRecordStore.AddRoute(new() { RunId = run, RouteId = route, Kind = "route", State = "Finished",
            Name = name, StartAtMs = start, EndAtMs = start + 60000, SrcFile = file });
        RawEvent Raw(int offset, string text) => new() { RawId = $"old-combat-{offset}", Account = account, SrcFile = file,
            SourceDay = sourceDay, TsMs = start + offset, LineOffset = offset, RawText = text };
        RunRecordStore.AddRawEvents([
            Raw(-2000, "[联机] 上报路线列表: 5 条"), Raw(0, "→ 开始执行地图追踪任务: \"旧路线.json\""),
            Raw(3000, "传送完成，返回主界面"), Raw(3300, "开始战斗!"), Raw(3600, "未检测到战斗结束"),
            Raw(61000, "检测到战斗结束，结束战斗操作线程")
        ]);
        await RunRecordStore.FlushAsync();
        var result = await RunRecordStore.QueryRouteCombatAsync(account,
            [new(run, "旧组", route, name, start, start + 60000, "route")]);
        var old = result[route];
        Expect(old.IsCoopTracking && old.InitialTeleportArrivedAtMs == start + 3000 && !old.InitialTeleportStartedAtMs.HasValue &&
            old.Points.Single() == new RunRecordStore.CombatWindow(start + 3300, null),
            "旧归档只取同账号同来源已确认事实，缺失开始和结束保留为未知");
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
