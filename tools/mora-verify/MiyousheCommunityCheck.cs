using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static partial class MiyousheHttpCheck
{
    private const string FixtureUid = "123456789";
    private const string MissionUrl = "/apihub/wapi/getUserMissionsState?point_sn=myb";
    private const string PostUrl = "/post/api/getForumPostList?";
    private const string Upvote = "/post/api/post/upvote";
    private const string ForumSign = "/apihub/app/api/signIn";

    private sealed class FixtureHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Reply(object data, int retcode = 0) => new(HttpStatusCode.OK)
        { Content = JsonContent.Create(new { retcode, data, message = "never-display-this" }) };
    private static HttpResponseMessage Missions(int id, int count, bool done = false)
        => Reply(new { states = new[] { new { mission_id = id, happened_times = count, is_get_award = done } } });
    private static HttpResponseMessage Posts() => Reply(new { list = new[] { "11", "11", "12", "bad&id=4", "13", "14", "15", "16" }
        .Select(id => new { post = new { post_id = id }, self_operation = new { attitude = id == "11" ? 1 : 0 } }).ToArray() });

    private static async Task CheckConfirmationAsync(HttpClient http)
    {
        const string path = "/api/miyoushe/sign/settings", run = "/api/miyoushe/sign/run";
        var query = path + "?user=" + AccountName + "&region=cn";
        var before = await GetAsync(http, query);
        Require(before["forumId"]!.GetValue<string>() == "2" && before["manualSignConfirmationRequired"]!.GetValue<bool>(),
            "国服缺省讨论区和手动确认能力");
        await PostAsync(http, path, new { account = AccountName, region = "os", forumId = "2" }, 400);
        await PostAsync(http, path, new { account = AccountName, region = "cn", signTime = "25:00", forumId = "6" }, 400);
        await PostAsync(http, path, new { account = AccountName, region = "cn", signTime = "09:00", forumId = "0" }, 400);
        Require((await GetAsync(http, query)).ToJsonString() == before.ToJsonString(), "无效的部分变更必须原子拒绝");
        string[] signProjects = ["like@cn"];
        var selected = await PostAsync(http, path, new { account = AccountName, region = "cn", signProjects,
            forumId = "6", globalSignEnabled = true, accountSignEnabled = true, signTime = "08:17" });
        Require(selected["time"]!.GetValue<string>() == "08:17" && selected["forumId"]!.GetValue<string>() == "6" &&
            selected["forums"]!.AsArray().Any(x => x!["id"]!.GetValue<string>() == "6"), "单独保存讨论区与时间");
        string loginRevision = selected["loginRevision"]!.GetValue<string>();
        Require(selected["communityAuthorized"]!.GetValue<bool>() && before["communityAuthorized"]!.GetValue<bool>() &&
            loginRevision.Length > 0 && loginRevision == before["loginRevision"]!.GetValue<string>(),
            "单独保存设置不能改变登录版本");
        await PostAsync(http, run, new { account = AccountName, region = "cn", signProjects, forumId = "6", loginRevision }, 409);
        await PostAsync(http, run, new { account = AccountName, region = "cn", signProjects, forumId = "6", confirmLike = true }, 409);
        await PostAsync(http, run, new { account = AccountName, region = "cn", signProjects, forumId = "2", loginRevision, confirmLike = true }, 409);
        await PostAsync(http, run, new { account = AccountName, region = "cn", signProjects = new[] { "share@cn" }, forumId = "6", loginRevision, confirmLike = true }, 409);
        await PostAsync(http, run, new Dictionary<string, object> { ["account"] = AccountName, ["region"] = "cn",
            ["confirmLike"] = false, ["ConfirmLike"] = true, ["loginRevision"] = loginRevision, ["signProjects"] = signProjects, ["forumId"] = "6" }, 400);
        var automatic = await MiyousheBatchService.RunAsync(AccountName, true, default, "cn");
        Require(!automatic.Any(row => row.TaskId == "like@cn"), "自动签到不得执行社区任务");
        var confirmed = new { account = AccountName, region = "cn", signProjects, forumId = "6", loginRevision, confirmLike = true };
        var result = await PostAsync(http, run, confirmed);
        Require(result["items"]!.AsArray().Any(x => x!["TaskId"]!.GetValue<string>() == "like@cn"
            && x["State"]!.GetValue<string>() == "unverified"), "确认的项目仍以任务进度为准");
        var staleLogin = await MiyousheSignPreferences.AccessAsync(AccountName, "cn", null, default);
        var stored = (await MiyousheCredentialStore.LoadAsync(AccountName))!;
        await MiyousheCredentialStore.SaveAsync(AccountName, stored);
        await PostAsync(http, run, confirmed, 409);
        var outdated = MiyousheBatchService.QueueManual(AccountName, "cn", default, staleLogin);
        Require((await outdated!.Completion).Single().State == "cancelled", "重新登录后不能继续执行旧的点赞确认");
        var stale = await MiyousheSignPreferences.AccessAsync(AccountName, "cn", null, default);
        await PostAsync(http, path, new { account = AccountName, region = "cn", forumId = "2" });
        var pending = MiyousheBatchService.QueueManual(AccountName, "cn", default, stale);
        Require((await pending!.Completion).Single().State == "cancelled", "过期快照不能使用新讨论区执行");
    }

    private static async Task CheckCommunityAsync()
    {
        var credential = (await MiyousheCredentialStore.LoadAsync(AccountName))!;
        var requests = new List<string>();
        var sleeps = new List<int>();
        int lookups = 0;
        string state = "pending";
        int mission = 60, count = 3;
        using var http = new HttpClient(new FixtureHandler((request, body) =>
        {
            string path = request.RequestUri!.PathAndQuery;
            requests.Add(path);
            if (path == MissionUrl)
            {
                lookups++;
                if (state == "retry" && lookups == 1) return new(HttpStatusCode.ServiceUnavailable);
                if (state == "bad") return Reply(new { states = new[] { new { mission_id = 60, happened_times = -1, is_get_award = false } } });
                if (state == "duplicate") return Reply(new { states = new[] { 1, 2 }.Select(x => new { mission_id = 60, happened_times = x, is_get_award = false }) });
                if (state == "risk") return Reply(new { gt_result = new { is_risk = true } });
                if (state == "limit") return new(HttpStatusCode.TooManyRequests);
                if (state == "expired") return Reply(null, -100);
                if (state == "unknown") return Missions(88, 1);
                return Missions(mission, count, state == "done" || (lookups > 1 && state is "pending" or "lost") ||
                    (state == "retry" && lookups > 2));
            }
            if (path.StartsWith(PostUrl, StringComparison.Ordinal))
                return path.Contains("forum_id=26") ? Posts() : Reply(null, 12345);
            string cookie = request.Headers.GetValues("Cookie").Single();
            if (!cookie.Contains("stuid=" + FixtureUid) || !cookie.Contains("stoken=v2_offline")
                || cookie.Contains("cookie_token") || !request.Headers.Contains("DS")) return Reply(null, 12346);
            if (path == Upvote || path == ForumSign)
            {
                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                if (request.Method != HttpMethod.Post || root.GetProperty("gids").GetString() != "2") return Reply(null, 12347);
                if (path == Upvote)
                {
                    string id = root.GetProperty("post_id").GetString()!;
                    if (root.GetProperty("is_cancel").GetBoolean() || id == "11") return Reply(null, 12348);
                    requests[^1] += "#" + id;
                }
                if (state == "already") return Reply(null, 1008);
                if (state == "verify") return Reply(null, 1034);
                if (state == "lost") throw new HttpRequestException("never-display-this");
                return Reply(new { });
            }
            if (request.Method == HttpMethod.Get && (path == "/post/api/getPostFull?post_id=11" ||
                path == "/apihub/api/getShareConf?entity_id=11&entity_type=1")) return Reply(new { });
            return Reply(null, 12349);
        }));
        var client = new MiyousheTaskClient(http, "cn", _ => Task.FromResult(state != "changed" || sleeps.Count == 0));
        async Task<MiyousheTaskExecution> Run(string task, int id, int progress, string scenario, string expected,
            MiyousheCredential c = null, string forum = "2")
        {
            requests.Clear(); sleeps.Clear(); lookups = 0;
            mission = id; count = progress; state = scenario;
            var outcome = await client.CommunityAsync(Guid.NewGuid().ToString("N"), AccountName, c ?? credential,
                MiyousheCatalog.Community[task + "@cn"], [forum], 2, 5, n => { sleeps.Add(n); return Task.CompletedTask; }, default);
            Require(outcome.State == expected && !outcome.Detail.Contains("never-display-this"),
                $"{task} {scenario}: {outcome.State}/{outcome.Retcode}, expected {expected}");
            return outcome;
        }
        var like = await Run("like", 60, 3, "pending", "success");
        Require(like.Attempts == 2 && requests.Contains(Upvote + "#12") && requests.Contains(Upvote + "#13")
            && sleeps.SequenceEqual([0]) && lookups == 2, "只补两次点赞，过滤重复、非法和已赞帖子");
        await Run("like", 60, 3, "changed", "cancelled");
        Require(requests.Count(p => p.StartsWith(Upvote)) == 1 && sleeps.SequenceEqual([0]),
            "等待期间登录或选择改变，后续点赞不得发出");
        await Run("read", 59, 2, "pending", "success");
        await Run("share", 61, 0, "pending", "success");
        await Run("share", 61, 0, "unconfirmed", "unverified");
        await Run("forum", 58, 0, "already", "already");
        await Run("forum", 58, 0, "pending", "success");
        await Run("forum", 58, 0, "verify", "risk");
        await Run("like", 60, 0, "lost", "success");
        Require(requests.Count(p => p.StartsWith(Upvote)) == 1 && lookups == 2, "写入结果不明时只核对进度");
        await Run("read", 59, 2, "retry", "success");
        Require(sleeps.SequenceEqual([5]), "查询可退避重试");
        foreach (var (scenario, expected) in new[] { ("limit", "risk"), ("risk", "risk"), ("expired", "needs_login"),
            ("unknown", "unverified"), ("duplicate", "failed"), ("bad", "unverified"), ("done", "already") })
        {
            await Run("like", 60, 0, scenario, expected);
            Require(requests.Count == 1, "任务不可执行时禁止请求帖子与操作");
        }
        await Run("like", 60, 5, "pending", "unverified");
        Require(requests.Count == 1, "奖励延迟不重复点赞");
        var other = (await MiyousheCredentialStore.LoadAsync(AccountName))!;
        other.StUid = "9";
        await Run("like", 60, 0, "mismatch", "needs_login", other);
        Require(requests.Count == 1, "禁止跨账号社区操作");
        other.StUid = FixtureUid; other.SToken = "";
        await Run("forum", 58, 0, "no-session", "needs_login", other);
        await Run("like", 60, 0, "bad-forum", "skipped", forum: "bad");
        Require(requests.Count == 0, "无效讨论区禁止联网");
        other.Region = "os";
        await Run("like", 60, 0, "os", "skipped", other);
        Require(requests.Count == 0, "国际服不调用酒馆");
        Console.WriteLine("PASS: 酒馆四项，进度、补量、授权、去重、风险、超时、确认和区服隔离");
    }

    private static async Task CheckCommunityQrAsync()
    {
        string uid = "99";
        int phase = 0;
        using var http = new HttpClient(new FixtureHandler((request, body) =>
        {
            Require(request.RequestUri!.Host == "passport-api.mihoyo.com" && !request.Headers.Contains("Cookie") &&
                request.Headers.Contains("DS"), "扫码请求不应附带游戏登录");
            if (request.RequestUri.AbsolutePath.EndsWith("/createQRLogin"))
                return Reply(new { url = "https://example.invalid/offline", ticket = "fixture-ticket" });
            Require(JsonNodeTicket(body) == "fixture-ticket", "查询本次扫码票据");
            if (phase++ == 0) return Reply(new { status = "Scanned" });
            return Reply(new { status = "Confirmed", user_info = new { aid = uid, mid = "test-mid" },
                tokens = new[] { new { token_type = 4, token = "ignore" }, new { token_type = 1, token = "v2_renewed" } } });
        }));
        static string JsonNodeTicket(string body) => System.Text.Json.Nodes.JsonNode.Parse(body)!["ticket"]!.GetValue<string>()!;
        var client = new MiyousheClient("fixture-salt", http);
        var qr = await client.CreateCommunityQrAsync(AccountName, default);
        Require(qr.Png.Length > 0 && await client.PollCommunityQrAsync(qr, default) == "Scanned", "扫码待确认不保存");
        async Task Reject(MiyousheClient.CommunityQr session)
        {
            try { await client.PollCommunityQrAsync(session, default); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("错误的授权会话未被拒绝");
        }
        await Reject(qr);
        Require((await MiyousheCredentialStore.LoadAsync(AccountName))!.SToken == "v2_offline", "错误账号不覆盖");
        uid = FixtureUid;
        qr = await client.CreateCommunityQrAsync(AccountName, default);
        Require(await client.PollCommunityQrAsync(qr, default) == "Confirmed", "同账号绑定授权");
        var saved = (await MiyousheCredentialStore.LoadAsync(AccountName))!;
        Require(saved.SToken == "v2_renewed" && saved.CookieToken == "offline-fixture" && saved.HasCommunitySession, "保留原游戏登录");
        await Reject(qr);
        var stale = await client.CreateCommunityQrAsync(AccountName, default);
        MiyousheCredentialStore.Delete(AccountName);
        await Reject(stale);
        Require(await MiyousheCredentialStore.LoadAsync(AccountName) == null, "退出后不能由旧扫码恢复");
        Console.WriteLine("PASS: 酒馆授权的账号一致性、删除、重放与游戏登录隔离");
    }
}
