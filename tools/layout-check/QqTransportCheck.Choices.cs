using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using SoulLink.Plugins.QqBot;

internal sealed class QqChoiceFixture : HttpMessageHandler
{
    private readonly List<JsonElement> _messages = [];
    private int _richError;
    private HttpStatusCode _richStatus = HttpStatusCode.BadRequest;
    private string? _interactionAck;

    internal static async Task CheckAsync(string appId, string secret)
    {
        using var fixture = new QqChoiceFixture();
        using var http = new HttpClient(fixture, disposeHandler: false);
        var now = DateTimeOffset.UtcNow;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clicked = new TaskCompletionSource<(string User, string Command, string EventId)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new QqTransport(appId, secret, 0, (_, _, _, _) => Task.CompletedTask, _ => { }, http, () => now,
            gatewayStatus: state => { if (state.StartsWith("QQ 网关已连接")) ready.TrySetResult(); },
            onInteraction: (user, command, id, _) => { clicked.TrySetResult((user, command, id)); return Task.CompletedTask; });
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        using var tcpPeer = await listener.AcceptTcpClientAsync(ct);
        using var socket = WebSocket.CreateFromStream(client.GetStream(), false, null, Timeout.InfiniteTimeSpan);
        using var server = WebSocket.CreateFromStream(tcpPeer.GetStream(), true, null, Timeout.InfiniteTimeSpan);
        transport.Start(receiveGateway: true, connectGateway: (_, _) => Task.FromResult(socket));
        await Frame(new { op = 10, d = new { heartbeat_interval = 90_000 } });
        byte[] identify = new byte[4096];
        var greeting = await server.ReceiveAsync(identify.AsMemory(), ct);
        using var packet = JsonDocument.Parse(identify.AsMemory(0, greeting.Count));
        Require((packet.RootElement.GetProperty("d").GetProperty("intents").GetInt32() & (1 << 26)) != 0,
            "The QQ gateway subscribes to native interaction callbacks.");
        await Frame(new { op = 0, t = "READY", s = 1, d = new { session_id = "native-keyboard-fixture" } });
        await ready.Task.WaitAsync(ct);
        await Frame(new { op = 0, t = "INTERACTION_CREATE", s = 2, d = new { id = "restart-event", type = 11, scene = "c2c", chat_type = 2,
            user_openid = "private-fixture", data = new { type = 11, resolved = new { button_data = "确认重启 fixture-token" } } } });
        Require(await clicked.Task.WaitAsync(ct) == ("private-fixture", "确认重启 fixture-token", "restart-event") &&
            fixture._interactionAck == "restart-event", "A QQ restart-confirmation click is acknowledged and dispatched to its original private owner.");

        QqTransport.ChoiceButton[][] rows = [[new("山客", "会话按钮 59112A7F.1")], [new("下一页", "会话翻页 59112A7F")]];
        await transport.SendPrivateChoicesAsync("private-fixture", "甲 [链接](https://example.test/)", "message-one", rows, ct, () => true);
        var rich = fixture._messages.Single();
        var button = rich.GetProperty("keyboard").GetProperty("content").GetProperty("rows")[0].GetProperty("buttons")[0];
        var action = button.GetProperty("action");
        Require(rich.GetProperty("msg_type").GetInt32() == 2 && rich.GetProperty("msg_id").GetString() == "message-one"
            && button.GetProperty("render_data").GetProperty("label").GetString() == "山客"
            && action.GetProperty("type").GetInt32() == 1 && !action.TryGetProperty("enter", out _)
            && !action.TryGetProperty("reply", out _) && action.GetProperty("data").GetString() == "会话按钮 59112A7F.1"
            && !rich.GetProperty("markdown").GetProperty("content").GetString()!.Contains("https://"),
            "QQ C2C native action buttons return opaque choices without reflecting command strings in chat.");
        fixture._richError = 40034090;
        await transport.SendPrivateChoicesAsync("private-fixture", "点击会话", "message-two", rows, ct, () => true,
            fallbackText: "1. 山客 · 在线。回复编号即可选中。");
        Require(fixture._messages.Skip(1).Select(body => body.GetProperty("msg_type").GetInt32()).SequenceEqual([2, 0])
            && fixture._messages.Skip(1).All(body => body.GetProperty("msg_id").GetString() == "message-two")
            && fixture._messages.Last().GetProperty("content").GetString() == "1. 山客 · 在线。回复编号即可选中。",
            "An explicit Markdown rejection falls back once to the same private reply ID.");
        await transport.SendPrivateChoicesAsync("private-fixture", "bot permission cached", "message-three", rows, ct, () => true);
        Require(fixture._messages.Count == 4 && fixture._messages.Last().GetProperty("msg_type").GetInt32() == 0,
            "A known permission denial temporarily avoids another rejected request.");
        now = now.AddHours(2);
        fixture._richError = 304103;
        fixture._richStatus = HttpStatusCode.InternalServerError;
        try
        {
            await transport.SendPrivateChoicesAsync("private-fixture", "must not double reply", "message-four", rows, ct, () => true);
            throw new InvalidOperationException("Expected QQ rejection.");
        }
        catch (HttpRequestException) { }
        Require(fixture._messages.Count == 5 && fixture._messages.Last().GetProperty("msg_type").GetInt32() == 2,
            "An unrelated or ambiguous failure is never sent twice.");
        await transport.StopAsync();
        var textOnly = new QqTransport(appId, secret, 0, (_, _, _, _) => Task.CompletedTask, _ => { }, http);
        textOnly.Start();
        await textOnly.SendPrivateChoicesAsync("private-fixture", "按按钮", "message-no-gateway", rows, ct, () => true,
            fallbackText: "回复编号");
        Require(fixture._messages.Count == 6 && fixture._messages.Last().GetProperty("content").GetString() == "回复编号",
            "Without a live callback-capable gateway only the text fallback is sent.");
        await textOnly.StopAsync();
        Console.WriteLine("QQ keyboard wire protocol and explicit permission downgrade passed.");

        Task Frame(object payload) => server.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload).AsMemory(),
            WebSocketMessageType.Text, true, ct).AsTask();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { Scheme: "https", Host: "api.bot.qq.com" } uri)
            throw new InvalidOperationException("Unexpected QQ destination.");
        if (uri.AbsolutePath == "/gateway" && request.Method == HttpMethod.Get)
            return Reply(new { url = "wss://api.bot.qq.com/fixture" });
        if (uri.AbsolutePath == "/interactions/restart-event" && request.Method == HttpMethod.Put)
        {
            using var ack = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            Require(ack.RootElement.GetProperty("code").GetInt32() == 0, "Confirm the QQ interaction acknowledgement code.");
            _interactionAck = "restart-event";
            return new(HttpStatusCode.NoContent);
        }
        if (request.Method != HttpMethod.Post) throw new InvalidOperationException("Unexpected QQ request method.");
        if (uri.AbsolutePath == "/app/getAppAccessToken")
            return Reply(new { access_token = "fixture-choices", expires_in = 3600 });
        Require(uri.AbsolutePath == "/v2/users/private-fixture/messages", "Private choices use only the C2C reply endpoint.");
        using var document = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
        var message = document.RootElement.Clone();
        _messages.Add(message);
        return message.GetProperty("msg_type").GetInt32() == 2 && _richError != 0
            ? Reply(new { code = _richError }, _richStatus)
            : Reply(new { id = "fixture-message" });
    }

    private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
