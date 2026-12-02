using System.Globalization;
using System.Text.Json;
using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static class LegacyRouteHandoffCheck
{
    private const string Uid = "legacy-route-role";

    internal static async Task RunAsync(MiyousheStore store, DateTime day)
    {
        var test = new Fixtures(store, day);
        await test.CheckTransferAsync("valid", shouldInherit: true);
        await test.CheckTransferAsync("next-ledger-second", shouldInherit: true, nextTracking: 44.659);
        await test.CheckTransferAsync("confirmed-launch", shouldInherit: true, confirmedLaunch: true);
        await test.CheckTransferAsync("no-prior-payment", shouldInherit: true, hasPriorPayment: false);
        await test.CheckTransferAsync("confirmed-launch-no-prior-payment", shouldInherit: true, confirmedLaunch: true,
            hasPriorPayment: false, earlyBattleAfterLanding: true);
        await test.CheckTransferAsync("interrupted", shouldInherit: false, failedPrevious: true);
        await test.CheckTransferAsync("failed-teleport", shouldInherit: false, failedTeleport: true);
        await test.CheckTransferAsync("next-fight", shouldInherit: false, competingFight: true);
        await test.CheckTransferAsync("already-fighting", shouldInherit: false, confirmedLaunch: true, competingFight: true);
        await test.CheckTransferAsync("other-round", shouldInherit: false, differentRound: true);
        await test.CheckTransferAsync("other-run", shouldInherit: false, differentRun: true);
        await test.CheckSpacedLaunchAsync();
        await test.CheckArchivedCoopCompletionAsync("no-arrival");
        await test.CheckArchivedCoopCompletionAsync("late-unpaired", arrival: 86.952);
        await test.CheckArchivedCoopCompletionAsync("competing-combat", competingCombat: true);
        await test.CheckScriptTeleportAsync(combatBeforeArrival: false);
        await test.CheckScriptTeleportAsync(combatBeforeArrival: true);
        await test.CheckLaterTeleportsAsync(coop: false);
        await test.CheckLaterTeleportsAsync(coop: true);
        await test.CheckRouteLoopAsync("complete-loop", progressing: true);
        await test.CheckRouteLoopAsync("start-without-progress", progressing: false);
        Console.WriteLine("PASS 旧档交接、单机与联机的后续传送、落地后三秒分界及旧闭合路线");
    }

    private sealed class Fixtures(MiyousheStore store, DateTime day)
    {
        private readonly DateTimeOffset _start = new(day.AddHours(13));
        private readonly string _file = day.ToString("'better-genshin-impact'yyyyMMdd'.log'", CultureInfo.InvariantCulture);
        private readonly string _dayText = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        internal async Task CheckTransferAsync(string scenario, bool shouldInherit, bool hasPriorPayment = true,
            bool failedPrevious = false, bool failedTeleport = false, bool competingFight = false, bool differentRound = false,
            bool differentRun = false, bool confirmedLaunch = false, bool earlyBattleAfterLanding = false,
            double nextTracking = 43.676)
        {
            string account = "handoff-" + scenario, run = account + "-run";
            const string beforeName = "before.json", afterName = "after.json";
            string beforeId = account + "-previous", afterId = account + "-next";
            string nextRun = differentRun ? account + "-new-run" : run;
            AddRun(account, run, 0, differentRun ? 43.657 : 90);
            if (differentRun) AddRun(account, nextRun, 43.657, 90);
            AddRoute(run, beforeId, beforeName, 0, 43.657, failedPrevious ? "Interrupted" : "Finished");
            AddRoute(nextRun, afterId, afterName, nextTracking, 90);
            AddRaw(account, 0, "→ 开始执行地图追踪任务：\"before.json\"");
            AddRaw(account, 43.657, "→ 脚本执行结束: \"before.json\"");
            AddRaw(account, nextTracking, "→ 开始执行地图追踪任务：\"after.json\"");
            AddRaw(account, 54.003, "传送完成，返回主界面");
            if (confirmedLaunch) RunRecordStore.AddRouteEvidence(afterId, At(46), BgiRouteEvidenceKind.TeleportStart);
            if (failedTeleport) AddRaw(account, 49, "传送失败，重试 1 次");
            if (competingFight)
            {
                double started = confirmedLaunch ? 44 : 48;
                RunRecordStore.AddRouteEvidence(afterId, At(started), BgiRouteEvidenceKind.CombatStart);
                if (confirmedLaunch) RunRecordStore.AddRouteEvidence(afterId, At(45), BgiRouteEvidenceKind.CombatEnd);
            }
            if (earlyBattleAfterLanding) RunRecordStore.AddRouteEvidence(afterId, At(55), BgiRouteEvidenceKind.CombatStart);
            if (differentRound)
            {
                RunRecordStore.AddRouteEvidence(beforeId, At(0), BgiRouteEvidenceKind.RoundStart);
                RunRecordStore.AddRouteEvidence(afterId, At(43.676), BgiRouteEvidenceKind.RoundStart);
            }
            await RunRecordStore.FlushAsync();
            if (hasPriorPayment)
                await store.SaveLedgerFactsAsync([Receipt(account, 41, 125), Receipt(account, 42, 137)], [],
                    stableOccurrences: true);
            await store.SaveLedgerFactsAsync([
                Receipt(account, 43, 114), Receipt(account, 45, 17), Receipt(account, 50, 14), Receipt(account, 56, 11), Receipt(account, 57, 13),
                Receipt(account, 59, 12)
            ], [], stableOccurrences: true);
            var diagnostic = await ReadDiagnosticAsync(account, At(43));
            if (!shouldInherit)
            {
                Expect(diagnostic?.Mark != "legacy_transfer" && diagnostic?.RouteName != beforeName,
                    scenario + " 不满足旧档交接证据，不追贴上一条");
                if (competingFight && confirmedLaunch)
                    Expect((await ReadDiagnosticAsync(account, At(50)))?.RouteName == afterName,
                        "已经在本路线内发生战斗，再传送属于本路线内部");
                return;
            }

            Expect(diagnostic?.RouteName == beforeName && diagnostic.Confidence == (confirmedLaunch ? "high" : "medium") &&
                diagnostic.Mark == (confirmedLaunch ? "" : "legacy_transfer"),
                "同组有效交接归上一条，保留确切传送或旧档推断的置信度区别");
            var before = await DailyMoraLedger.QueryAnalysisAsync(account, day);
            var previous = before.Bins.Single(row => row.RouteId == beforeId);
            Expect(previous.RecordCount == (hasPriorPayment ? 6 : 4) && previous.TotalMorale == (hasPriorPayment ? 418 : 156) &&
                before.Bins.Single(row => row.RouteId == afterId) is { RecordCount: 2, TotalMorale: 25 } &&
                before.Bins.All(row => row.RouteId.Length > 0),
                "54.003 秒落地时 56 秒仍归上一条、57 秒起归下一条，精度与总额一致");
            await MoraRouteIncome.UpdateAsync(account, Uid, default, _start.AddMinutes(3));
            string cached = await store.RunAsync(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT route_id FROM my_mora_route_income WHERE account=$a AND entry_ts_ms=$at";
                cmd.Parameters.AddWithValue("$a", account);
                cmd.Parameters.AddWithValue("$at", At(43));
                return cmd.ExecuteScalar() as string ?? "";
            }, "");
            Expect(cached == beforeId, "增量写入和日账本复用旧档交接证据");
        }

        internal async Task CheckSpacedLaunchAsync()
        {
            const string account = "handoff-spaced-launch", run = "handoff-spaced-run", before = "spaced-before", after = "spaced-after";
            AddRun(account, run, 0, 150);
            AddRoute(run, before, before, 0, 40);
            AddRoute(run, after, after, 45, 150);
            RunRecordStore.AddRouteEvidence(before, At(0), BgiRouteEvidenceKind.Tracking);
            RunRecordStore.AddRouteEvidence(before, At(40), BgiRouteEvidenceKind.RouteCompleted);
            RunRecordStore.AddRouteEvidence(after, At(45), BgiRouteEvidenceKind.Tracking);
            RunRecordStore.AddRouteEvidence(after, At(58), BgiRouteEvidenceKind.TeleportStart);
            RunRecordStore.AddRouteEvidence(after, At(110.3), BgiRouteEvidenceKind.TeleportArrival);
            await RunRecordStore.FlushAsync();
            await store.SaveLedgerFactsAsync([Receipt(account, 43, 33), Receipt(account, 57, 44), Receipt(account, 112, 55),
                Receipt(account, 113, 66)], [], stableOccurrences: true);
            var result = await DailyMoraLedger.QueryAnalysisAsync(account, day);
            Expect(result.Bins.Single(row => row.RouteId == before) is { RecordCount: 3, TotalMorale: 132 } &&
                result.Bins.Single(row => row.RouteId == after) is { RecordCount: 1, TotalMorale: 66 },
                "无本机战斗或独立付款时，相邻路线结束到实际传送发起和长传送都采用上一条");
        }

        internal async Task CheckLaterTeleportsAsync(bool coop)
        {
            string account = coop ? "cooperative-continuations" : "solo-continuations";
            string run = account + "-run", route = account + "-route";
            AddRun(account, run, 0, 100);
            AddRoute(run, route, route, 0, 100);
            RunRecordStore.AddRouteEvidence(route, At(0), coop ? BgiRouteEvidenceKind.CoopTracking : BgiRouteEvidenceKind.Tracking);
            foreach (int start in new[] { 10, 30, 60 })
            {
                RunRecordStore.AddRouteEvidence(route, At(start), BgiRouteEvidenceKind.TeleportStart);
                RunRecordStore.AddRouteEvidence(route, At(start + 10), BgiRouteEvidenceKind.TeleportArrival);
            }
            await RunRecordStore.FlushAsync();
            await store.SaveLedgerFactsAsync([Receipt(account, 15, 11), Receipt(account, 35, 22), Receipt(account, 65, 33)],
                [], stableOccurrences: true);
            var result = await DailyMoraLedger.QueryAnalysisAsync(account, day);
            Expect(result.Bins.Single(row => row.RouteId == route) is { RecordCount: 2, TotalMorale: 55 } &&
                result.Bins.Single(row => row.RouteId.Length == 0) is { RecordCount: 1, TotalMorale: 11 },
                "单机联机同用可核验的前驱，首次无前驱保留组级，后续传送仍归本路线");
        }

        internal async Task CheckArchivedCoopCompletionAsync(string scenario, double? arrival = null,
            bool competingCombat = false)
        {
            string account = "archived-coop-" + scenario, run = account + "-run", before = account + "-before", after = account + "-after";
            AddRun(account, run, 0, 100);
            AddRoute(run, before, before, 0, 40.797);
            AddRoute(run, after, after, 40.853, 100);
            RunRecordStore.AddRouteEvidence(before, At(0), BgiRouteEvidenceKind.CoopTracking);
            RunRecordStore.AddRouteEvidence(before, At(5), BgiRouteEvidenceKind.TeleportArrival);
            RunRecordStore.AddRouteEvidence(before, At(40.797), BgiRouteEvidenceKind.RouteCompleted);
            RunRecordStore.AddRouteEvidence(after, At(40.853), BgiRouteEvidenceKind.CoopTracking);
            if (arrival is double at) RunRecordStore.AddRouteEvidence(after, At(at), BgiRouteEvidenceKind.TeleportArrival);
            if (competingCombat) RunRecordStore.AddRouteEvidence(after, At(40.954), BgiRouteEvidenceKind.CombatStart);
            await RunRecordStore.FlushAsync();
            await store.SaveLedgerFactsAsync([Receipt(account, 40, 34), Receipt(account, 41, 39)], [], stableOccurrences: true);
            var result = await DailyMoraLedger.QueryAnalysisAsync(account, day);
            var assignment = await ReadDiagnosticAsync(account, At(40));
            if (competingCombat)
                Expect(assignment is { RouteName.Length: 0 }, "同秒已观察到下一条开战时保留组级");
            else
                Expect(assignment is { Mark: "legacy_completion_second" } && assignment.RouteName == before &&
                    result.Bins.Single(row => row.RouteId == before) is { RecordCount: 1, TotalMorale: 34 },
                    "联机旧档缺少可信的起始传送时，只回贴可核对的完结整秒并标明证据");
            Expect(result.Bins.Single(row => row.RouteId == after) is { RecordCount: 1, TotalMorale: 39 },
                "缺少起始传送证据时，完结秒的证据不会覆盖下一秒");
        }

        internal async Task CheckScriptTeleportAsync(bool combatBeforeArrival)
        {
            string account = combatBeforeArrival ? "battle-script-transfer" : "following-script-transfer";
            string run = account + "-run", route = account + "-route";
            AddRun(account, run, 0, 100);
            AddRoute(run, route, route, 0, 40.519);
            RunRecordStore.AddRouteEvidence(route, At(0), BgiRouteEvidenceKind.Tracking);
            RunRecordStore.AddRouteEvidence(route, At(40.519), BgiRouteEvidenceKind.RouteCompleted);
            RunRecordStore.AddRoute(new() { RunId = run, RouteId = account + "-script", Name = "独立任务",
                Kind = "script", State = "Finished", StartAtMs = At(41.597), EndAtMs = At(64.217), SrcFile = _file });
            if (combatBeforeArrival) AddRaw(account, 44, "开始战斗");
            AddRaw(account, 48.260, "传送完成，返回主界面");
            await RunRecordStore.FlushAsync();
            await store.SaveLedgerFactsAsync([Receipt(account, 41, 48), Receipt(account, 41, 42),
                Receipt(account, 50, 53), Receipt(account, 51, 29)], [], stableOccurrences: true);
            var result = await DailyMoraLedger.QueryAnalysisAsync(account, day);
            if (combatBeforeArrival)
                Expect(result.Bins.Single() is { RouteId.Length: 0, RecordCount: 4, TotalMorale: 172 },
                    "独立脚本先开战时保留组级来源，不继承前路线");
            else
                Expect(result.Bins.Single(row => row.RouteId == route) is { RecordCount: 3, TotalMorale: 143 } &&
                    result.Bins.Single(row => row.RouteId.Length == 0) is { RecordCount: 1, TotalMorale: 29 },
                    $"下一项独立脚本先传送时，落地前和落地后两秒归前路线，第三秒回到配置组 " +
                    $"({string.Join(", ", result.Bins.Select(row => $"{row.RouteId}/{row.RecordCount}/{row.TotalMorale}"))})");
            var group = await ReadDiagnosticAsync(account, At(51));
            Expect(group is { GroupName: "历史路线验证", RouteName: "", Confidence: "high", Mark: "group_only" },
                "独立脚本的逐笔诊断复用配置组归属，无需执行记录项目或具体路线");
        }

        internal async Task CheckRouteLoopAsync(string scenario, bool progressing)
        {
            string account = "loop-" + scenario, run = account + "-run", id = account + "-route";
            const string name = "loop-fixture.json";
            AddRun(account, run, 0, 90);
            AddRoute(run, id, name, 10, 80);
            AddRaw(account, 10, "进入路线循环，count=1，route=\"loop-fixture.json\"");
            if (progressing) AddRaw(account, 15, "传送完成，返回主界面");
            AddRaw(account, 80, "→ 脚本执行结束: \"loop-fixture.json\"");
            await RunRecordStore.FlushAsync();
            await store.SaveLedgerFactsAsync([Receipt(account, 32, 50)], [], stableOccurrences: true);
            var result = await ReadDiagnosticAsync(account, At(32));
            if (progressing)
                Expect(result is { RouteName: name, Confidence: "medium", Mark: "legacy_route_tracking" },
                    "精确路线循环、明确进展及闭合路线可代替缺失追踪，保留证据标记");
            else
                Expect(result?.RouteName != name, "只有循环开始和结束时不冒充已核验路线进展");
        }

        private long At(double seconds) => _start.AddSeconds(seconds).ToUnixTimeMilliseconds();

        private void AddRun(string account, string run, double start, double end)
            => RunRecordStore.AddRun(new() { Account = account, RunId = run, GroupName = "历史路线验证",
                State = "Finished", StartAtMs = At(start), EndAtMs = At(end), SrcFileStart = _file });

        private void AddRoute(string run, string id, string name, double start, double end, string state = "Finished")
            => RunRecordStore.AddRoute(new() { RunId = run, RouteId = id, Name = name, Kind = "route",
                State = state, StartAtMs = At(start), EndAtMs = At(end), SrcFile = _file });

        private void AddRaw(string account, double seconds, string text)
            => RunRecordStore.AddRawEvents([new() { RawId = $"{account}:{seconds}", Account = account, SrcFile = _file,
                SourceDay = _dayText, TsMs = At(seconds), LineOffset = (int)(seconds * 1000), RawText = text }]);

        private MiyousheLedgerEntry Receipt(string account, int seconds, int amount)
        {
            string time = _start.AddSeconds(seconds).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
            return new(account, Uid, "cn_gf01", _dayText[..7], 2, 37, "击杀怪物奖励", amount,
                amount, 1, time, At(seconds), JsonSerializer.Serialize(new { time, amount }), "fixture", At(100));
        }

        private async Task<DailyMoraLedger.KillAssignment> ReadDiagnosticAsync(string account, long time)
        {
            long id = await store.RunAsync(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT id FROM my_ledger_entry WHERE account=$a AND ts_ms=$time";
                cmd.Parameters.AddWithValue("$a", account);
                cmd.Parameters.AddWithValue("$time", time);
                return cmd.ExecuteScalar() is long row ? row : 0;
            }, 0L);
            return (await DailyMoraLedger.QueryDiagnosticKillsAsync(account, default)).GetValueOrDefault(id);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
