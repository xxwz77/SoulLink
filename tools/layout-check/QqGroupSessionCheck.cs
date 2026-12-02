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
    Console.WriteLine("QQ bound-group webhook → BotSession → fake RDP integration passed.");
}
finally { await session.StopAsync(); }

async Task<string> Command(string id, string room, string sender, string command)
{
    await Post(id, room, sender, command);
    while (!apiFixture.Replies.TryPeek(out _) || !apiFixture.Replies.Any(item => item.MessageId == id))
        await Task.Delay(15, token);
    var reply = apiFixture.Replies.Single(item => item.MessageId == id);
    Require(reply.Group == room, "Send the reply to the source group and original message.");
    return reply.Content;
}

async Task Post(string id, string room, string sender, string command)
{
    var body = JsonSerializer.SerializeToUtf8Bytes(new
    {
        op = 0,
        t = "GROUP_AT_MESSAGE_CREATE",
        d = new
        {
            id,
            content = "<@fixture-bot> " + command,
            group_openid = room,
            author = new { member_openid = sender },
            message_scene = new { ext = new[] { "msg_idx=1" } }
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
    internal sealed record Reply(string Group, string MessageId, string Content);
    internal readonly ConcurrentQueue<Reply> Replies = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { Scheme: "https", Host: "api.bot.qq.com" } uri || request.Method != HttpMethod.Post)
            throw new InvalidOperationException("Unexpected QQ test request.");
        if (uri.AbsolutePath == "/app/getAppAccessToken")
            return Result(new { access_token = "qq-session-token", expires_in = 3600 });
        if (uri.Segments is not ["/", "v2/", "groups/", var room, "messages"] ||
            request.Headers.Authorization?.ToString() != "QQBot qq-session-token" ||
            request.Headers.GetValues("X-Union-Appid").Single() != app)
            throw new InvalidOperationException("Unexpected destination for a passive group reply.");
        using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
        Replies.Enqueue(new(room.TrimEnd('/'), body.RootElement.GetProperty("msg_id").GetString()!,
            body.RootElement.GetProperty("content").GetString()!));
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
        internal static MessagingTarget[] Targets() =>
        [
            new("session-a", "甲会话", "user-a", true),
            new("session-b", "乙会话", "user-b", false),
            new("session-c", "未授权会话", "user-c", false),
            new(QuickActionPlan.PrimaryId, "主会话", "master-user", true),
        ];
        internal static Task<string> SetRdpAsync(string id, bool start, Func<bool> allowed, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!allowed()) throw new InvalidOperationException("The fake target did not receive current authorization.");
            Calls.Enqueue((id, start));
            return Task.FromResult("已记录" + (start ? "启动 " : "注销 ") + id);
        }
        internal static MessagingAction[] Actions() => throw new InvalidOperationException("No real actions are available.");
        internal static Task<string> RunAsync(string id, Func<string, bool> allowed, CancellationToken ct)
            => throw new InvalidOperationException("No real actions are executed.");
        internal static Task<byte[]> CaptureAsync(string id, Func<bool> allowed, CancellationToken ct)
            => throw new InvalidOperationException("No real screenshots are captured.");
    }
}
