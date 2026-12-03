using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using SoulLink.Plugins.QqBot;
using SoulLink.Services;

const string app = "11111111";
const string secret = "qq-session-fixture";
const string group = "verified-group";
const string member = "first-member";
const string peer = "another-member";
const string personal = "private-openid";
const string otherGroup = "second-verified-group";
using var reservation = new TcpListener(IPAddress.Loopback, 0);
reservation.Start();
int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
reservation.Stop();
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
var token = deadline.Token;
using var fallback = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
using var inbound = new HttpClient(fallback, disposeHandler: false) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
using var apiFixture = new QqApiFixture(app);
using var outbound = new HttpClient(apiFixture, disposeHandler: false);
var configuration = new BotConfig(app, secret, port, [], WebhookEnabled: false, Notifications:
[
    new(new(QqDestinationKind.Group, group), ""),
    new(new(QqDestinationKind.Group, otherGroup), ""),
], GroupCommandsEnabled: true, GroupRdpGrants:
[
    new(group, member, "session-a", "user-a"),
    new(group, member, "session-b", "user-b"),
    new(group, member, QuickActionPlan.PrimaryId, "master-user"),
    new(group, peer, "session-a", "user-a"),
    new(otherGroup, member, "session-a", "user-a"),
]);
var session = new BotSession(configuration, token, outbound, () => { });
session.Start();
try
{
    Require(session.Started, "Start the test bot loopback callback.");
    string pick = await Command("menu-start", group, member, "启动RDP");
    Require(pick.Contains("甲会话 · session-a", StringComparison.Ordinal) &&
        pick.Contains("乙会话 · session-b", StringComparison.Ordinal) &&
        !pick.Contains("未授权会话", StringComparison.Ordinal) && !pick.Contains("主会话", StringComparison.Ordinal)
        && ModuleMessaging.Calls.IsEmpty, "A menu command without arguments lists only authorized non-primary sessions.");

    string start = await Command("choose-start", group, member, "启动RDP 甲会话");
    Require(start == "已记录启动 session-a" && ModuleMessaging.Calls.ToArray().SequenceEqual([("session-a", true)]),
        "The next @ command chooses the named session and calls only the fake start delegate.");
    string denied = await Command("wrong-target", group, member, "启动RDP session-c");
    Require(denied.Contains("已授权", StringComparison.Ordinal) && ModuleMessaging.Calls.Count == 1,
        "A direct target argument cannot bypass member grants.");

    string pickLogoff = await Command("menu-logoff", group, member, "注销RDP");
    Require(pickLogoff.Contains("请选择要注销", StringComparison.Ordinal) && ModuleMessaging.Calls.Count == 1,
        "The no-argument logoff command lists targets without making changes.");
    string prompt = await Command("choose-logoff", group, member, "注销RDP session-a");
    var code = Regex.Match(prompt, "确认注销 ([0-9]{6})");
    Require(code.Success && prompt.Contains("甲会话", StringComparison.Ordinal) && ModuleMessaging.Calls.Count == 1,
        "Selecting a session returns a nonce and no logoff is dispatched before confirmation.");
    string confirm = "确认注销 " + code.Groups[1].Value;

    Require((await Command("from-peer", group, peer, confirm)).Contains("确认码无效", StringComparison.Ordinal)
        && (await Command("from-other-group", otherGroup, member, confirm)).Contains("确认码无效", StringComparison.Ordinal)
        && ModuleMessaging.Calls.Count == 1, "An independently authorized member or another bound group cannot use the creator's nonce.");
    Require(await Command("from-origin", group, member, confirm) == "已记录注销 session-a"
        && ModuleMessaging.Calls.ToArray().SequenceEqual([("session-a", true), ("session-a", false)]),
        "The original group/member confirms the selected target exactly once.");

    await Post("from-origin", group, member, confirm);
    Require((await Command("new-message-replay", group, member, confirm)).Contains("确认码无效", StringComparison.Ordinal)
        && apiFixture.Replies.Count(item => item.MessageId == "from-origin") == 1 && ModuleMessaging.Calls.Count == 2,
        "Both repeated callback delivery and reusing the same nonce in a fresh message leave one logoff.");

    await Post("unbound", "group-without-binding", member, "启动RDP session-a");
    Require((await Command("still-bound", group, member, "我的ID")).Contains(member, StringComparison.Ordinal)
        && apiFixture.Replies.All(item => item.MessageId != "unbound") && ModuleMessaging.Calls.Count == 2,
        "A signed @ event for an unbound group cannot enter BotSession or call the target delegate.");
    const string newMember = "member-without-rdp-grants";
    Require((await Command("lowercase-id", group, newMember, "我的id")).Contains(newMember, StringComparison.Ordinal)
        && (await Command("spaced-id", group, newMember, "我的 Id")).Contains(newMember, StringComparison.Ordinal)
        && (await Command("group-alias", group, newMember, "／获取 ID")).Contains(newMember, StringComparison.Ordinal)
        && ModuleMessaging.Calls.Count == 2,
        "The group ID lookup accepts mixed case and returns an ID before the member has any RDP grants.");

    const string fullGroup = "GROUP_MESSAGE_CREATE";
    var self = new[] { new { member_openid = "fixture-bot", is_you = true, scope = "single" } };
    var otherMention = new[] { new { member_openid = "other-bot", is_you = false, scope = "single" } };
    var all = new[] { new { member_openid = "all", is_you = true, scope = "all" } };
    Require((await Command("full-legacy-tag", group, newMember, "<@fixture-bot> 我的ID", fullGroup, self)).Contains(newMember)
        && (await Command("full-new-tag", group, newMember, "<qqbot-at-user id=\"fixture-bot\" /> 我的ID", fullGroup, self)).Contains(newMember)
        && (await Command("full-plain-text", group, newMember, "我的ID", fullGroup, self)).Contains(newMember),
        "Only a Tencent-signed self mention in full group mode routes both tag forms and plain identity text.");
    await Post("full-other-mention", group, newMember, "<@other-bot> 我的ID", fullGroup, otherMention);
    await Post("full-contradiction", group, newMember, "<@other-bot> 我的ID", fullGroup, self);
    await Post("full-ambiguous", group, newMember, "我的ID", fullGroup, self.Concat(otherMention).ToArray());
    await Post("full-unaddressed", group, newMember, "我的ID", fullGroup);
    await Post("full-all", group, newMember, "<@all> 我的ID", fullGroup, all);
    await Post("full-all-plain", group, newMember, "我的ID", fullGroup, all);
    await Post("full-unbound", "other-group", newMember, "<@fixture-bot> 我的ID", fullGroup, self);
    await Post("full-rdp", group, member, "<@fixture-bot> 启动RDP session-a", fullGroup, self);
    await Post("full-legacy-tag", group, newMember, "我的ID");
    await Post("lookup-rejected", group, newMember, "我的ID");
    await Command("drain-identity-tests", group, newMember, "我的ID");
    Require(apiFixture.Replies.All(item => item.MessageId is not ("full-other-mention" or "full-contradiction" or "full-ambiguous"
        or "full-unaddressed" or "full-all" or "full-all-plain" or "full-unbound" or "full-rdp")) &&
        apiFixture.Replies.Count(item => item.MessageId == "full-legacy-tag") == 1 && ModuleMessaging.Calls.Count == 2,
        "Unsupported, unbound and ambiguous full-mode events stay silent; dual delivery and RDP grants cannot widen the route.");
    Require(apiFixture.Replies.Count(item => item.MessageId == "lookup-rejected") == 1 &&
        LogBus.Diagnostics.Contains("QQ 群聊 ID 回复失败 · HTTP 400 · QQ 错误码 304103") &&
        LogBus.Diagnostics.All(line => !line.Contains(newMember)),
        "A failed passive reply is reported with a safe Tencent error code and has no follow-up send.");

    var scoped = configuration with { WebhookEnabled = true, Scope = new("session-a", "USER-A"), Grants =
    [
        new(personal, "session-a", "user-a", BotPermission.Actions | BotPermission.Rdp | BotPermission.Screenshot | BotPermission.FlowPictures),
        new(personal, "session-b", "user-b", BotPermission.Actions | BotPermission.Rdp | BotPermission.Screenshot | BotPermission.FlowPictures),
        new(personal, "session-a", "replacement", BotPermission.Actions | BotPermission.Rdp | BotPermission.Screenshot | BotPermission.FlowPictures),
    ] };
    session.Update(scoped);
    Require((await Command("private-alias", null, "private-without-any-grant", "/获取id")).Contains("private-without-any-grant"),
        "Identity aliases also work before authorization in a personal conversation.");
    Require(await Command("start-scoped", group, member, "启动本会话") == "已记录启动 session-a" &&
        (await Command("scoped-other-target", group, member, "启动RDP session-b")).Contains("已授权", StringComparison.Ordinal) &&
        ModuleMessaging.Calls.Count == 3, "The scoped group shortcut executes exactly the independently granted session.");
    Require((await Command("scoped-other-member", group, newMember, "启动本会话")).Contains("没有获准", StringComparison.Ordinal) &&
        ModuleMessaging.Calls.Count == 3, "Binding a bot to a session grants no member access.");
    string privateMenu = await Command("private-menu", null, personal, "当前会话");
    Require(privateMenu.Contains("甲会话", StringComparison.Ordinal) && !privateMenu.Contains("乙会话", StringComparison.Ordinal),
        "A scoped bot with broader saved personal grants shows only its one account.");
    Require(await Command("private-start", null, personal, "启动本会话") == "已记录启动 session-a" && ModuleMessaging.Calls.Count == 4,
        "The personal shortcut uses the bot scope and the recipient's separate RDP permission.");
    string actions = await Command("private-actions", null, personal, "动作列表");
    string mixedAction = await Command("private-mixed-action", null, personal, "执行 mixed");
    Require(actions.Contains("单会话", StringComparison.Ordinal) && !actions.Contains("跨会话", StringComparison.Ordinal) &&
        mixedAction.Contains("动作列表", StringComparison.Ordinal) && ModuleMessaging.ActionsRun.IsEmpty,
        "A mixed-session action cannot run or appear in a session-specific action list.");
    Require(await Command("private-allowed-action", null, personal, "执行 single") == "已记录动作 single" &&
        ModuleMessaging.ActionsRun.ToArray().SequenceEqual(["single"]), "An action confined to the scoped session is usable.");

    string picture = await Command("private-picture", null, personal, "截图");
    string otherPicture = await Command("private-other-picture", null, personal, "截图 session-b");
    Require(picture == "fixture-image" && otherPicture.Contains("授权", StringComparison.Ordinal) &&
        ModuleMessaging.Captures.ToArray().SequenceEqual(["session-a"]), "The no-argument screenshot uses only the scoped target.");
    var other = ModuleMessaging.Targets().Single(t => t.Id == "session-b");
    var staleRecipients = (scoped with { Scope = null }).FlowRecipients(other.Id, other.User, true, true);
    var deliveries = await session.SendFlowNotificationAsync(other, staleRecipients, "secret sample", [255, 216, 255, 217], token);
    Require(deliveries == (0, 0, staleRecipients.Text.Length + staleRecipients.Images.Length),
        "An automation's stale global recipients cannot send text or pictures outside the current scope.");
    int notices = apiFixture.Replies.Count;
    await session.NotifyAsync(other, "user-b", "wrong session", token);
    await session.NotifyAsync(null, "user-a", "unresolved session", token);
    Require(apiFixture.Replies.Count == notices, "Scoped account notices require the source to be identified as the exact scoped session.");
    var matching = BotSession.ResolveNoticeTarget("User-a");
    await session.NotifyAsync(matching, "User-a", "right session", token);
    Require(apiFixture.Replies.Count == notices + 2 && apiFixture.Replies.Last().Content == "right session",
        "The scoped source still delivers to configured recipients.");

    ModuleMessaging.FirstUser = "replacement";
    Require((await Command("reused-id", null, personal, "当前会话")).Contains("暂无", StringComparison.Ordinal) &&
        (await Command("reused-group-id", group, member, "启动本会话")).Contains("没有获准", StringComparison.Ordinal) &&
        ModuleMessaging.Calls.Count == 4, "Reusing an account ID with a different Windows user cannot expand the bot scope.");
    ModuleMessaging.FirstUser = "user-a";
    ModuleMessaging.BeforeRdpAuthorization = () => session.Update(scoped with { Scope = new("session-b", "user-b") });
    await Post("changed-before-side-effect", group, member, "启动本会话");
    await Command("after-change-drain", group, member, "我的ID");
    Require(ModuleMessaging.Calls.Count == 4 && apiFixture.Replies.All(item => item.MessageId != "changed-before-side-effect"),
        "Changing scope at the actual RDP dispatch invalidates both the operation and its success reply.");
    Console.WriteLine("QQ group and personal webhook → BotSession → fake actions, notices, screenshots and RDP integration passed.");
}
finally { await session.StopAsync(); }

async Task<string> Command(string id, string? room, string sender, string command, string? eventType = null, object? mentions = null)
{
    await Post(id, room, sender, command, eventType, mentions);
    while (!apiFixture.Replies.TryPeek(out _) || !apiFixture.Replies.Any(item => item.MessageId == id))
        await Task.Delay(15, token);
    var reply = apiFixture.Replies.Single(item => item.MessageId == id);
    Require(reply.Destination == (room ?? sender), "Send the reply to the source conversation and original message.");
    return reply.Content;
}

async Task Post(string id, string? room, string sender, string command, string? eventType = null, object? mentions = null)
{
    var body = JsonSerializer.SerializeToUtf8Bytes(new
    {
        op = 0,
        t = eventType ?? (room == null ? "C2C_MESSAGE_CREATE" : "GROUP_AT_MESSAGE_CREATE"),
        d = new
        {
            id,
            content = command,
            group_openid = room,
            author = new { member_openid = sender, user_openid = sender },
            message_type = 0,
            mentions,
            message_scene = new { ext = new[] { eventType == "GROUP_MESSAGE_CREATE" ? "msg_idx=2" : "msg_idx=1" } }
        }
    });
    string time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
    byte[] input = [.. Encoding.UTF8.GetBytes(time), .. body];
    byte[] seed = Enumerable.Range(0, Ed25519PrivateKeyParameters.KeySize).Select(i => (byte)secret[i % secret.Length]).ToArray();
    var signer = new Ed25519Signer();
    signer.Init(true, new Ed25519PrivateKeyParameters(seed, 0));
    signer.BlockUpdate(input, 0, input.Length);
    using var request = new HttpRequestMessage(HttpMethod.Post, QqTransport.CallbackPath) { Content = new ByteArrayContent(body) };
    request.Headers.Add("X-Bot-Appid", app);
    request.Headers.Add("X-Signature-Timestamp", time);
    request.Headers.Add("X-Signature-Ed25519", Convert.ToHexStringLower(signer.GenerateSignature()));
    using var response = await inbound.SendAsync(request, token);
    using var ack = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
    Require(response.IsSuccessStatusCode && ack.RootElement.GetProperty("op").GetInt32() == 12, "QQ callback is acknowledged.");
}

static void Require(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}

internal sealed class QqApiFixture(string app) : HttpMessageHandler
{
    internal sealed record Reply(string Destination, string? MessageId, string Content);
    internal readonly ConcurrentQueue<Reply> Replies = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { Scheme: "https", Host: "api.bot.qq.com" } uri || request.Method != HttpMethod.Post)
            throw new InvalidOperationException("Unexpected QQ test request.");
        if (uri.AbsolutePath == "/app/getAppAccessToken")
            return Result(new { access_token = "qq-session-token", expires_in = 3600 });
        if (uri.Segments is not ["/", "v2/", "groups/" or "users/", var destination, var endpoint] ||
            request.Headers.Authorization?.ToString() != "QQBot qq-session-token" ||
            request.Headers.GetValues("X-Union-Appid").Single() != app)
            throw new InvalidOperationException("Unexpected QQ destination.");
        if (endpoint == "files") return Result(new { file_info = "fixture-image" });
        if (endpoint != "messages") throw new InvalidOperationException("Unexpected QQ endpoint.");
        using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
        var payload = body.RootElement;
        Replies.Enqueue(new(destination.TrimEnd('/'), payload.TryGetProperty("msg_id", out var id) ? id.GetString() : null,
            payload.TryGetProperty("content", out var content) ? content.GetString()! : payload.GetProperty("media").GetProperty("file_info").GetString()!));
        if (id.ValueKind == JsonValueKind.String && id.GetString() == "lookup-rejected")
            return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { code = 304103 }) };
        return Result(new { id = "fixture-reply" });
    }

    private static HttpResponseMessage Result(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
}

namespace SoulLink.Core
{
    internal static class SecretBox
    {
        internal static string Unprotect(string fixture) => fixture;
    }
}

namespace SoulLink.Services
{
    internal static class LogBus
    {
        internal static readonly ConcurrentQueue<string> Diagnostics = new();
        internal static void Info(string text) => Diagnostics.Enqueue(text);
        internal static void Warn(string text, string detail = "") =>
            Diagnostics.Enqueue(detail.Length == 0 ? text : text + " · " + detail);
    }

    internal sealed record MessagingTarget(string Id, string Name, string User, bool Online)
    {
        public string RdpTargetStamp { get; init; } = "fixture-target";
    }
    internal sealed record MessagingAction(string Id, string Name, string[] Targets);

    internal static class QuickActionPlan
    {
        internal const string PrimaryId = "primary";
    }

    internal static class ModuleMessaging
    {
        internal static readonly ConcurrentQueue<(string Id, bool Start)> Calls = new();
        internal static readonly ConcurrentQueue<string> ActionsRun = new();
        internal static readonly ConcurrentQueue<string> Captures = new();
        internal static string FirstUser = "user-a";
        internal static Action? BeforeRdpAuthorization;
        internal static MessagingTarget[] Targets() =>
        [
            new("session-a", "甲会话", FirstUser, true),
            new("session-b", "乙会话", "user-b", false),
            new("session-c", "未授权会话", "user-c", false),
            new(QuickActionPlan.PrimaryId, "主会话", "master-user", true),
        ];
        internal static Task<string> SetRdpAsync(string id, bool start, Func<bool> allowed, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref BeforeRdpAuthorization, null)?.Invoke();
            if (!allowed()) throw new InvalidOperationException("The fake target did not receive current authorization.");
            Calls.Enqueue((id, start));
            return Task.FromResult("已记录" + (start ? "启动 " : "注销 ") + id);
        }
        internal static MessagingAction[] Actions() =>
        [new("single", "单会话", ["session-a"]), new("mixed", "跨会话", ["session-a", "session-b"])];
        internal static Task<string> RunAsync(string id, Func<string, bool> allowed, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!Actions().Single(action => action.Id == id).Targets.All(allowed)) throw new InvalidOperationException("Unapproved fixture action.");
            ActionsRun.Enqueue(id);
            return Task.FromResult("已记录动作 " + id);
        }
        internal static Task<byte[]> CaptureAsync(string id, Func<bool> allowed, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!allowed()) throw new InvalidOperationException("Unapproved fixture screenshot.");
            Captures.Enqueue(id);
            return Task.FromResult<byte[]>([255, 216, 255, 217]);
        }
    }
}
