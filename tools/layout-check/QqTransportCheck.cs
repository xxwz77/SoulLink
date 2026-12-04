using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using SoulLink.Plugins.QqBot;

// Published Tencent verification example and locally generated, unsigned callback fixtures.
const string appId = "11111111";
const string exampleSecret = "DG5g3B4j9X2KOErG";
const string now = "1725442341";
const string nonce = "Arq0D5A61EgUu4OxUvOp";
const string officialSignature = "87befc99c42c651b3aac0278e71ada338433ae26fcb24307bdc5ad38c1adc2d01bcfcadc0842edac85e85205028a1132afe09280305f13aa6909ffc2d652c706";
var fixedTime = DateTimeOffset.FromUnixTimeSeconds(long.Parse(now));
using var reserve = new TcpListener(IPAddress.Loopback, 0);
reserve.Start();
int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
reserve.Stop();
var delivered = new ConcurrentQueue<(string User, string Text, string Id)>();
var groupDelivered = new ConcurrentQueue<(QqGroupSender Sender, string Text, string Id)>();
string? groupBeingRemoved = null;
var status = new ConcurrentQueue<string>();
var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var mock = new QqApiFixture();
using var api = new HttpClient(mock, disposeHandler: false);
using var browser = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
var transport = new QqTransport(appId, exampleSecret, port, async (user, text, id, ct) =>
{
    delivered.Enqueue((user, text, id));
    if (text == "hold")
    {
        slow.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
    }
    if (text == "drain")
    {
        draining.TrySetResult();
        await releaseDrain.Task.WaitAsync(ct);
    }
}, status.Enqueue, api, () => fixedTime, (sender, text, id, _) =>
{
    groupDelivered.Enqueue((sender, text, id));
    return Task.CompletedTask;
}, (sender, _) => sender.GroupOpenId is ("group-one" or "group-two") && sender.GroupOpenId != Volatile.Read(ref groupBeingRemoved));
Require(transport.TrySuspendForUpdate(), "Stopping for an update does not require a listening transport.");
transport.ResumeAfterFailedUpdate();
transport.Start();
try
{
    using var validation = await Callback(new { op = 13, d = new { plain_token = nonce, event_ts = now } }, sign: false);
    using var challenge = JsonDocument.Parse(await validation.Content.ReadAsByteArrayAsync());
    Require(validation.IsSuccessStatusCode && challenge.RootElement.GetProperty("plain_token").GetString() == nonce &&
        challenge.RootElement.GetProperty("signature").GetString() == officialSignature, "Official challenge signature.");
    using var oracle = await Callback(new { op = 13, d = new { plain_token = "{\"op\":0}", event_ts = now } }, sign: false);
    Require(oracle.StatusCode == HttpStatusCode.BadRequest, "Unsigned validation may not sign arbitrary callback frames.");
    using var missingApp = await Callback(new { op = 13, d = new { plain_token = nonce, event_ts = now } }, sign: false, app: "");
    Require(missingApp.StatusCode == HttpStatusCode.BadRequest, "Validation requires the bot AppID header.");
    using var wrongApp = await Callback(Message("m1", "index1", "hello"), app: "22222222");
    Require(wrongApp.StatusCode == HttpStatusCode.Unauthorized, "The wrong explicit AppID is not accepted.");
    using var unsigned = await Callback(Message("m1", "index1", "hello"), sign: false);
    Require(unsigned.StatusCode == HttpStatusCode.Unauthorized, "Unsigned event rejected.");
    using var stale = await Callback(Message("m1", "index1", "hello"), timestamp: "1725440341");
    Require(stale.StatusCode == HttpStatusCode.Unauthorized, "Signed stale events are rejected.");
    using var modified = await Callback(Message("m1", "index1", "hello"), modifyAfterSigning: true);
    Require(modified.StatusCode == HttpStatusCode.Unauthorized, "Signature authenticates original bytes.");

    using var eventReply = await Callback(Message("m1", "index1", "hello"));
    using var ack = JsonDocument.Parse(await eventReply.Content.ReadAsByteArrayAsync());
    Require(eventReply.IsSuccessStatusCode && ack.RootElement.GetProperty("op").GetInt32() == 12, "Accepted events get QQ ACK.");
    using var retried = await Callback(Message("m1", "index1", "hello"));
    Require(retried.IsSuccessStatusCode, "Duplicate is acknowledged for platform retry.");
    using var distinct = await Callback(Message("m1", "index2", "second"));
    using var channel = await Callback(new { op = 0, t = "GROUP_AT_MESSAGE_CREATE", d = new { content = "unrelated" } });
    Require(distinct.IsSuccessStatusCode && channel.IsSuccessStatusCode, "Distinct indices dispatch, other events are acknowledged.");
    await WaitFor(() => delivered.Count >= 2);
    Require(delivered.ToArray().SequenceEqual([("fixture-user", "hello", "m1"), ("fixture-user", "second", "m1")]),
        "Retries only dispatch once and distinct private messages retain identity and text.");

    using var group = await Callback(GroupMessage("m1", "index1", "group-one", "fixture-user", "<@bot> 我的ID"));
    using var groupRetry = await Callback(GroupMessage("m1", "index1", "group-one", "fixture-user", "<@bot> 我的ID"));
    using var otherGroup = await Callback(GroupMessage("m1", "index1", "group-two", "fixture-user", "启动RDP 目标"));
    using var unknownGroup = await Callback(GroupMessage("m1", "index1", "group-unknown", "fixture-user", "注销RDP 目标"));
    using var wrongAuthor = await Callback(new { op = 0, t = "GROUP_AT_MESSAGE_CREATE",
        d = new { id = "fake-member", content = "注销RDP 目标", group_openid = "group-one", author = new { user_openid = "fixture-user" } } });
    using var ordinaryGroup = await Callback(GroupMessage("ordinary", "index", "group-one", "fixture-user", "启动RDP 目标",
        type: "GROUP_MESSAGE_CREATE"));
    using var unsignedGroup = await Callback(GroupMessage("unsigned", "index", "group-one", "fixture-user", "登录"), sign: false);
    using var nextGroup = await Callback(GroupMessage("m2", "index1", "group-one", "different-member", "我的ID"));
    Require(group.IsSuccessStatusCode && groupRetry.IsSuccessStatusCode && otherGroup.IsSuccessStatusCode &&
        unknownGroup.IsSuccessStatusCode && wrongAuthor.IsSuccessStatusCode && ordinaryGroup.IsSuccessStatusCode &&
        unsignedGroup.StatusCode == HttpStatusCode.Unauthorized && nextGroup.IsSuccessStatusCode, "Group callbacks share the signed ingress and ACK contract.");
    await WaitFor(() => groupDelivered.Count >= 3);
    Require(groupDelivered.ToArray().SequenceEqual(
        [
            (new QqGroupSender("group-one", "fixture-user"), "我的ID", "m1"),
            (new QqGroupSender("group-two", "fixture-user"), "启动RDP 目标", "m1"),
            (new QqGroupSender("group-one", "different-member"), "我的ID", "m2"),
        ]) && delivered.Count == 2, "Only authenticated bound-group @ events dispatch, with isolated group and member keys.");

    using var cancelled = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var ct = cancelled.Token;
    await transport.SendTextAsync("fixture-user", "reply", "m1", ct);
    await transport.SendTextAsync("fixture-user", "notice", null, ct);
    byte[] jpeg = [0xff, 0xd8, 0xff, 0xd9];
    await transport.SendImageAsync("fixture-user", jpeg, "m1", ct);
    Require(mock.OauthRequests == 2, "A rejected OAuth token is refreshed exactly once and reused.");
    Require(mock.Requests.Count == 5 && mock.Requests.All(row => row.AppId == appId), "All OpenAPI calls are scoped to AppID.");
    var accepted = mock.Requests.Where(row => row.Token == "fixture-token-2").ToArray();
    var reply = accepted[0].Body;
    var proactive = accepted[1].Body;
    var upload = accepted[2].Body;
    var image = accepted[3].Body;
    Require(reply.GetProperty("msg_type").GetInt32() == 0 && reply.GetProperty("content").GetString() == "reply" &&
        reply.GetProperty("msg_id").GetString() == "m1" && reply.GetProperty("msg_seq").GetInt32() == 1 &&
        !proactive.TryGetProperty("msg_id", out _) && !proactive.TryGetProperty("msg_seq", out _), "Passive and active text payloads.");
    Require(accepted[2].Path == "/v2/users/fixture-user/files" && upload.GetProperty("file_type").GetInt32() == 1 &&
        !upload.GetProperty("srv_send_msg").GetBoolean() && upload.GetProperty("file_name").GetString() == "image.jpg" &&
        Convert.FromBase64String(upload.GetProperty("file_data").GetString()!).SequenceEqual(jpeg), "Image direct upload payload.");
    Require(accepted[3].Path == "/v2/users/fixture-user/messages" && image.GetProperty("msg_type").GetInt32() == 7 &&
        image.GetProperty("media").GetProperty("file_info").GetString() == "opaque-fixture-info" &&
        image.GetProperty("msg_seq").GetInt32() == 2, "The uploaded file is sent with a separate reply index.");
    await Expect<ArgumentException>(() => transport.SendImageAsync("fixture-user", new byte[QqTransport.MaximumImageBytes + 1], null, ct));

    mock.Receipt = (HttpStatusCode.TooManyRequests, new { code = 12001 });
    await CheckImageFailure("upload-fixture", "QQ 图片上传", "HTTP 429");
    mock.Receipt = (HttpStatusCode.OK, new { });
    await CheckImageFailure("receipt-fixture", "QQ 图片消息发送", "未返回有效回执");

    async Task CheckImageFailure(string recipient, string phase, string detail)
    {
        try { await transport.SendImageAsync(recipient, jpeg, "m1", ct, msgSeq: 2); }
        catch (IOException error)
        {
            string reason = QqTransport.ScreenshotFailure(error);
            Require(reason.Contains(phase) && reason.Contains(detail) && !reason.Contains(recipient),
                "The image failure identifies the exact stage without exposing a private recipient.");
            return;
        }
        throw new InvalidOperationException("Expected the image stage to fail.");
    }

    mock.Receipt = (HttpStatusCode.BadRequest, new { code = 11241, err_code = 40011005 });
    await ExpectSendFailure("HTTP 400 · QQ 错误码 40011005");
    mock.Receipt = (HttpStatusCode.Accepted, new { id = "not-a-success", code = "0", err_code = "40054005" });
    await ExpectSendFailure("HTTP 202 · QQ 错误码 40054005");
    mock.Receipt = (HttpStatusCode.OK, new { op = 12, d = 0 });
    await Expect<InvalidDataException>(() => transport.SendTextAsync("receipt-fixture", "reply", "m1", ct));

    async Task ExpectSendFailure(string expected)
    {
        try { await transport.SendTextAsync("receipt-fixture", "reply", "m1", ct); }
        catch (HttpRequestException error) when (QqTransport.LookupFailure(error) == expected) { return; }
        throw new InvalidOperationException("The QQ receipt must expose its official business error code: " + expected);
    }

    var config = new BotConfig(appId, "", port,
        [
            new Grant("fixture-text", "session", "user", BotPermission.Notifications),
            new Grant("fixture-image", "session", "User", BotPermission.FlowPictures),
            new Grant("fixture-other-user", "session", "former-user", BotPermission.Notifications | BotPermission.FlowPictures),
            new Grant("fixture-other-session", "another-session", "User", BotPermission.Notifications | BotPermission.FlowPictures),
        ],
        Notifications:
        [
            new NotificationBinding(new QqDestination(QqDestinationKind.Group, "fixture-group"), "USER"),
            new NotificationBinding(new QqDestination(QqDestinationKind.Personal, "fixture-text"), ""),
            new NotificationBinding(new QqDestination(QqDestinationKind.Personal, "fixture-filtered"), "another-user"),
        ]);
    var flow = config.FlowRecipients("session", "User", text: true, images: true);
    Require(flow.Text.Select(item => item.OpenId).SequenceEqual(["fixture-group", "fixture-text"]) &&
        flow.Images.SequenceEqual(["fixture-image"]), "Flow text and screenshots use independent grants for the exact account.");
    flow = (config with { WebhookEnabled = false }).FlowRecipients("session", "User", text: true, images: true);
    Require(flow.Text.Length == 2 && flow.Images.Length == 0, "Disabled commands retain explicit outbound bindings and disable legacy screenshot grants.");
    var member = new QqGroupSender("fixture-group", "fixture-text");
    Require(!config.AllowsGroup(member), "An existing notification group stays disabled for commands after migration.");
    var groupConfig = config with { GroupCommandsEnabled = true, WebhookEnabled = false };
    Require(groupConfig.UsesWebhook && groupConfig.AllowsGroup(member) &&
        !groupConfig.HasGroupRdpPermission(member, "session", "User"), "Binding the group does not grant member RDP permission.");
    groupConfig = groupConfig with { GroupRdpGrants = [new GroupRdpGrant(member.GroupOpenId, member.MemberOpenId, "session", "user")] };
    Require(groupConfig.HasGroupRdpPermission(member, "session", "USER") &&
        !groupConfig.HasGroupRdpPermission(member with { MemberOpenId = "fixture-image" }, "session", "User") &&
        !groupConfig.HasGroupRdpPermission(member with { GroupOpenId = "group-two" }, "session", "User") &&
        !groupConfig.HasGroupRdpPermission(member, "session", "replacement") &&
        !(groupConfig with { Notifications = [] }).HasGroupRdpPermission(member, "session", "User"),
        "RDP group grants require an exact group, member, target ID and live target user.");
    var legacy = JsonSerializer.Deserialize<BotConfig>("""{"AppId":"11111111","Secret":"","Port":1024,"Grants":[]}""")!;
    Require(legacy.Scope == null && legacy.Nickname == null && legacy.ReceivesCommands && !legacy.GroupCommandsEnabled,
        "Configs saved before nickname/scope retain the legacy global and command switch defaults.");
    var scopedConfig = groupConfig with { Nickname = "Fixture bot", Scope = new("session", "USER") };
    var stored = JsonSerializer.Deserialize<BotConfig>(JsonSerializer.SerializeToUtf8Bytes(scopedConfig))!;
    Require(stored.Scope == scopedConfig.Scope && stored.Nickname == scopedConfig.Nickname &&
        stored.HasGroupRdpPermission(member, "session", "user") && !stored.HasGroupRdpPermission(member, "other-session", "user"),
        "Persisted scopes match exact target IDs and Windows usernames independently from group grants.");
    var unrelated = (scopedConfig with { WebhookEnabled = true }).FlowRecipients("another-session", "User", true, true);
    var replaced = (scopedConfig with { WebhookEnabled = true }).FlowRecipients("session", "former-user", true, true);
    Require(unrelated.Text.Length + unrelated.Images.Length + replaced.Text.Length + replaced.Images.Length == 0,
        "Global recipient bindings and explicit grants yield no scoped delivery for another or replaced account.");

    await transport.SendTextAsync(new QqDestination(QqDestinationKind.Group, "group-one"), "群内回复", "m1", ct);
    var groupReply = mock.Requests.Last();
    Require(groupReply.Path == "/v2/groups/group-one/messages" && groupReply.Body.GetProperty("msg_id").GetString() == "m1",
        "Group replies use the source group and its passive reply ID.");

    int beforePermissionChange = mock.Requests.Count;
    int permissionChecks = 0;
    await Expect<InvalidOperationException>(() => transport.SendTextAsync(
        new QqDestination(QqDestinationKind.Personal, "fixture-text"), "full text", null, ct, () => ++permissionChecks == 1));
    Require(mock.Requests.Count == beforePermissionChange, "Permission change before the OpenAPI request prevents text disclosure.");
    permissionChecks = 0;
    await Expect<InvalidOperationException>(() => transport.SendImageAsync(
        "fixture-image", jpeg, null, ct, () => ++permissionChecks <= 2));
    var afterUpload = mock.Requests.Skip(beforePermissionChange).ToArray();
    Require(afterUpload is [{ Path: "/v2/users/fixture-image/files" }], "Image permission is rechecked before sending an uploaded image.");
    await Expect<ArgumentException>(() => transport.SendTextAsync("other/../user", "bad", null, ct));
    fixedTime = fixedTime.AddSeconds(1000);
    await transport.SendTextAsync("fixture-user", "after expiration", null, ct);
    Require(mock.OauthRequests == 3, "OAuth cache observes the expiry supplied by QQ.");
    mock.FailTokenRefresh = true;
    fixedTime = fixedTime.AddSeconds(1000);
    await Expect<HttpRequestException>(() => transport.SendTextAsync("fixture-user", "auth denied", null, ct));

    fixedTime = DateTimeOffset.FromUnixTimeSeconds(long.Parse(now));
    using var inProgress = await Callback(Message("drain", "index", "drain"));
    await draining.Task.WaitAsync(TimeSpan.FromSeconds(3));
    using var queuedGroup = await Callback(GroupMessage("revoked", "index", "group-two", "fixture-user", "注销RDP 目标"));
    Volatile.Write(ref groupBeingRemoved, "group-two");
    using var inQueue = await Callback(Message("queued", "index", "finish before update"));
    Require(inProgress.IsSuccessStatusCode && inQueue.IsSuccessStatusCode && !transport.TrySuspendForUpdate(),
        "An update cannot suspend a transport that has running and queued commands.");
    releaseDrain.TrySetResult();
    await WaitFor(transport.TrySuspendForUpdate);
    Require(delivered.Any(item => item.Id == "queued"), "A successful suspension waits for the entire queue.");
    Require(queuedGroup.IsSuccessStatusCode && groupDelivered.All(item => item.Id != "revoked"),
        "A queued group event is ignored when the group was unbound before dispatch.");
    using var paused = await Callback(Message("retry", "index", "retry after rollback"));
    using var known = await Callback(Message("queued", "index", "finish before update"));
    Require(paused.StatusCode == HttpStatusCode.ServiceUnavailable && known.IsSuccessStatusCode,
        "Suspension gives new events a retryable error and still acknowledges known deliveries.");
    transport.ResumeAfterFailedUpdate();
    using var replay = await Callback(Message("retry", "index", "retry after rollback"));
    await WaitFor(() => delivered.Any(item => item.Id == "retry"));
    Require(replay.IsSuccessStatusCode && delivered.Count(item => item.Id == "queued") == 1,
        "Rollback accepts a previously rejected retry without repeating a known delivery.");

    await CheckWebhookBindingAsync();

    using var slowReply = await Callback(Message("slow", "index", "hold"));
    await slow.Task.WaitAsync(TimeSpan.FromSeconds(3));
    using var queued = await Callback(Message("later", "index", "do not dispatch"));
    Require(slowReply.IsSuccessStatusCode && queued.IsSuccessStatusCode, "Business processing never blocks ingress ACK.");
    await transport.StopAsync().WaitAsync(TimeSpan.FromSeconds(4));
    Require(!delivered.Any(item => item.Id == "later"), "Stopping also prevents commands queued before shutdown.");
    await Expect<InvalidOperationException>(() => transport.SendTextAsync("fixture-user", "stopped", null, ct));
    Require(!status.Any(line => line.Contains(exampleSecret, StringComparison.Ordinal)), "Status never leaks QQ credentials.");
    Console.WriteLine("QQ callback and outbound API mocks passed signature, deduplication, lifetime, active and passive text, and image tests.");
}
finally { await transport.StopAsync(); }
await QqGatewayFixture.CheckAsync(appId, exampleSecret);
await QqMenuFixture.CheckAsync(appId, exampleSecret);
await QqChoiceFixture.CheckAsync(appId, exampleSecret);
await QqGroupPanelFixture.CheckAsync(appId, exampleSecret);

async Task CheckWebhookBindingAsync()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    int privateDispatches = delivered.Count;
    int groupDispatches = groupDelivered.Count;
    int outbound = mock.Requests.Count;
    string code = "";
    var binding = transport.BindAsync(value => code = value, timeout.Token, GatewayUnavailable);
    Require(code.Length == 35, "A running callback listener can issue a code without a working gateway.");
    await Expect<InvalidOperationException>(() => transport.BindAsync(_ => { }, timeout.Token, GatewayUnavailable));

    using var wrongCode = await Callback(Message("not-the-binding-id", "pair", "SL-" + new string('0', 32)));
    using var wrongApp = await Callback(Message("wrong-bot", "pair", code), app: "22222222");
    using var unsigned = await Callback(Message("unsigned-binding", "pair", code), sign: false);
    using var noMention = await Callback(GroupMessage("ordinary-binding", "pair", "group-unknown", "new-member", code,
        type: "GROUP_MESSAGE_CREATE"));
    using var everyone = await Callback(GroupMessage("everyone", "pair", "group-unknown", "new-member", "<@all> " + code));
    Require(wrongCode.IsSuccessStatusCode && wrongApp.StatusCode == HttpStatusCode.Unauthorized &&
        unsigned.StatusCode == HttpStatusCode.Unauthorized && noMention.IsSuccessStatusCode &&
        everyone.IsSuccessStatusCode && !binding.IsCompleted, "Wrong ID, app, signature and mentions cannot claim binding.");

    var genuineGroup = new
    {
        op = 0, t = "GROUP_MESSAGE_CREATE", d = new
        {
            id = "first-binding", group_openid = "group-unknown", author = new { member_openid = "new-member" },
            content = "<qqbot-at-user id=\"fixture-bot\" /> " + code,
            mentions = new[] { new { id = "fixture-bot", is_you = true, scope = "single" } }
        }
    };
    using var group = await Callback(genuineGroup);
    Require(group.IsSuccessStatusCode && await binding ==
        new QqBindingMatch(new QqDestination(QqDestinationKind.Group, "group-unknown"), "first-binding", "new-member"),
        "A signed genuine @ binds an unknown group and keeps its authenticated member OpenID and original message ID.");

    string nextCode = "";
    var next = transport.BindAsync(value => nextCode = value, timeout.Token, GatewayUnavailable);
    using var afterPair = await Callback(Message("cross-target-replay", "pair", code));
    using var duplicate = await Callback(genuineGroup);
    Require(afterPair.IsSuccessStatusCode && duplicate.IsSuccessStatusCode && nextCode != code && !next.IsCompleted,
        "A consumed binding ID cannot claim another destination in a new attempt.");
    using var privateEvent = await Callback(Message("second-binding", "pair", nextCode));
    Require(privateEvent.IsSuccessStatusCode && await next ==
        new QqBindingMatch(new QqDestination(QqDestinationKind.Personal, "fixture-user"), "second-binding"),
        "The same binding entry discovers a private recipient and reply message ID with a signed QQ callback.");

    string expiredCode = "";
    var expired = transport.BindAsync(value => expiredCode = value, timeout.Token, GatewayUnavailable, TimeSpan.FromMilliseconds(25));
    await Expect<TimeoutException>(() => expired);
    using var late = await Callback(Message("expired-binding", "pair", expiredCode));
    Require(late.IsSuccessStatusCode && groupDispatches == groupDelivered.Count &&
        privateDispatches == delivered.Count && outbound == mock.Requests.Count,
        "Binding IDs, including expired ones and retries, never run commands or send a QQ reply.");

    mock.FailTokenRefresh = false;
    await QqGatewayFixture.CheckConcurrentCallbackAsync(transport, payload => Callback(payload), timeout.Token);
    Console.WriteLine("QQ webhook binding passed tests for unbound recipients, unavailable gateway, wrong app, wrong mention, replay, and expiry.");

    static Task<System.Net.WebSockets.WebSocket> GatewayUnavailable(Uri _, CancellationToken __) =>
        Task.FromException<System.Net.WebSockets.WebSocket>(new System.Net.WebSockets.WebSocketException("Fixture gateway disabled."));
}

async Task<HttpResponseMessage> Callback(object payload, bool sign = true, string app = appId, string timestamp = now, bool modifyAfterSigning = false)
{
    byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
    using var request = new HttpRequestMessage(HttpMethod.Post, QqTransport.CallbackPath);
    if (app.Length > 0) request.Headers.Add("X-Bot-Appid", app);
    if (sign)
    {
        request.Headers.Add("X-Signature-Timestamp", timestamp);
        byte[] data = [..Encoding.ASCII.GetBytes(timestamp), ..bytes];
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(Encoding.ASCII.GetBytes(exampleSecret + exampleSecret), 0));
        signer.BlockUpdate(data, 0, data.Length);
        request.Headers.Add("X-Signature-Ed25519", Convert.ToHexStringLower(signer.GenerateSignature()));
    }
    if (modifyAfterSigning) bytes = [..bytes, (byte)' '];
    request.Content = new ByteArrayContent(bytes);
    return await browser.SendAsync(request);
}

static object Message(string id, string index, string content) => new
{
    op = 0, t = "C2C_MESSAGE_CREATE", d = new { id, content, author = new { user_openid = "fixture-user" },
        message_scene = new { ext = new[] { "msg_idx=" + index } } }
};

static object GroupMessage(string id, string index, string group, string member, string content, string type = "GROUP_AT_MESSAGE_CREATE") => new
{
    op = 0, t = type, d = new { id, content, group_openid = group, author = new { member_openid = member },
        message_scene = new { ext = new[] { "msg_idx=" + index } } }
};

static void Require(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
}

static async Task WaitFor(Func<bool> predicate)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    while (!predicate()) await Task.Delay(20, timeout.Token);
}

static async Task Expect<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

sealed class QqApiFixture : HttpMessageHandler
{
    internal sealed record Call(string Path, string? AppId, string? Token, JsonElement Body);
    internal readonly ConcurrentQueue<Call> Requests = new();
    internal int OauthRequests;
    internal bool FailTokenRefresh;
    internal (HttpStatusCode Status, object Body) Receipt;
    internal string GatewayUri = "wss://api.bot.qq.com/websocket/";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.Host != "api.bot.qq.com")
            throw new InvalidOperationException("Only QQ API requests are valid.");
        string path = request.RequestUri.AbsolutePath;
        if (path == "/gateway" && request.Method == HttpMethod.Get &&
            request.Headers.Authorization?.Scheme == "QQBot" && request.Headers.GetValues("X-Union-Appid").Single() == "11111111")
            return Reply(new { url = GatewayUri });
        if (request.Method != HttpMethod.Post)
            throw new InvalidOperationException("Only the gateway supports GET in this fixture.");
        using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
        if (path == "/app/getAppAccessToken")
        {
            int number = Interlocked.Increment(ref OauthRequests);
            if (body.RootElement.GetProperty("appId").GetString() != "11111111" ||
                body.RootElement.GetProperty("clientSecret").GetString() != "DG5g3B4j9X2KOErG" || request.Headers.Authorization != null)
                throw new InvalidOperationException("OAuth expects AppID and AppSecret JSON and no API authorization header.");
            if (FailTokenRefresh) return Reply(new { code = 100016 }, HttpStatusCode.OK);
            return Reply(new { access_token = "fixture-token-" + number, expires_in = number == 1 ? (object)120 : "120" });
        }

        if (request.Headers.Authorization?.Scheme != "QQBot") throw new InvalidOperationException("OpenAPI uses QQBot authentication.");
        string? token = request.Headers.Authorization.Parameter;
        string? app = request.Headers.GetValues("X-Union-Appid").SingleOrDefault();
        Requests.Enqueue(new(path, app, token, body.RootElement.Clone()));
        if (token == "fixture-token-1") return Reply(new { code = 401 }, HttpStatusCode.Unauthorized);
        if (path is "/v2/users/receipt-fixture/messages" or "/v2/users/upload-fixture/files") return Reply(Receipt.Body, Receipt.Status);
        return path.EndsWith("/files", StringComparison.Ordinal)
            ? Reply(new { file_info = "opaque-fixture-info" }) : Reply(new { id = "sent-fixture-message" });
    }

    private static HttpResponseMessage Reply(object payload, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = JsonContent.Create(payload) };
}
