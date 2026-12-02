using System.Globalization;
using System.Text.Json;
using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static class MoraDiagnosticCheck
{
    private const string Account = "mora-diagnostic-fixture";
    private const string Uid = "diagnostic-role";
    private const string Group = "运行记录配置组";
    private const string Project = "诊断项目记录";

    internal static async Task<int> RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("soullink-mora-diagnostic-").FullName;
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root);
        Expect(AppIdentity.DataDir == root, "诊断测试使用独立数据目录");
        var originalStore = MiyousheStore.Shared;
        var store = new MiyousheStore(() => Path.Combine(root, "miyoushe.db"));
        MiyousheStore.Shared = store;
        string log = Directory.CreateDirectory(Path.Combine(root, "log")).FullName;
        var account = new SoulLink.Models.Account { Id = Account, UserName = Account };
        App.Config.Accounts.Add(account);
        App.Config.Settings.BgiPaths[Account] = Path.Combine(root, "BetterGI.exe");
        App.Config.Settings.BgiPinnedUsers.Add(Account);
        DateTime local = DateTime.Today.AddDays(-2).AddHours(12);
        var noon = new DateTimeOffset(local);
        string day = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string file = local.ToString("'better-genshin-impact'yyyyMMdd'.log'", CultureInfo.InvariantCulture);
        long At(double seconds) => noon.AddSeconds(seconds).ToUnixTimeMilliseconds();
        try
        {
            string projects = Directory.CreateDirectory(Path.Combine(log, "ExecutionRecords")).FullName;
            File.WriteAllText(Path.Combine(projects, day.Replace("-", "") + ".json"), JsonSerializer.Serialize(new
            {
                execution_records = new[] { new { group_name = "项目记录配置组", project_name = Project,
                    start_time = noon.AddMinutes(-2).ToString("O"), end_time = noon.AddMinutes(6).ToString("O"), is_successful = true } }
            }));
            File.WriteAllText(Path.Combine(log, file), """
                [12:03:43.000] [DBG] 进入路线循环，count=1，route="无结构记录的路线.json"
                [12:05:01.000] [INF] → 脚本执行结束: "无结构记录的路线.json"
                """);

            const string run = "diagnostic-run";
            RunRecordStore.AddRun(new() { Account = Account, RunId = run, GroupName = Group, State = "Finished",
                StartAtMs = At(-60), EndAtMs = At(180), SrcFileStart = file });
            void Route(string name, double start, double stop) => RunRecordStore.AddRoute(new() { RunId = run,
                RouteId = name, Name = name, Kind = "route", State = "Finished", SrcFile = file,
                StartAtMs = At(start), EndAtMs = At(stop) });
            Route("上一条路线", -60, 0);
            Route("下一条路线", 0, 60);
            Route("同分钟左", 60, 85.5);
            Route("同分钟右", 85.5, 120);
            void Evidence(string route, double second, BgiRouteEvidenceKind kind)
                => RunRecordStore.AddRouteEvidence(route, At(second), kind);
            Evidence("上一条路线", -60, BgiRouteEvidenceKind.Tracking);
            Evidence("上一条路线", -50, BgiRouteEvidenceKind.CombatStart);
            Evidence("上一条路线", -1, BgiRouteEvidenceKind.CombatEnd);
            Evidence("下一条路线", 0, BgiRouteEvidenceKind.Tracking);
            Evidence("下一条路线", 1, BgiRouteEvidenceKind.TeleportStart);
            Evidence("下一条路线", 4.003, BgiRouteEvidenceKind.TeleportArrival);
            Evidence("下一条路线", 12, BgiRouteEvidenceKind.CombatIntent);
            Evidence("同分钟左", 60, BgiRouteEvidenceKind.Tracking);
            Evidence("同分钟左", 61, BgiRouteEvidenceKind.CombatIntent);
            Evidence("同分钟右", 85.5, BgiRouteEvidenceKind.Tracking);
            Evidence("同分钟右", 86, BgiRouteEvidenceKind.CombatIntent);
            await RunRecordStore.FlushAsync();

            MiyousheLedgerEntry Receipt(int seconds, int amount, bool precise, string action = "击杀怪物奖励")
            {
                var at = noon.AddSeconds(seconds);
                string time = at.ToString(precise ? "yyyy-MM-dd'T'HH:mm:sszzz" : "yyyy-MM-dd'T'HH:mmzzz", CultureInfo.InvariantCulture);
                return new(Account, Uid, "cn_fixture", day[..7], 2, 37, action, amount, amount, 1, time, At(seconds),
                    JsonSerializer.Serialize(new { time, amount, action }), "fixture", At(400));
            }
            await store.SaveLedgerFactsAsync([
                Receipt(6, 200, precise: true), Receipt(7, 50, precise: true), Receipt(60, 39, precise: false),
                Receipt(150, 46, precise: true), Receipt(240, 45, precise: true),
                Receipt(30, 600, precise: true, action: "宝箱奖励")
            ], [], stableOccurrences: true);

            var result = await MoraClassifier.ClassifyAsync(Account);
            var rows = await MoraClassifier.QueryRowsAsync(Account, 30, MoraClassifier.RuleVersion);
            Expect(result.Ok && rows.Count == 6 && result.RouteHits == 2 && result.ProjectHits == 3,
                $"人工诊断分类和归属计数一致 ({result}, {string.Join(" | ", rows.Select(row => $"{row.Morale}/{row.Attribution}/{row.RouteName}/{row.Mark}"))})");
            var delayed = rows.Single(row => row.Morale == 200);
            Expect(delayed.RouteName == "上一条路线" && delayed.GroupName == Group && delayed.ProjectName == Project &&
                delayed.Confidence == "high", "落地后三秒窗口内的延迟入账与日账本归到上一条");
            var afterTransfer = rows.Single(row => row.Morale == 50);
            Expect(afterTransfer.RouteName == "下一条路线" && afterTransfer.GroupName == Group &&
                afterTransfer.Confidence == "medium", "落地后三秒的显示整秒按下一条已确认的战斗路线归属");
            var ambiguous = rows.Single(row => row.Morale == 39);
            Expect(ambiguous.RouteName == "" && ambiguous.Attribution == MoraClassifier.AttrProject &&
                ambiguous.Mark == "combat_source_ambiguous", "分钟内两条战斗路线竞争，保留项目归属和诊断标记");
            var groupOnly = rows.Single(row => row.Morale == 46);
            Expect(groupOnly.GroupName == Group && groupOnly.ProjectName == "" && groupOnly.RouteName == "" &&
                groupOnly.Attribution == MoraClassifier.AttrProject && groupOnly.Confidence == "high" && groupOnly.Mark == "group_only",
                "数据中心配置组全覆盖到账秒时保留组级击杀归属");
            var uncollected = rows.Single(row => row.Morale == 45);
            Expect(uncollected.RouteName == "" && uncollected.ProjectName == Project && uncollected.Mark == "",
                "磁盘存在未进入数据中心的原始路线时仍然只保留项目归属");
            var chest = rows.Single(row => row.Morale == 600);
            Expect(chest.Category == MoraClassifier.CatNonKill && chest.RouteName == "", "非击杀收入继续单独分类");
            Console.WriteLine("PASS 手动摩拉诊断消费数据中心逐笔路线归属，并保留项目回退");
            return 0;
        }
        finally
        {
            await RunRecordStore.ShutdownAsync();
            store.CloseForTest();
            MiyousheStore.Shared = originalStore;
            App.Config.Settings.BgiPaths.Remove(Account);
            App.Config.Settings.BgiPinnedUsers.Remove(Account);
            App.Config.Accounts.Remove(account);
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
