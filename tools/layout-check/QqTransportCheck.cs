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
}, status.Enqueue, api, () => fixedTime);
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
    using var inQueue = await Callback(Message("queued", "index", "finish before update"));
    Require(inProgress.IsSuccessStatusCode && inQueue.IsSuccessStatusCode && !transport.TrySuspendForUpdate(),
        "An update cannot suspend a transport that has running and queued commands.");
    releaseDrain.TrySetResult();
    await WaitFor(transport.TrySuspendForUpdate);
    Require(delivered.Any(item => item.Id == "queued"), "A successful suspension waits for the entire queue.");
    using var paused = await Callback(Message("retry", "index", "retry after rollback"));
    using var known = await Callback(Message("queued", "index", "finish before update"));
    Require(paused.StatusCode == HttpStatusCode.ServiceUnavailable && known.IsSuccessStatusCode,
        "Suspension gives new events a retryable error and still acknowledges known deliveries.");
    transport.ResumeAfterFailedUpdate();
    using var replay = await Callback(Message("retry", "index", "retry after rollback"));
    await WaitFor(() => delivered.Any(item => item.Id == "retry"));
    Require(replay.IsSuccessStatusCode && delivered.Count(item => item.Id == "queued") == 1,
        "Rollback accepts a previously rejected retry without repeating a known delivery.");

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
        return path.EndsWith("/files", StringComparison.Ordinal)
            ? Reply(new { file_info = "opaque-fixture-info" }) : Reply(new { id = "sent-fixture-message" });
    }

    private static HttpResponseMessage Reply(object payload, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = JsonContent.Create(payload) };
}
