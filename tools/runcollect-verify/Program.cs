using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SoulLink.Services;

internal static class Program
{
    private const string Acct = "A4";
    private static string Q(string s) => "\"" + s + "\"";   // wrap in quotes

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (Environment.GetEnvironmentVariable("RUN_COLLECT_COOP_PROHIBITION_ONLY") == "1")
        {
            await CoopProhibitionCheck.RunAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("RUN_COLLECT_COOP_GUEST_ONLY") == "1")
        {
            await CoopGuestCompletionCheck.RunAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("RUN_COLLECT_PICK_INTERACTION_ONLY") == "1")
        {
            await PickInteractionCheck.RunAsync();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("RUN_COLLECT_INTERRUPTIONS_ONLY") == "1")
        {
            await ScenarioRequestedInterruptions();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("RUN_COLLECT_COMBAT_FEEDBACK_ONLY") == "1")
        {
            await ScenarioCombatStrategyFeedback();
            await ScenarioFeedbackBatch();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("RUN_COLLECT_CHARACTER_EVENTS_ONLY") == "1")
        {
            await T6Scenarios.ScenarioCharacterEvents();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("RUN_COLLECT_ROUTE_OUTCOMES_ONLY") == "1")
        {
            await T6Scenarios.ScenarioRouteOutcomes();
            return 0;
        }
        if (Environment.GetEnvironmentVariable("RUN_COLLECT_INVESTIGATION_ONLY") == "1")
        {
            await T6Scenarios.ScenarioInvestigationPicks();
            return 0;
        }
        string db = Path.Combine(Path.GetTempPath(), "runcollect-verify-" + Guid.NewGuid().ToString("N")[..8] + ".db");
        await RunRecordStore.UseIsolatedForTest(db, (tag, ex) =>
        {
            if (ex != null) Console.WriteLine("[store-diag] " + tag + ": " + ex.Message);
        });
        RunRecordCollector.ResetForTest();

        // store smoke: AddError roundtrip
        {
            RunRecordStore.AddRun(new RunRecord { RunId = "smoke", Account = Acct, GroupName = "smoke-g", StartAtMs = 1000 });
            RunRecordStore.AddError(new ErrorRecord { RunId = "smoke", TsMs = 2000, Level = "ERR", Message = "m", Detail = "d" });
            await Task.Delay(400);
            var se = await RunRecordStore.QueryErrorsAsync("smoke");
            Console.WriteLine("store-smoke errs=" + se.Count);
        }

        int failures = 0;
        if (Environment.GetEnvironmentVariable("RUN_COLLECT_ISOLATION_ONLY") == "1")
            return await ScenarioInterleavedAccountsAndDays();
        if (Environment.GetEnvironmentVariable("T44_ONLY") == "1")
        { return await T44Bench.Run(); }
        if (Environment.GetEnvironmentVariable("T35_ONLY") == "1")
        { failures += await T35Scenarios.RunAll(); Console.WriteLine(); Console.WriteLine(failures == 0 ? "T35-ALL-PASS" : "T35-FAILURES=" + failures); return failures == 0 ? 0 : 1; }
        failures += await T35Scenarios.RunAll();  // t35 pick_event 跨 chunk 去重修复验收
        failures += await T10Scenarios.RunAll();  // t10 状态时段接线验收
        failures += await T6Scenarios.RunAll();   // t6 全套（每场景独立隔离 DB）
        await RunRecordStore.UseIsolatedForTest(db, (tag, ex) => { if (ex != null) Console.WriteLine("[store-diag] " + tag); });
        RunRecordCollector.ResetForTest();
        failures += await ScenarioInterleavedAccountsAndDays();
        failures += await ScenarioCrossDay();
        failures += await ScenarioCrossDayRestart();
        failures += await ScenarioRealLog();
        failures += await ScenarioIdempotentRescan();
        await ScenarioRequestedInterruptions();
        Console.WriteLine();
        Console.WriteLine(failures == 0 ? "ALL-PASS" : "FAILURES=" + failures);
        return failures == 0 ? 0 : 1;
    }

    private static async Task ScenarioRequestedInterruptions()
    {
        const string account = "interrupt-test";
        var day = DateTime.Today;
        string file = $"better-genshin-impact{day:yyyyMMdd}.log";
        string database = Path.Combine(Path.GetTempPath(), $"runcollect-interruption-{Guid.NewGuid():N}.db");
        await RunRecordStore.UseIsolatedForTest(database, (tag, error) =>
        {
            if (error != null) Console.WriteLine($"[store-diag] {tag} {error.Message}");
        });
        RunRecordCollector.ResetForTest();
        var stream = new BgiLogParser.Stream();
        var lines = new List<BgiLogBatchLine>();
        Feed("""
            [01:00:00.000] [INF]
            配置组 "测试组" 加载完成，共1个脚本，开始执行
            [01:00:01.000] [INF]
            → "任务启动！"
            [01:00:02.000] [INF]
            → 开始执行地图追踪任务: "测试路线.json"
            [01:00:03.000] [INF]
            检测到您配置的停止快捷键"F12"按下，停止当前执行任务
            [01:00:03.020] [ERR] BetterGenshinImpact.Service.ScriptService
            """);
        Feed("""
            执行脚本时发生异常: "Error: A task was canceled."
            [01:00:03.040] [INF]
            → 脚本执行结束: "测试路线.json"
            [01:00:04.000] [INF]
            → "任务结束"
            [01:00:04.001] [WRN] BetterGenshinImpact.Service.ScriptService
            """);
        Feed("""
            配置组 "测试组" 未成功完成，结果: Failed
            [01:00:05.000] [INF]
            配置组 "测试组" 加载完成，共1个脚本，开始执行
            [01:00:06.000] [INF]
            ["IPC task.suspend"] 已保存中断上下文: Type="group", Group="测试组", Index=0
            [01:00:07.000] [INF]
            → "任务结束"
            [01:00:07.005] [INF]
            配置组 "测试组" 已让位联机锄地批次，后续节点不再起步
            [01:00:08.000] [INF]
            配置组 "测试组" 加载完成，共1个脚本，开始执行
            [01:00:09.000] [ERR] BetterGenshinImpact.Service.ScriptService
            执行脚本时发生异常: "真正的脚本错误"
            [01:00:10.000] [WRN] BetterGenshinImpact.Service.ScriptService
            配置组 "测试组" 未成功完成，结果: Failed
            """);

        var runs = (await RunRecordStore.QueryRunDayAsync(account, day)).OrderBy(run => run.StartAtMs).ToArray();
        Require(runs.Length == 3, "三次运行分别留存");
        Require(runs[0].State == "Interrupted" && runs[0].Detail == BgiLogParser.HotkeyInterruption
            && runs[0].EndAtMs == new DateTimeOffset(day.AddHours(1).AddMilliseconds(4_001)).ToUnixTimeMilliseconds(),
            "取消异常跨块归入停止快捷键中断，结束时间对应配置组收尾");
        Require(runs[1].State == "Interrupted" && runs[1].Detail == BgiLogParser.TeaBagInterruption,
            "茶包让位归入中断");
        Require(runs[2].State == "Failed", "再次运行发生真实故障仍统计为失败");
        var routes = await RunRecordStore.QueryRoutesAsync(runs[0].RunId);
        Require(routes.Any(route => route.Name == "测试路线.json" && route.State == "Interrupted"),
            "取消后打印脚本结束的路线仍标记为中断");
        Require((await RunRecordStore.QueryErrorsAsync(runs[0].RunId)).Count == 0
            && (await RunRecordStore.QueryErrorsAsync(runs[2].RunId)).Count == 1,
            "取消堆栈从错误明细剔除，真实脚本错误保留");
        Require((await RunRecordStore.QueryGroupsAsync(account)).Single().Failures == 1, "汇总只计一次失败");
        Require(lines.Count(line => (line.Issues & BgiLogIssues.Error) != 0) == 1
            && lines.Count(line => (line.Issues & BgiLogIssues.Warning) != 0) == 1
            && lines.Count(line => (line.Issues & BgiLogIssues.Failure) != 0) == 1,
            "日志计数排除两次主动中断");
        Require((await RunRecordStore.QueryRawEventsAsync(account, file))
            .Any(line => line.Anchor == "run_interrupt_cleanup" && line.RawText.Contains("A task was canceled")),
            "取消日志原文保留用于核对");
        Feed("""
            [01:00:11.000] [INF] 配置组 "测试组" 加载完成，共1个脚本，开始执行
            [01:06:11.000] [INF] 脚本仍在执行
            """);
        var checkpoint = RunRecordCollector.CaptureIngestState(account, file);
        Require(checkpoint.RunId.Length > 0 && await RunRecordStore.CommitIngestAsync(account, file,
            new("fixture", "fixture", 100, 100, 1, checkpoint.RunId, checkpoint.Json),
            RunRecordStore.CaptureIngest(() => { }, account)), "保存同名重跑的独立检查点");
        RunRecordCollector.ShutdownSpans();
        RunRecordCollector.ResetForTest();
        await RunRecordCollector.EnsureBootedAsync();
        RunRecordCollector.BeginIngestFile(account, file, RunRecordStore.ReadIngestCheckpoint(account, file)!.Value.OpenState);
        Require(RunRecordCollector.CaptureIngestState(account, file).RunId == checkpoint.RunId
            && (await RunRecordStore.LoadOpenRunsAsync(account)).Single().RunId == checkpoint.RunId,
            "更新重连同一份日志，超过五分钟没有拾取或路线事件也应继续运行");
        Feed("[01:06:12.000] [INF] 配置组 \"测试组\" 执行结束");
        var after = (await RunRecordStore.QueryRunDayAsync(account, day)).OrderBy(run => run.StartAtMs).ToArray();
        Require(after.Length == 4 && after[3].RunId == checkpoint.RunId && after[3].State == "Finished"
            && after[0].State == "Interrupted" && after[1].State == "Interrupted" && after[2].State == "Failed",
            "续读结束锚点只关闭恢复的运行，不覆盖历史中断和失败");
        RunRecordCollector.ResetForTest();
        RunRecordCollector.BeginIngestFile(account, file, RunRecordStore.ReadIngestCheckpoint(account, file)!.Value.OpenState);
        Require(RunRecordCollector.CaptureIngestState(account, file).RunId.Length == 0,
            "已结束运行即使仍有旧检查点也不能复活");
        Console.WriteLine("INTERRUPTIONS-PASS");

        void Feed(string text)
        {
            var batch = new BgiLogBatch(text + "\n", file, stream: stream);
            lines.AddRange(batch.Lines);
            RunRecordCollector.Feed(account, batch, file);
        }

        static void Require(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
        }
    }

    private static async Task ScenarioCombatStrategyFeedback()
    {
        const string user = "combat-feedback-test";
        var day = DateTime.Today;
        string file = $"better-genshin-impact{day:yyyyMMdd}.log";
        const string messages = """
            [14:40:51.000] [ERR] Combat
            战斗策略脚本中出现未知的方法: keyprss
            [14:40:51.010] [ERR] Tracking
            执行地图追踪时候发生错误: 战斗策略脚本中出现未知的方法: keyprss
            [14:40:52.000] [ERR] Tracking
            路线未正常完成、坐标获取异常或不处于主界面，不记录运行数据
            """;
        await RunRecordStore.UseIsolatedForTest(Path.Combine(Path.GetTempPath(), $"combat-feedback-{Guid.NewGuid():N}.db"),
            (tag, error) => Console.WriteLine($"{tag} {error?.Message}"));
        RunRecordCollector.ResetForTest();
        var feedback = new System.Collections.Concurrent.ConcurrentQueue<ErrorRecord>();
        var logMatches = new System.Collections.Concurrent.ConcurrentQueue<RunRecordStore.FeedbackLogMatch>();
        if (BgiLogParser.ErrorKind("战斗策略脚本执行失败") == BgiLogParser.CombatStrategyErrorKind)
            throw new InvalidOperationException("非未知方法的日志不应触发自动反馈");
        RunRecordStore.LiveErrorRecorded += feedback.Enqueue;
        RunRecordStore.LiveFeedbackLogMatched += logMatches.Enqueue;
        try
        {
            RunRecordCollector.Feed(user, """
                [14:40:47.000] [INF] ScriptService
                配置组 "战斗策略验证" 加载完成，共1个脚本，开始执行
                [14:40:48.000] [INF] ScriptService
                → 开始执行地图追踪任务: "策略路线.json"

                """ + messages + """

                [14:40:53.000] [INF] ScriptService
                配置组 "战斗策略验证" 执行结束
                """, file);
            var run = (await RunRecordStore.QueryRunDayAsync(user, day)).Single();
            var errors = await RunRecordStore.QueryErrorsAsync(run.RunId);
            if (errors.Count != 3 || errors.Count(e => e.Kind == BgiLogParser.CombatStrategyErrorKind) != 2
                || feedback.Count != 1 || feedback.Single().Kind != BgiLogParser.CombatStrategyErrorKind)
                throw new InvalidOperationException($"日志或反馈次数不符，日志 {errors.Count}，反馈 {feedback.Count}");
            RunRecordCollector.Feed("standalone", messages + "\n[14:40:53.000] [INF] Tracking\n结束\n", file);
            RunRecordCollector.Feed("tracking-only", """
                [14:40:51.010] [ERR] Tracking
                执行地图追踪时候发生错误: 战斗策略脚本中出现未知的方法: keyprss
                [14:40:52.000] [INF] Tracking
                结束
                """, file);
            using (RunRecordCollector.EnterBackfillMode())
                RunRecordCollector.Feed("historical", messages + "\n[14:40:53.000] [INF] Tracking\n结束\n", file);
            if (feedback.Count != 3) throw new InvalidOperationException("任务不限的实时反馈或历史回填判定不符");
            const string feedbackLogs = """
                [14:51:00.000] [WRN] TaskControl
                此路线出现3次卡死，重试一次路线或放弃此路线！
                [14:51:01.000] [INF] TaskControl
                已脱离卡死
                [14:51:02.000] [DBG] TaskControl
                测试喵
                [14:51:03.000] [INF] Pick
                无有效结果，不交互
                [14:51:04.000] [INF] TaskControl
                识别到"黑铜号角"，不交互
                [14:51:05.000] [INF] TaskControl
                结束
                """;
            RunRecordCollector.Feed("feedback-live", feedbackLogs + "\n", file);
            using (RunRecordCollector.EnterBackfillMode())
                RunRecordCollector.Feed("feedback-historical", feedbackLogs + "\n", file);
            if (logMatches.Count != 4 || logMatches.Count(x => x.Kind == BgiLogParser.RouteStuckFeedbackKind) != 2
                || logMatches.Count(x => x.Kind == BgiLogParser.CatMentionFeedbackKind) != 1
                || logMatches.Count(x => x.Kind == BgiLogParser.SkipInteractionFeedbackKind) != 1)
                throw new InvalidOperationException("卡死、喵或历史日志的自动反馈触发次数不符");

            const string teaBag = """
                [15:00:00.000] [INF] Startup
                更好的原神 "0.67.2+lcb.23.2-NexusBGI-fix6"
                [15:00:01.000] [ERR] TaskControl
                普通报错喵
                [15:00:02.000] [INF] Startup
                更好的原神 "0.67.2"
                [15:00:03.000] [ERR] TaskControl
                普通版本报错
                [15:00:04.000] [INF] TaskControl
                结束
                """;
            RunRecordCollector.Feed("teabag-live", teaBag + "\n", file);
            using (RunRecordCollector.EnterBackfillMode())
                RunRecordCollector.Feed("teabag-historical", teaBag + "\n", file);
            if (feedback.Count != 4 || feedback.Count(x => x.AutomaticFeedbackKind == BgiLogParser.TeaBagErrorFeedbackKind) != 1
                || logMatches.Count != 4)
                throw new InvalidOperationException("茶包版自动反馈未正确区分版本或规则优先级");
            Console.WriteLine("AUTOMATIC FEEDBACK RULES PASS");
        }
        finally
        {
            RunRecordStore.LiveErrorRecorded -= feedback.Enqueue;
            RunRecordStore.LiveFeedbackLogMatched -= logMatches.Enqueue;
        }
    }

    private static async Task ScenarioFeedbackBatch()
    {
        const string endpoint = "feedback-test";
        const long start = 100_000L, hour = 3_600_000L;
        string db = Path.Combine(Path.GetTempPath(), $"feedback-batch-{Guid.NewGuid():N}.db");
        void Diagnostic(string tag, Exception? error) => Console.WriteLine($"{tag} {error?.Message}");
        await RunRecordStore.UseIsolatedForTest(db, Diagnostic);
        Guid first = Guid.NewGuid();
        RunRecordStore.QueueFeedback(endpoint, first, "莫酱", BgiLogParser.SkipInteractionFeedbackKind, start);
        RunRecordStore.QueueFeedback(endpoint, first, "莫酱", BgiLogParser.SkipInteractionFeedbackKind, start);
        RunRecordStore.QueueFeedback(endpoint, Guid.NewGuid(), "莫酱", BgiLogParser.SkipInteractionFeedbackKind, start + 1);
        RunRecordStore.QueueFeedback(endpoint, Guid.NewGuid(), "汐姐姐", BgiLogParser.RouteStuckFeedbackKind, start + 2);
        if (await RunRecordStore.TakeFeedbackBatchAsync(endpoint, start + hour - 1) != null)
            throw new InvalidOperationException("自动反馈未满一小时就出队");
        var batch = await RunRecordStore.TakeFeedbackBatchAsync(endpoint, start + hour);
        if (batch?.Sequence != 1 || batch.Counts.Length != 2 || batch.Counts.Sum(x => x.Count) != 3)
            throw new InvalidOperationException("首次反馈批次计数不符");

        RunRecordStore.QueueFeedback(endpoint, Guid.NewGuid(), "喵老湿", BgiLogParser.CatMentionFeedbackKind, start + hour + 1);
        await RunRecordStore.UseIsolatedForTest(db, Diagnostic);
        if (await RunRecordStore.TakeFeedbackBatchAsync(endpoint, start + 2 * hour - 1) != null)
            throw new InvalidOperationException("重启后丢失发送节拍");
        var retry = await RunRecordStore.TakeFeedbackBatchAsync(endpoint, start + 2 * hour);
        if (retry?.Sequence != batch.Sequence || !retry.Counts.SequenceEqual(batch.Counts))
            throw new InvalidOperationException("重试数据与原批次不一致");
        RunRecordStore.CompleteFeedbackBatch(endpoint, retry.Sequence, retry.Sequence, accepted: true);
        var next = await RunRecordStore.TakeFeedbackBatchAsync(endpoint, start + 3 * hour);
        if (next?.Sequence != 2 || next.Counts.Single().Developer != "喵老湿")
            throw new InvalidOperationException("确认前后批次未正确隔离");
        Console.WriteLine("HOURLY FEEDBACK OUTBOX PASS");
    }

    private static async Task<int> ScenarioInterleavedAccountsAndDays()
    {
        Console.WriteLine("=== Realtime and historical logs interleaved across accounts and days ===");
        const string firstAccount = "audit-a", secondAccount = "audit-b", group = "audit-shared";
        var today = DateTime.Today;
        var yesterday = today.AddDays(-1);
        string todayFile = $"better-genshin-impact{today:yyyyMMdd}.log";
        string yesterdayFile = $"better-genshin-impact{yesterday:yyyyMMdd}.log";
        string Header(string time, string logger) => $"[{time}.000] [INF] [Primary:S3:P1:T1] {logger}\n";
        string start = Header("00:00:01", "ScriptService") + $"配置组 {Q(group)} 加载完成，共1个脚本，开始执行\n";
        string pick = Header("00:00:02", "TemplatePickupService") + $"交互或拾取：{Q("游医")}\n";
        string laterPick = Header("00:00:03", "TemplatePickupService") + $"交互或拾取：{Q("幸运儿")}\n";
        string end = Header("00:00:04", "ScriptService") + $"配置组 {Q(group)} 执行结束\n";

        RunRecordCollector.OnFileChanged(firstAccount, todayFile);
        RunRecordCollector.Feed(firstAccount, start + pick, todayFile);
        using (RunRecordCollector.EnterBackfillMode())
        {
            RunRecordCollector.OnFileChanged(firstAccount, yesterdayFile);
            RunRecordCollector.Feed(firstAccount, start + pick + end, yesterdayFile);
            RunRecordCollector.CloseOpenForBackfill(firstAccount, yesterdayFile);
        }
        RunRecordCollector.OnFileChanged(secondAccount, todayFile);
        RunRecordCollector.Feed(secondAccount, start + pick + end, todayFile);
        RunRecordCollector.Feed(firstAccount, laterPick + end, todayFile);
        await RunRecordStore.FlushAsync();

        var firstPass = (await RunRecordStore.QueryRunsAsync(firstAccount, 7))
            .Where(r => r.GroupName == group).ToDictionary(r => r.RunId);
        var pickCounts = new Dictionary<string, int>();
        foreach (var run in firstPass.Values)
            pickCounts[run.RunId] = (await RunRecordStore.QueryPickEventsAsync(run.RunId)).Count;

        // Repeat the exact historical batch as after a restart. The live state's prior
        // run and the other account's identically named run must be left alone.
        RunRecordCollector.ResetForTest();
        using (RunRecordCollector.EnterBackfillMode())
        {
            RunRecordCollector.OnFileChanged(firstAccount, yesterdayFile);
            RunRecordCollector.Feed(firstAccount, start + pick + end, yesterdayFile);
            RunRecordCollector.CloseOpenForBackfill(firstAccount, yesterdayFile);
        }
        await RunRecordStore.FlushAsync();

        var firstRuns = (await RunRecordStore.QueryRunsAsync(firstAccount, 7)).Where(r => r.GroupName == group).ToArray();
        var secondRuns = (await RunRecordStore.QueryRunsAsync(secondAccount, 7)).Where(r => r.GroupName == group).ToArray();
        bool IsRun(RunRecord row, DateTime day, int picks) =>
            row.StartDay == $"{day:yyyy-MM-dd}" && row.EndDay == row.StartDay && row.Picks == picks && row.State == "Finished";
        bool passed = firstRuns.Length == 2 && firstRuns.Any(r => IsRun(r, yesterday, 1))
            && firstRuns.Any(r => IsRun(r, today, 2)) && secondRuns.Length == 1 && IsRun(secondRuns[0], today, 1);
        bool replayUnchanged = firstRuns.Length == firstPass.Count;
        foreach (var row in firstRuns)
        {
            replayUnchanged &= firstPass.TryGetValue(row.RunId, out var before) &&
                row.StartAtMs == before.StartAtMs && row.EndAtMs == before.EndAtMs &&
                row.Picks == before.Picks &&
                (await RunRecordStore.QueryPickEventsAsync(row.RunId)).Count == pickCounts[row.RunId];
        }
        Console.WriteLine(passed ? "PASS: account/day isolation" : "FAIL: account/day isolation");
        Console.WriteLine(replayUnchanged ? "PASS: historical replay is idempotent" : "FAIL: historical replay changed results");
        passed &= replayUnchanged;
        if (!passed)
            foreach (var row in firstRuns.Concat(secondRuns)) Console.WriteLine($"{row.Account} {Describe(row)}");
        return passed ? 0 : 1;
    }

    // ── 手工跨天样本 ─────────────────────────────────────────────
    private static string Day1Log()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[22:59:50.000] [INF] [Primary:S3:P1:T1] BetterGenshinImpact.Service.ScriptService");
        sb.AppendLine("配置组任务执行: 1/1");
        sb.AppendLine("[23:00:00.000] [INF] [Primary:S3:P1:T1] BetterGenshinImpact.Service.ScriptService");
        sb.AppendLine("配置组 " + Q("联机锄地-罐子") + " 加载完成，共1个脚本，开始执行");
        sb.AppendLine("[23:00:10.000] [INF] [Primary:S3:P1:T1] BetterGenshinImpact.Service.ScriptService");
        sb.AppendLine("→ 开始执行JS脚本: " + Q("锄地一条龙（联机）"));
        sb.AppendLine("[23:46:17.240] [INF] [Primary:S3:P1:T1] AutoHoeingTask");
        sb.AppendLine("[DEBUG] 进入路线循环，count=1，route=" + Q("07【额外】至冬-旧基捷城西盗罐者6.json"));
        sb.AppendLine("[23:47:26.142] [INF] [Primary:S3:P1:T1] TemplatePickupService");
        sb.AppendLine("交互或拾取：" + Q("游医"));
        sb.AppendLine("[23:59:59.000] [INF] [Primary:S3:P1:T1] TemplatePickupService");
        sb.AppendLine("交互或拾取：" + Q("幸运儿"));
        return sb.ToString();
    }

    private static string Day2Log()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[00:10:00.000] [INF] [Primary:S3:P1:T1] TemplatePickupService");
        sb.AppendLine("交互或拾取：" + Q("游医"));
        sb.AppendLine("[00:59:30.000] [INF] [Primary:S3:P1:T1] AutoHoeingTask");
        sb.AppendLine("[DEBUG] 进入路线循环，count=2，route=" + Q("99-ZZZZ996璃月-明蕴镇神像.json"));
        sb.AppendLine("[01:00:00.000] [INF] [Primary:S3:P1:T1] AutoHoeingTask");
        sb.AppendLine("→ 脚本执行结束: " + Q("99-ZZZZ996璃月-明蕴镇神像.json"));
        sb.AppendLine("[01:00:00.500] [INF] [Primary:S3:P1:T1] ScriptService");
        sb.AppendLine("→ 脚本执行结束: " + Q("锄地一条龙（联机）") + ", 耗时: 119分50.5秒");
        sb.AppendLine("[01:00:01.000] [INF] [Primary:S3:P1:T1] ScriptService");
        sb.AppendLine("配置组 " + Q("联机锄地-罐子") + " 执行结束");
        return sb.ToString();
    }

    private static async Task<int> ScenarioCrossDay()
    {
        Console.WriteLine("=== Scenario 1: cross-day 23:00 -> next-day 01:00 ===");
        RunRecordCollector.ResetForTest();
        string f1 = "better-genshin-impact20261124.log";
        string f2 = "better-genshin-impact20261125.log";
        RunRecordCollector.Feed(Acct, Day1Log(), f1);
        RunRecordCollector.OnFileChanged(Acct, f2);
        RunRecordCollector.Feed(Acct, Day2Log(), f2);
        await Task.Delay(600);

        var runs = (await RunRecordStore.QueryRunsAsync(Acct, 7))
            .Where(r => r.GroupName == "联机锄地-罐子").OrderBy(r => r.StartAtMs).ToList();
        int fail = 0;
        // ★ t6 语义更新：换文件 = 拆 2 段（O1-O6 见 T6Scenarios 全量断言）
        if (runs.Count != 2) { Console.WriteLine("FAIL: 换文件应落 2 段，实际 " + runs.Count); return 1; }
        var seg1 = runs[0]; var seg2 = runs[1];
        if (seg1.StartAtMs != Ms("2026-11-24 23:00:00.000")) { fail++; Console.WriteLine("FAIL seg1.start=" + Iso(seg1.StartAtMs)); }
        if (seg2.GroupName.Length == 0) { fail++; Console.WriteLine("FAIL seg2 组名丢失"); }
        if (seg1.Picks + seg2.Picks != 3) { fail++; Console.WriteLine("FAIL picks 拆分=" + seg1.Picks + "+" + seg2.Picks + " (expect 合计 3)"); }
        Console.WriteLine("seg1: " + Describe(seg1));
        Console.WriteLine("seg2: " + Describe(seg2));
        return fail;
    }

    private static string Day2RestartLog()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[00:30:00.000] [INF] [Primary:S3:P1:T1] TemplatePickupService");
        sb.AppendLine("交互或拾取：" + Q("幸运儿"));
        sb.AppendLine("[01:00:00.000] [INF] [Primary:S3:P1:T1] ScriptService");
        sb.AppendLine("配置组 " + Q("重启续跑组") + " 执行结束");
        return sb.ToString();
    }

    private static async Task<int> ScenarioCrossDayRestart()
    {
        Console.WriteLine("=== Scenario 2: restart, rescan day2 (is_backfilled=1) ===");
        // 重建「23:00 起跑后程序崩溃」的 DB 状态：喂 day1 前缀（只有 start，无收尾），
        // 然后清内存模拟重启，再喂 day2。
        var day1Prefix = new StringBuilder();
        day1Prefix.AppendLine("[23:00:00.000] [INF] [Primary:S3:P1:T1] ScriptService");
        day1Prefix.AppendLine("配置组 " + Q("重启续跑组") + " 加载完成，共1个脚本，开始执行");
        day1Prefix.AppendLine("[23:30:00.000] [INF] [Primary:S3:P1:T1] TemplatePickupService");
        day1Prefix.AppendLine("交互或拾取：" + Q("游医"));
        RunRecordCollector.ResetForTest();
        RunRecordCollector.Feed(Acct, day1Prefix.ToString(), "better-genshin-impact20261124.log");
        await Task.Delay(500);
        RunRecordCollector.ResetForTest();   // ← 模拟重启：内存窗口全丢，DB open 行仍在
        RunRecordCollector.Feed(Acct, Day2RestartLog(), "better-genshin-impact20261125.log");
        await Task.Delay(600);

        var runs = await RunRecordStore.QueryRunsAsync(Acct, 7);
        var run = runs.FirstOrDefault(r => r.GroupName == "重启续跑组" && r.EndAtMs != null);
        int fail = 0;
        if (run == null) { Console.WriteLine("FAIL: closed run missing"); return 1; }
        if (run.StartAtMs != Ms("2026-11-24 23:00:00.000")) { fail++; Console.WriteLine("FAIL start=" + Iso(run.StartAtMs) + " (expect 24 23:00)"); }
        if (run.IsBackfilled != true) { fail++; Console.WriteLine("FAIL is_backfilled=" + run.IsBackfilled + " (expect true)"); }
        if (run.IsCrossDay != true) { fail++; Console.WriteLine("FAIL is_cross_day"); }
        // 重启前窗口内的拾取只在内存，重启即丢（与 RouteLedger JSONL 同语义，契约 §7.2 只承诺起止时间与补全）
        if (run.Picks != 0) { fail++; Console.WriteLine("FAIL picks=" + run.Picks + " (expect 0: in-memory only)"); }
        Console.WriteLine("backfilled run: " + Describe(run));
        return fail;
    }

    private static async Task<int> ScenarioRealLog()
    {
        Console.WriteLine("=== Scenario 3: real log 20261124 (read-only) ===");
        RunRecordCollector.ResetForTest();
        string path = @"D:\AAA挂机专区\A4\BetterGI\log\better-genshin-impact20261124.log";
        if (!File.Exists(path)) { Console.WriteLine("SKIP: real log not found"); return 0; }
        string text = await File.ReadAllTextAsync(path, Encoding.UTF8);
        string file = Path.GetFileName(path);
        var lines = text.Split('\n');
        var sb = new StringBuilder();
        int fed = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            sb.Append(lines[i]);
            if (i < lines.Length - 1) sb.Append('\n');
            if ((i + 1) % 2000 == 0 || i == lines.Length - 1)
            {
                RunRecordCollector.Feed(Acct, sb.ToString(), file);
                sb.Clear();
                fed++;
            }
        }
        Console.WriteLine("chunks fed=" + fed + ", lines=" + lines.Length);
        await Task.Delay(800);

        var runs = await RunRecordStore.QueryRunsAsync(Acct, 30);
        int fail = 0;
        Console.WriteLine("runs captured: " + runs.Count);
        foreach (var r in runs) Console.WriteLine("  " + Describe(r));

        var hoedRun = runs.FirstOrDefault(r => r.GroupName == "联机锄地-罐子" && r.StartAtMs == Ms("2026-11-24 21:45:17.239"));
        if (hoedRun != null)
        {
            var routes = await RunRecordStore.QueryRoutesAsync(hoedRun.RunId);
            Console.WriteLine("routes under 联机锄地-罐子: " + routes.Count + "（t6 语义：1 script + 10 route + 10 地图追踪 script 触达）");
            foreach (var rt in routes.Take(12)) Console.WriteLine("  " + Describe(rt));
            // t6 语义：地图追踪 script 与 route 同名成对（不再 11）；幂等由 S4/T6-7 断言
            var errs = await RunRecordStore.QueryErrorsAsync(hoedRun.RunId);
            Console.WriteLine("errs under 联机锄地-罐子: " + errs.Count);
            foreach (var er in errs) Console.WriteLine("  " + Describe(er));
        }
        var jarRun = runs.FirstOrDefault(r => r.GroupName == "罐子激活");
        if (jarRun != null)
        {
            var jroutes = await RunRecordStore.QueryRoutesAsync(jarRun.RunId);
            Console.WriteLine("routes under 罐子激活: " + jroutes.Count + "（t6 语义：3 script + 8 cd_line）");
            foreach (var rt in jroutes) Console.WriteLine("  " + Describe(rt));
            var jerrs = await RunRecordStore.QueryErrorsAsync(jarRun.RunId);
            Console.WriteLine("errs under 罐子激活: " + jerrs.Count + " (expect >0 with full stack)");
            foreach (var er in jerrs.Take(4)) Console.WriteLine("  " + Describe(er));
            var withStack = jerrs.FirstOrDefault(e => e.Detail.Contains("ScriptEngineException"));
            if (withStack == null) { fail++; Console.WriteLine("FAIL: no err with full ClearScript stack"); }
            else
            {
                Console.WriteLine("FULL-STACK err detailLines=" + withStack.Detail.Split('\n').Length + " type=" + withStack.ExceptionType);
                Console.WriteLine("  msg=" + withStack.Message);
                Console.WriteLine("  detail head: " + Trunc(withStack.Detail, 160).Replace("\n", " | "));
            }
            var scriptWithErr = jroutes.FirstOrDefault(r => r.State == "Failed");
            if (scriptWithErr == null) { fail++; Console.WriteLine("FAIL: no Failed script route"); }
            else Console.WriteLine("Failed script: " + scriptWithErr.Name);
        }
        if (jarRun != null && jarRun.State != "Failed") { fail++; Console.WriteLine("FAIL jarRun state=" + jarRun.State); }
        if (hoedRun != null && hoedRun.State != "Finished") { fail++; Console.WriteLine("FAIL hoedRun state=" + hoedRun.State); }
        return fail;
    }

    private static async Task<int> ScenarioIdempotentRescan()
    {
        Console.WriteLine("=== Scenario 4: full rescan must not duplicate ===");
        string path = @"D:\AAA挂机专区\A4\BetterGI\log\better-genshin-impact20261124.log";
        if (!File.Exists(path)) { Console.WriteLine("SKIP: real log not found"); return 0; }
        string text = await File.ReadAllTextAsync(path, Encoding.UTF8);
        string file = Path.GetFileName(path);

        var before = await RunRecordStore.QueryRunsAsync(Acct, 30);
        int beforeRoutes = 0, beforeErrs = 0;
        foreach (var r in before)
        {
            beforeRoutes += (await RunRecordStore.QueryRoutesAsync(r.RunId)).Count;
            beforeErrs += (await RunRecordStore.QueryErrorsAsync(r.RunId)).Count;
        }

        RunRecordCollector.Feed(Acct, text, file);   // 全量重喂（模拟重启 cursor=0）
        await Task.Delay(800);

        var after = await RunRecordStore.QueryRunsAsync(Acct, 30);
        int afterRoutes = 0, afterErrs = 0;
        foreach (var r in after)
        {
            afterRoutes += (await RunRecordStore.QueryRoutesAsync(r.RunId)).Count;
            afterErrs += (await RunRecordStore.QueryErrorsAsync(r.RunId)).Count;
        }

        int fail = 0;
        if (after.Count != before.Count) { fail++; Console.WriteLine("FAIL runs " + before.Count + " -> " + after.Count); }
        if (afterErrs != beforeErrs) { fail++; Console.WriteLine("FAIL errs " + beforeErrs + " -> " + afterErrs); }
        if (afterRoutes != beforeRoutes) { fail++; Console.WriteLine("FAIL routes " + beforeRoutes + " -> " + afterRoutes); }
        Console.WriteLine("idempotent: runs=" + before.Count + "/" + after.Count
            + " routes=" + beforeRoutes + "/" + afterRoutes
            + " errs=" + beforeErrs + "/" + afterErrs);
        return fail;
    }

    // ── 工具 ──────────────────────────────────────────────────────
    private static readonly DateTime Epoch = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
    private static long Ms(string iso)
    {
        // t44：对齐采集器真 UTC 语义（本地时刻补时区偏移）
        var local = DateTime.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);
        var off = TimeZoneInfo.Local.GetUtcOffset(local);
        return (long)(local - Epoch).TotalMilliseconds - (long)off.TotalMilliseconds;
    }
    private static string Iso(long ms)
    {
        var utc = Epoch.AddMilliseconds(ms);
        return utc.Add(TimeZoneInfo.Local.GetUtcOffset(utc)).ToString("yyyy-MM-dd HH:mm:ss.fff");
    }

    private static string Describe(RunRecord r)
        => $"[{r.GroupName}] {Iso(r.StartAtMs)}→{(r.EndAtMs.HasValue ? Iso(r.EndAtMs.Value) : "OPEN")}"
         + $" state={r.State} scripts={r.ScriptCount} picks={r.Picks} exp={r.Exp} mora={r.Mora}"
         + $" cross={r.IsCrossDay} backfill={r.IsBackfilled} dur={r.DurMs}ms src={r.SrcFileStart}/{r.SrcFileEnd}";

    private static string Describe(RouteRecord t)
        => $"<{t.Kind}> {t.Name} {Iso(t.StartAtMs)}→{(t.EndAtMs.HasValue ? Iso(t.EndAtMs.Value) : "OPEN")}"
         + $" state={t.State} picks={t.PickCount} detail={t.PickDetail} dur={t.DurMs}ms";

    private static string Describe(ErrorRecord e)
        => $"ERR@{Iso(e.TsMs)} type={e.ExceptionType} route={(e.RouteId ?? "-")}"
         + $" msg={Trunc(e.Message, 80)} detailLines={e.Detail.Split('\n').Length} src={e.Source}";

    private static string Trunc(string s, int n)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n] + "…");
}
