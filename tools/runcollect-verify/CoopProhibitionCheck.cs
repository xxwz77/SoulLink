using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SoulLink.Services;

internal static class CoopProhibitionCheck
{
    private const string Group = "联机狗粮";
    private const string HostUid = "123456789";
    private const string Message = "角色当前处于禁止联机状态，禁止上线";
    private const string Start = """
        [08:00:00.000] [INF]
        配置组 "联机狗粮" 加载完成，共1个脚本，开始执行
        [08:00:01.000] [INF]
        → 开始执行JS脚本: "AAA狗粮联机团购"
        """;
    private const string Header = "[08:00:02.000] [ERR] BetterGenshinImpact.Core.Script.Dependence.Log";
    private const string Tail = """
        [08:00:02.001] [ERR] BetterGenshinImpact.Service.ScriptService
        执行脚本时发生异常: "Error: 角色当前处于禁止联机状态，禁止上线"
        [08:00:02.002] [WRN]
        配置组 "联机狗粮" 未成功完成，结果: Failed
        """;

    internal static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("sl-coop-prohibition-");
        var day = DateTime.Today;
        string file = Path.Combine(folder.FullName, $"better-genshin-impact{day:yyyyMMdd}.log");
        string database = Path.Combine(folder.FullName, "run.db");
        var groupStart = new DateTimeOffset(day.AddHours(8));
        var notifications = new ConcurrentDictionary<string, int>();
        void OnProhibition(string account) => notifications.AddOrUpdate(account, 1, (_, count) => count + 1);
        Task<BgiCoopSeatEvidence> Read(string account, DateTimeOffset? dispatch = null) =>
            RunRecordStore.ReadNativeCoopSeatAsync(account, Group, HostUid, dispatch ?? groupStart.AddSeconds(-2),
                groupStart.AddMinutes(5), default);

        var diagnosticErrors = new ConcurrentQueue<Exception>();
        void Diagnose(string tag, Exception? error)
        {
            if (error != null) diagnosticErrors.Enqueue(new InvalidOperationException(tag, error));
        }
        await RunRecordStore.UseIsolatedForTest(database, Diagnose);
        RunRecordCollector.ResetForTest();
        var updates = new ConcurrentQueue<(string Account, long Time)>();
        void OnHostUpdate(string account, long time) => updates.Enqueue((account, time));
        RunRecordStore.LiveCoopHostSeatChanged += OnHostUpdate;
        RunRecordStore.LiveCoopProhibitionRecorded += OnProhibition;
        try
        {
            var host = new Source("host", file, "host-file");
            await host.FeedAsync(Start + "\n" + Header);
            Require(!notifications.ContainsKey("host") && !(await Read("host")).Prohibition.HasValue,
                "an ERR header alone provides no evidence");
            long messageOffset = host.Offset;
            var (batch, checkpoint) = host.Capture(Message);
            Require(!notifications.ContainsKey("host"), "capture emits no wake before commit");
            Require(await host.CommitAsync(batch, checkpoint), "commit the first complete prohibition message");
            var first = await Read("host");
            Require(first.Prohibition is { Sequence: > 0 and <= 9_007_199_254_740_991, RawText: Message } &&
                first.HostFailure == BgiCoopHostFailure.None && first.GroupStartedAtMs == groupStart.ToUnixTimeMilliseconds() &&
                notifications.GetValueOrDefault("host") == 1,
                "the first message wakes observers before any host identity, script exception or group failure");
            var runId = RunRecordStore.MakeRunId("host", Group, groupStart.ToUnixTimeMilliseconds());
            var initialErrors = await RunRecordStore.QueryErrorsAsync(runId);
            Require(initialErrors.Count == 1 && initialErrors[0].Kind == BgiLogParser.CoopProhibitionErrorKind &&
                initialErrors[0].Detail.Contains(Message, StringComparison.Ordinal), "live statistics classify and preserve the first error");

            await host.FeedAsync(Tail);
            var closed = await Read("host");
            var finalErrors = await RunRecordStore.QueryErrorsAsync(runId);
            var group = (await RunRecordStore.QueryGroupsAsync("host")).Single();
            Require(closed.Prohibition == first.Prohibition && closed.HostFailure == BgiCoopHostFailure.None &&
                finalErrors.Count == 1 && group.Failures == 1, "subsequent script/failed-group messages do not count the same error twice");
            var retry = new Source("host", file, "host-file", messageOffset);
            _ = new BgiLogBatch(Header + "\n", file, stream: retry.Stream).Lines;
            await retry.FeedAsync(Message);
            Require(notifications.GetValueOrDefault("host") == 1 && (await Read("host")).Prohibition == first.Prohibition,
                "replaying the same physical bytes neither wakes nor changes the evidence sequence");
            Require(!(await Read("host", groupStart.AddSeconds(1))).Prohibition.HasValue,
                "a dispatch after the previous group start cannot claim its prohibition");

            var guest = new Source("guest", file, "guest-file");
            await guest.FeedAsync(Start + "\n[08:00:02.000] [ERR] " + Message);
            Require((await Read("guest")).Prohibition is { Sequence: > 0 } guestEvidence &&
                guestEvidence.Sequence != first.Prohibition!.Value.Sequence && notifications.GetValueOrDefault("guest") == 1,
                "a guest can be identified before joining using an inline timestamped error");

            var mismatches = new[]
            {
                ("another-group", Start.Replace(Group, "另一配置组"), Header + "\n" + Message),
                ("another-script", Start.Replace("AAA狗粮联机团购", "其他脚本"), Header + "\n" + Message),
                ("before-script", Start[..Start.IndexOf("[08:00:01", StringComparison.Ordinal)], Header + "\n" + Message),
                ("stopped", Start, "[08:00:01.500] [INF] 已停止当前任务\n" + Header + "\n" + Message),
                ("info", Start, Header.Replace("ERR", "INF") + "\n" + Message),
                ("bare-text", Start, Message),
                ("wrong-text", Start, Header + "\n提示：" + Message),
                ("wrapper-only", Start, Tail),
            };
            foreach (var (account, start, suffix) in mismatches)
            {
                await new Source(account, file, account).FeedAsync(start + "\n" + suffix);
                Require(!(await Read(account)).Prohibition.HasValue, "reject " + account);
            }
            var current = new Source("same-basename", file, "file-generation-1");
            await current.FeedAsync(Start);
            await new Source("same-basename", file, "file-generation-2").FeedAsync(Header + "\n" + Message);
            Require(!(await Read("same-basename")).Prohibition.HasValue, "same basename with a different physical generation cannot be joined");

            await new Source("normal-failure", file, "normal-file").FeedAsync(Start + "\n" + """
                [08:00:01.500] [INF] 是1p，检测当前总人数
                [08:00:02.000] [ERR] 执行脚本时发生异常: "普通脚本错误"
                """);
            Require((await Read("normal-failure")) is { Prohibition: null, HostFailure: BgiCoopHostFailure.Script },
                "an ordinary host error keeps its existing classification");

            using (RunRecordCollector.EnterBackfillMode())
                await new Source("history", file, "history-file").FeedAsync(Start + "\n" + Header + "\n" + Message);
            Require(!notifications.ContainsKey("history") && (await Read("history")).Prohibition.HasValue,
                "backfill preserves evidence for history without waking live observers");
            await RunRecordStore.UseIsolatedForTest(database, Diagnose);
            Require((await Read("host")).Prohibition == first.Prohibition, "evidence survives reopening the database");
            await CheckMidnightAsync(folder.FullName, updates);
            Require(diagnosticErrors.IsEmpty, "the isolated database reported no errors");
        }
        finally
        {
            RunRecordStore.LiveCoopHostSeatChanged -= OnHostUpdate;
            RunRecordStore.LiveCoopProhibitionRecorded -= OnProhibition;
            await RunRecordStore.ShutdownAsync();
            folder.Delete(recursive: true);
        }
    }

    private static async Task CheckMidnightAsync(string folder, ConcurrentQueue<(string Account, long Time)> updates)
    {
        updates.Clear();
        var midnight = new DateTimeOffset(DateTime.Today);
        var dispatch = midnight.AddMinutes(-4);
        string FileAt(int day) => Path.Combine(folder, $"better-genshin-impact{midnight.AddDays(day):yyyyMMdd}.log");
        const string scope = "[Primary:S5:P42:T10001]";
        static string Entry(string time, string message, string stamp = scope) =>
            $"[{time}.000] [INF] {stamp} BetterGenshinImpact.Core.Script.Dependence.Log\n{message}\n";
        string start = Entry("23:57:00", "配置组 \"联机狗粮\" 加载完成，共1个脚本，开始执行") +
            Entry("23:57:01", "→ 开始执行JS脚本: \"AAA狗粮联机团购\"");
        string host = start + Entry("23:57:02", "是1p，检测当前总人数") +
            Entry("23:57:03", "当前联机世界玩家总数（含自己）：4") +
            Entry("23:57:04", "玩家 4P 已就绪") + Entry("23:57:05", "玩家 2P 已就绪") +
            Entry("23:57:06", "玩家 3P 已就绪") + Entry("23:57:07", "所有队友已就绪");
        string kick = Entry("00:01:33", "执行2P路线后，踢出对应占位号");
        string proof = Entry("00:01:45", "当前处于联机状态，且当前账号是房主，联机人数3人");
        Task<BgiCoopSeatEvidence> Read(string user) => RunRecordStore.ReadNativeCoopSeatAsync(
            user, Group, HostUid, dispatch, midnight.AddMinutes(10), default);
        async Task<Source> Roll(string user, string before)
        {
            await new Source(user, FileAt(-1), "first").FeedAsync(before);
            RunRecordCollector.OnFileChanged(user, FileAt(0));
            return new Source(user, FileAt(0), "second");
        }

        var next = await Roll("midnight", host);
        await next.FeedAsync(Entry("00:01:19", "→ 脚本执行结束: \"assets\\route.json\", 耗时: 0分0秒", "") + kick);
        Require(await Read("midnight") is { HostAllPositioned: true, ConfirmedHostKicks: 0 },
            "daily rotation preserves readiness but the kick request alone releases nobody");
        int headerEnd = proof.IndexOf('\n') + 1;
        await next.FeedAsync(proof[..headerEnd]);
        var (batch, checkpoint) = next.Capture(proof[headerEnd..]);
        Require(updates.IsEmpty, "no wake on request, partial header or uncommitted evidence");
        Require(await next.CommitAsync(batch, checkpoint) && updates.TryDequeue(out var wake) &&
            wake == ("midnight", midnight.AddSeconds(105).ToUnixTimeMilliseconds()), "2P wakes on commit");
        await next.CommitAsync(batch, checkpoint);
        Require(updates.IsEmpty, "duplicate insert does not wake the host twice");
        Require((await Read("midnight")).ConfirmedHostKicks == 4, "2P confirmed by the next player count");
        await next.FeedAsync(Entry("00:01:48", "当前联机世界玩家总数（含自己）：3") +
            Entry("00:01:49", "执行3P路线后，踢出对应占位号") +
            Entry("00:01:57", "当前处于联机状态，且当前账号是房主，联机人数2人"));
        Require(updates.TryDequeue(out var third) && third == ("midnight", midnight.AddSeconds(117).ToUnixTimeMilliseconds()) &&
            updates.IsEmpty, "only one wake per committed batch for 3P");
        Require((await Read("midnight")).ConfirmedHostKicks == 12, "3P confirmed without waiting for 4P");
        await next.FeedAsync(Entry("00:03:45", "当前联机世界玩家总数（含自己）：2") +
            Entry("00:03:46", "执行4P路线后，踢出对应占位号") + Entry("00:03:53", "识别结果为0P"));
        Require(updates.TryDequeue(out var last) && last == ("midnight", midnight.AddSeconds(233).ToUnixTimeMilliseconds()) &&
            updates.IsEmpty, "0P wakes host immediately before script end");
        Require(await Read("midnight") is { HostReturned: false, GroupEnded: false, ConfirmedHostKicks: 28 },
            "0P confirms 4P without completing the host task");
        await next.FeedAsync(Entry("00:04:17", "→ 脚本执行结束: \"AAA狗粮联机团购\", 耗时: 7分16秒") +
            Entry("00:04:18", "配置组 \"联机狗粮\" 执行结束"));
        Require(await Read("midnight") is { HostReturned: true, GroupEnded: true, ConfirmedHostKicks: 28 } result &&
            result.GroupStartedAtMs == midnight.AddMinutes(-3).ToUnixTimeMilliseconds(),
            "the terminal event belongs to the original dispatch after all three kicks");

        Require(updates.TryDequeue(out var finish) && finish == ("midnight", midnight.AddSeconds(258).ToUnixTimeMilliseconds()) &&
            updates.IsEmpty, "group end wakes a final check");
        using (RunRecordCollector.EnterBackfillMode())
            await new Source("historical-count", FileAt(0), "history").FeedAsync(proof);
        Require(updates.IsEmpty, "historical player counts never wake the active dispatch");

        foreach (var (name, after) in new[] {
            ("restarted", (kick + proof).Replace("T10001", "T10002")),
            ("different-session", (kick + proof).Replace("S5", "S6")),
            ("unscoped", (kick + proof).Replace(scope, "")),
            ("superseded", Entry("00:00:01", "配置组 \"其他\" 加载完成，共1个脚本，开始执行") + kick + proof),
            ("mixed", kick + proof.Replace("P42", "P43")) })
        {
            await (await Roll(name, host)).FeedAsync(after);
            Require((await Read(name)).ConfirmedHostKicks == 0, "do not join " + name);
        }
        await new Source("replaced", FileAt(-1), "original").FeedAsync(host);
        await new Source("replaced", FileAt(-1), "replacement").FeedAsync(
            (kick + proof).Replace("00:01:", "23:58:"));
        Require((await Read("replaced")).ConfirmedHostKicks == 0, "same process cannot bridge a same-day replacement");
        var guest = await Roll("overnight-guest", start + Entry("23:58:00", "将要进入序号1，uid为123456789的世界") +
            Entry("23:58:01", "不处于多人世界，开始尝试加入") + Entry("23:58:02", "加入成功，队伍编号 3") +
            Entry("23:58:03", "3P 的全部路线已完成"));
        await guest.FeedAsync(Entry("00:00:06", "已回到单人世界，结束占位"));
        Require(await Read("overnight-guest") is { GuestPosition: 3, GuestReturned: true },
            "guest return after midnight retains the original position");
    }

    private sealed class Source(string account, string path, string identity, long offset = 0)
    {
        internal BgiLogParser.Stream Stream { get; } = new();
        internal long Offset { get; private set; } = offset;

        internal (RunRecordStore.IngestBatch, RunRecordStore.IngestCheckpoint) Capture(string block)
        {
            string text = block.TrimEnd('\n') + "\n";
            int end = 0;
            int[] ends = text.Split('\n')[..^1].Select(line => end += Encoding.UTF8.GetByteCount(line) + 1).ToArray();
            var source = RunRecordCollector.IngestSource.Create(path, identity, Offset, ends);
            Offset += end;
            var batch = RunRecordStore.CaptureIngest(() => RunRecordCollector.Feed(account,
                new BgiLogBatch(text, path, stream: Stream), path, Offset, 1, source), account);
            var state = RunRecordCollector.CaptureIngestState(account, path);
            return (batch, new(identity, "fixture", Offset, Offset, 1, state.RunId, state.Json));
        }

        internal Task<bool> CommitAsync(RunRecordStore.IngestBatch batch, RunRecordStore.IngestCheckpoint checkpoint) =>
            RunRecordStore.CommitIngestAsync(account, path, checkpoint, batch);

        internal async Task FeedAsync(string block)
        {
            var (batch, checkpoint) = Capture(block);
            Require(await CommitAsync(batch, checkpoint), "commit " + account);
        }
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
        Console.WriteLine("PASS " + scenario);
    }
}
