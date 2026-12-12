using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SoulLink.Services;

internal static class CoopGuestCompletionCheck
{
    internal static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("sl-guest-check-");
        var day = DateTime.Today;
        string file = Path.Combine(folder.FullName, $"better-genshin-impact{day:yyyyMMdd}.log");
        var start = new DateTimeOffset(day.AddHours(6).AddMinutes(22).AddSeconds(14));
        var close = start.AddSeconds(120);
        const string group = "联机狗粮";
        const string sample = """
            [06:22:14.000] [INF]
            配置组 "联机狗粮" 加载完成，共2个脚本，开始执行
            [06:22:15.000] [INF]
            → 开始执行地图追踪任务: "璃月-明蕴镇神像.json"
            [06:22:39.000] [INF]
            → 脚本执行结束: "璃月-明蕴镇神像.json"
            [06:22:40.000] [INF]
            → 开始执行JS脚本: "AAA狗粮联机团购"
            [06:22:42.000] [INF]
            将要进入序号1，uid为123456789的世界
            [06:22:43.000] [INF]
            不处于多人世界，开始尝试加入
            [06:22:51.000] [INF]
            加入成功，队伍编号 2
            [06:23:08.000] [ERR] BetterGenshinImpact.Service.ScriptService
            超时仍未到达指定状态
            [06:23:09.000] [INF]
            → 开始执行地图追踪任务: "assets\ArtifactsPath\第一段.json"
            [06:23:39.000] [INF]
            → 脚本执行结束: "assets\ArtifactsPath\第一段.json"
            [06:24:07.000] [INF]
            2P 的全部路线已完成
            [06:24:08.000] [INF]
            已开书，进入节能占位模式
            """;
        const string stop = """
            [06:24:12.000] [INF]
            检测到您配置的停止快捷键"F12"按下，停止当前执行任务
            [06:24:13.000] [WRN]
            配置组 "联机狗粮" 未成功完成，结果: Failed
            """;
        void Check(bool ok, string title)
        {
            if (!ok) throw new InvalidOperationException(title);
            Console.WriteLine("PASS " + title);
        }
        async Task<RunRecord> Read(string user) => (await RunRecordStore.QueryCalendarRunsAsync(user, day))!.Single();
        async Task Feed(string user, string text)
        {
            var batch = RunRecordStore.CaptureIngest(() => RunRecordCollector.Feed(user, text + "\n", file), user);
            var snapshot = RunRecordCollector.CaptureIngestState(user, file);
            Check(await RunRecordStore.CommitIngestAsync(user, file,
                new("fixture", "fixture", 100, 100, 1, snapshot.RunId, snapshot.Json), batch), "ingest " + user);
        }
        Task<bool> Complete(string user) => RunRecordStore.CompletePositionedGuestAsync(user, group,
            start.ToUnixTimeMilliseconds(), close.AddSeconds(-4), close);
        await RunRecordStore.UseIsolatedForTest(Path.Combine(folder.FullName, "run.db"), (tag, ex) => Console.WriteLine(tag + ex));
        RunRecordCollector.ResetForTest();
        try
        {
            await Feed("live", sample);
            var run = await Read("live");
            Check(run.State == "Running" && (await RunRecordStore.ReadNativeCoopSeatAsync("live", group,
                "123456789", start.AddSeconds(-10), close, default)).GuestHolding, "guest holding alone does not close a run");
            var routes = await RunRecordStore.QueryRoutesAsync(run.RunId);
            Check(routes.Any(x => x.State == "Failed") && routes.Any(x => x.State == "Finished"), "mixed subroute outcomes");
            Check(await Complete("live") && (await Read("live")) is { State: "Finished", DurMs: 120000 } &&
                RunRecordCollector.OpenGroupForDisplay("live") == null, "confirmed policy close ends only the exact guest run");
            Check((await RunRecordStore.QueryRoutesAsync(run.RunId)).Any(x => x.State == "Failed") &&
                !await Complete("live"), "keep failed subroute and ignore repeated receipt");
            await Feed("hotkey", sample + "\n" + stop);
            Check((await Read("hotkey")).State == "Interrupted" && await Complete("hotkey") &&
                (await Read("hotkey")).State == "Finished", "policy hotkey reconciled after confirmed process exit");
            await Feed("failed", sample + "\n[06:24:13.000] [WRN]\n配置组 \"联机狗粮\" 未成功完成，结果: Failed");
            Check(!await Complete("failed") && (await Read("failed")).State == "Failed", "real group failure remains failed");
            await Feed("archive", sample);
            foreach (var user in new[] { "loggap", "wronggap" })
            {
                await Feed(user, sample.Replace("2P 的全部路线已完成", "踏鞴砂 的全部路线已完成")
                    .Replace("已开书，进入节能占位模式", "已按 F2 打开静止界面，进入节能占位模式"));
                var previous = await Read(user);
                RunRecordStore.CloseRun(new RunClose
                {
                    RunId = previous.RunId, State = "Interrupted", Detail = "跨天时间断档，未正常结束",
                    EndAtMs = start.AddSeconds(86).ToUnixTimeMilliseconds(), EndDay = day.ToString("yyyy-MM-dd"),
                    IsBackfilled = true, SrcFileEnd = Path.GetFileName(file)
                });
                Check((await Read(user)).State == "Interrupted", "stale open row closed before receipt recovery");
            }
            await Feed("unconfirmed", sample);
            await Feed("wrongride", sample);
            await Feed("unpositioned", sample.Replace("2P 的全部路线已完成", "普通路线完成"));
            RunRecordCollector.ResetForTest();
            string log = Directory.CreateDirectory(Path.Combine(folder.FullName, day.ToString("yyyy-MM-dd"), "Application")).FullName;
            var users = new Dictionary<string, string>();
            foreach (string user in new[] { "archive", "unconfirmed", "wrongride", "unpositioned", "loggap", "wronggap" })
            {
                users[user + "-id"] = user;
                Guid seat = Guid.NewGuid(), ride = Guid.NewGuid();
                void Write(DateTimeOffset at, string action, string result, Guid trip)
                {
                    string json = JsonSerializer.Serialize(new { AccountId = user + "-id", Role = seat, Action = action,
                        Result = result, Reason = "车次标识 " + trip.ToString("N") });
                    File.AppendAllText(Path.Combine(log, "SoulLink.app.session-7.log.old"),
                        $"{at:yyyy-MM-dd HH:mm:ss.fff zzz} [PID 1] [coop-dogfood] {json}\n");
                }
                Write(start.AddSeconds(-10), "发车执行", "已请求启动 BetterGI", ride);
                Write(close, "占位后关闭 BetterGI", user == "unconfirmed" ? "未确认关闭" : "已关闭",
                    user is "wrongride" or "wronggap" ? Guid.NewGuid() : ride);
            }
            Check(await RunRecordStore.RecoverPositionedGuestsAsync(users, folder.FullName) == 2 &&
                (await Read("archive")).State == "Finished" &&
                RunRecordStore.ReadIngestCheckpoint("archive", file)?.OpenRunId == "", "restart repairs matching receipt and clears checkpoint");
            var fixedGap = await Read("loggap");
            Check(fixedGap.State == "Finished" && fixedGap.EndAtMs == close.ToUnixTimeMilliseconds() &&
                (await Read("wronggap")).State == "Interrupted" &&
                await RunRecordStore.RecoverPositionedGuestsAsync(users, folder.FullName) == 0,
                "inferred gap requires matching dispatch, positioning and shutdown, exactly once");
            Check((await Read("unconfirmed")).State == "Running" && (await Read("wrongride")).State == "Running" &&
                (await Read("unpositioned")).State == "Running", "reject unconfirmed shutdown, mismatched ride or missing positioning");
        }
        finally
        {
            await RunRecordStore.ShutdownAsync();
            folder.Delete(recursive: true);
        }
    }
}
