using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal partial class MiyousheTaskClient
{
    // 游戏签到、米游币进度、社区操作各自使用对应的会话与请求格式。
    private const string MissionsPath = "/apihub/wapi/getUserMissionsState?point_sn=myb";
    private const string CommunityVersion = "2.106.2";
    private const string CommunitySalt = "f70f2a3fb531ea0960674df467b5ee4c";
    private const string ForumSalt = "t0qEgfub6cvueAPgR5m9aQWWVciEer7v";
    private readonly record struct Progress(bool Awarded, int Count);

    // 一个 client 只服务一个串行批次。即使复用测试实例，也不跨批次或账号共用帖子和进度。
    private (string Batch, string Account, string Forum, MiyousheCredential Credential) _scope;
    private Dictionary<int, Progress>? _missions;
    private (string Id, bool Liked)[]? _posts;
    private bool _actionSent;

    public virtual async Task<MiyousheTaskExecution> CommunityAsync(string batch, string account, MiyousheCredential credential,
        MiyousheCommunityProfile task, IReadOnlyList<string> forums, int maxRetries, int baseBackoff,
        Func<int, Task> delay, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long start = Environment.TickCount64;
        int attempts = 0;
        MiyousheTaskExecution Result(string state, string message, int code = 0) =>
            new(batch, account, task.Region, task.Id + "@" + task.Region, "", state, code, message,
                attempts, Environment.TickCount64 - start, NowMs());

        if (_region != "cn" || credential.Region != "cn" || task.Region != "cn" ||
            !MiyousheCatalog.Community.TryGetValue(task.Id + "@cn", out var known) || known != task)
            return Result("skipped", "当前区服不支持该酒馆任务");
        string gid = forums.FirstOrDefault() ?? "2";
        if (!MiyousheCatalog.Forums.TryGetValue(gid, out var forum))
            return Result("skipped", "请重新选择有效的讨论区");
        if (_scope != (batch, account, gid, credential))
        {
            _scope = (batch, account, gid, credential);
            _missions = null;
            _posts = null;
            _actionSent = false;
        }
        int mission = task.Id switch { "forum" => 58, "read" => 59, "like" => 60, "share" => 61, _ => -1 };
        string stage = "读取米游币任务";
        try
        {
            _missions ??= await MissionsAsync().ConfigureAwait(false);
            if (!_missions.TryGetValue(mission, out var before))
                return Result("unverified", "米游社未返回此项任务，未执行操作，请在 App 核对");
            if (before.Awarded) return Result("already", "米游社已确认今日完成");
            int remaining = task.Occurrences - Math.Clamp(before.Count, 0, task.Occurrences);
            if (remaining == 0)
                return Result("unverified", "今日次数已达到要求，奖励待确认，未重复操作");
            if (!credential.HasCommunitySession)
                return Result("needs_login", "游戏登录不含完整酒馆权限，请在电脑端使用同一账号进行酒馆扫码授权");

            string[] targets = [""];
            if (task.Id != "forum")
            {
                stage = "读取讨论区帖子";
                _posts ??= await PostsAsync().ConfigureAwait(false);
                targets = _posts.Where(p => task.Id != "like" || !p.Liked).Select(p => p.Id).Take(remaining).ToArray();
                if (targets.Length == 0)
                    return Result("skipped", forum.Name + "讨论区暂时没有可用的新帖子");
            }

            stage = MiyousheSignPreferences.CommunityLabel(task);
            _missions = null;
            foreach (string post in targets)
            {
                if (_actionSent) await delay(0).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (_stillConfirmed != null && !await _stillConfirmed(ct).ConfigureAwait(false))
                    return Result("cancelled", "登录、签到项目或讨论区已变化，剩余操作已取消");
                using var request = CommunityRequest(task, gid, post, credential);
                attempts++;
                _actionSent = true;
                try { await ReadResponseAsync(request, ct).ConfigureAwait(false); }
                catch (MiyousheRequestException ex) when (task.Id == "forum" && ex.Retcode == 1008)
                {
                    return Result("already", forum.Name + "讨论区今日已签到", ex.Retcode);
                }
                // 连接断开后无法排除操作已发生。只查回执，不自动重发点赞、分享或签到。
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is HttpRequestException or OperationCanceledException or InvalidDataException)
                {
                    break;
                }
            }
            stage = "核对米游币进度";
            _missions = await MissionsAsync().ConfigureAwait(false);
            if (_missions.TryGetValue(mission, out var after) && after.Awarded)
                return Result("success", forum.Name + " · 米游社已确认今日完成");
            string progress = _missions.ContainsKey(mission) ? $"当前进度 {after.Count}/{task.Occurrences}。 " : "";
            return Result("unverified", progress + (task.Id == "share"
                ? "分享尚未获确认，请在米游社 App 内完成分享" : "完成状态待确认，请稍后在米游社核对"));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var code = Code(ex);
            string state = StateFor(ex);
            string message = state switch
            {
                "risk" => "请求受限或需要验证，本批已停止，请在米游社 App 核对",
                "needs_login" => "登录或酒馆授权已失效，请在电脑端重新登录并授权",
                _ => stage + "未成功" + (code == -1 ? "，请检查网络或稍后重试" : $"（错误码 {code}）")
            };
            if (attempts > 0 && state == "failed" && stage == "核对米游币进度") state = "unverified";
            return Result(state, message, code);
        }

        // 仅对无副作用的查询重试，遵守原有退避和取消策略。
        async Task<JsonElement> ReadAsync(string path, bool web)
        {
            for (int retry = 0; ; retry++)
            {
                ct.ThrowIfCancellationRequested();
                using var request = new HttpRequestMessage(HttpMethod.Get, MiyousheCatalog.Regions["cn"].CommunityBase + path);
                if (web)
                {
                    request.Headers.Add("Cookie", new MiyousheClient("", _http).CookieHeader(credential));
                    request.Headers.Referrer = new Uri("https://webstatic.mihoyo.com/");
                    request.Headers.Add("User-Agent", "SoulLink/6");
                }
                else AddCommunityHeaders(request, credential, null);
                try { return await ReadResponseAsync(request, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested && retry < Math.Clamp(maxRetries, 0, 3) &&
                    ex is HttpRequestException or OperationCanceledException or MiyousheRequestException { Retcode: 502 or 503 or 504 })
                {
                    await delay(Math.Min(1800, Math.Clamp(baseBackoff, 5, 300) << retry)).ConfigureAwait(false);
                }
            }
        }

        async Task<Dictionary<int, Progress>> MissionsAsync()
        {
            var data = await ReadAsync(MissionsPath, true).ConfigureAwait(false);
            if (!data.TryGetProperty("states", out var states) || states.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("任务进度缺失");
            var result = new Dictionary<int, Progress>();
            foreach (var row in states.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || !int.TryParse(Text(row, "mission_id"), out int key)
                    || key is < 58 or > 61) continue;
                var award = Text(row, "is_get_award");
                if (award is not ("true" or "false" or "0" or "1")) continue;
                int count = 0;
                if (row.TryGetProperty("happened_times", out _) &&
                    (!int.TryParse(Text(row, "happened_times"), out count) || count < 0)) continue;
                if (!result.TryAdd(key, new(award is "true" or "1", count)))
                    throw new InvalidDataException("任务进度重复");
            }
            return result;
        }

        async Task<(string Id, bool Liked)[]> PostsAsync()
        {
            var data = await ReadAsync($"/post/api/getForumPostList?forum_id={forum.ForumId}&is_good=false&is_hot=false&page_size=20&sort_type=1", false)
                .ConfigureAwait(false);
            if (!data.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("帖子列表缺失");
            var posts = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("post", out var post)
                    || post.ValueKind != JsonValueKind.Object) continue;
                string id = Text(post, "post_id");
                if (id.Length is 0 or > 20 || !id.All(char.IsAsciiDigit) || id == "0") continue;
                bool liked = item.TryGetProperty("self_operation", out var op) && op.ValueKind == JsonValueKind.Object &&
                    (Text(op, "attitude") == "1" || Bool(op, "is_upvote"));
                posts[id] = liked || posts.GetValueOrDefault(id);
            }
            return posts.Select(x => (x.Key, x.Value)).ToArray();
        }
    }

    private static HttpRequestMessage CommunityRequest(MiyousheCommunityProfile task, string gid, string post,
        MiyousheCredential credential)
    {
        string url = MiyousheCatalog.Regions["cn"].CommunityBase + task.Path;
        string? body = null;
        switch (task.Id)
        {
            case "forum": body = JsonSerializer.Serialize(new { gids = gid }); break;
            case "read": url += "?post_id=" + post; break;
            case "share": url += "?entity_id=" + post + "&entity_type=1"; break;
            case "like": body = JsonSerializer.Serialize(new { post_id = post, is_cancel = false, gids = gid }); break;
            default: throw new ArgumentOutOfRangeException(nameof(task));
        }
        var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        AddCommunityHeaders(request, credential, task.Id == "forum" ? body : null);
        return request;
    }

    private static void AddCommunityHeaders(HttpRequestMessage request, MiyousheCredential c, string? forumBody)
    {
        if (!c.HasCommunitySession) throw new MiyousheRequestException(-100, "酒馆需要扫码授权");
        string cookie = $"stuid={c.CommunityUid}; stoken={c.SToken}";
        if (c.CommunityMid.Length > 0) cookie += "; mid=" + c.CommunityMid;
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add("x-rpc-device_id", c.DeviceId);
        request.Headers.Add("x-rpc-client_type", "2");
        request.Headers.Add("x-rpc-app_version", CommunityVersion);
        request.Headers.Add("x-rpc-verify_key", MiyousheCatalog.Regions["cn"].AppId);
        request.Headers.Add("User-Agent", "SoulLink/6");
        request.Headers.Referrer = new Uri("https://app.mihoyo.com/");
        if (forumBody != null)
        {
            request.Headers.Add("DS", MiyousheClient.CreateDs(ForumSalt, forumBody, null,
                random: RandomNumberGenerator.GetInt32(100001, 200001).ToString(CultureInfo.InvariantCulture)));
            return;
        }
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        string nonce = RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 6);
        var digest = MD5.HashData(Encoding.UTF8.GetBytes($"salt={CommunitySalt}&t={timestamp}&r={nonce}"));
        request.Headers.Add("DS", $"{timestamp},{nonce},{Convert.ToHexStringLower(digest)}");
    }
}
