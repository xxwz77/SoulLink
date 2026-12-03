using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SoulLink.Plugins.QqBot;

internal static class QqGatewayFixture
{
    internal static async Task CheckAsync(string appId, string secret)
    {
        CheckConfiguration();
        using var fixture = new QqApiFixture();
        using var http = new HttpClient(fixture, disposeHandler: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        var transport = new QqTransport(appId, secret, 0, (_, _, _, _) =>
            throw new InvalidOperationException("Notification-only mode must not dispatch commands."), _ => { }, http, () => now);
        string? previousChallenge = null;
        transport.Start();
        try
        {
            var personal = await BindAsync(QqDestinationKind.Personal, "personal", "fixture-user");
            var group = await BindAsync(QqDestinationKind.Group, "group-at", "fixture-group");
            await BindAsync(QqDestinationKind.Group, "group-all", "fixture-group-all", fullGroupEvent: true);
            Require(fixture.Requests.IsEmpty, "Binding uses the authenticated gateway without posting an outbound proof message.");
            await transport.SendTextAsync(personal, "private subscription", null, ct);
            await transport.SendTextAsync(group, "group subscription", null, ct);
            var sends = fixture.Requests.ToArray().TakeLast(2).ToArray();
            Require(sends[0].Path == "/v2/users/fixture-user/messages" && sends[1].Path == "/v2/groups/fixture-group/messages" &&
                sends.All(s => s.Body.GetProperty("msg_type").GetInt32() == 0 && !s.Body.TryGetProperty("msg_id", out _) &&
                    !s.Body.TryGetProperty("msg_seq", out _)), "Proactive notices use the exact private and group API routes.");
            int noticeRequests = fixture.Requests.Count;
            await ExpectAsync<ArgumentException>(() => transport.SendTextAsync(new QqDestination(QqDestinationKind.Group, "../fixture"),"unsafe",null,ct));

            fixture.GatewayUri = "wss://api.bot.qq.com.foreign.test/websocket/";
            bool unexpectedConnect = false;
            await ExpectAsync<InvalidDataException>(() => transport.BindAsync(QqDestinationKind.Group, _ => { }, ct, (_, _) =>
            {
                unexpectedConnect = true;
                throw new InvalidOperationException();
            }));
            Require(!unexpectedConnect, "A gateway response cannot redirect bot credentials to another host.");
            fixture.GatewayUri = "wss://api.bot.qq.com/websocket/";

            var rejected = new FakeSocket();
            rejected.Queue(new { op = 10 });
            rejected.Queue(new { op = 9 });
            bool prematureChallenge = false;
            await ExpectAsync<InvalidOperationException>(() => transport.BindAsync(QqDestinationKind.Personal, _ => prematureChallenge = true,
                ct, (_, _) => Task.FromResult<WebSocket>(rejected)));
            Require(rejected.Disposed && !prematureChallenge, "Invalid gateway credentials stop the socket, with no challenge.");

            var expired = new FakeSocket();
            expired.Queue(new { op = 10 });
            expired.Queue(new { op = 0, t = "READY", s = 1 });
            await ExpectAsync<TimeoutException>(() => transport.BindAsync(QqDestinationKind.Group, code =>
            {
                Thread.Sleep(80);
                expired.Queue(GroupBindingEvent(code));
            }, ct,
                (_, _) => Task.FromResult<WebSocket>(expired), TimeSpan.FromMilliseconds(35)));
            Require(expired.Disposed && fixture.Requests.Count == noticeRequests, "A valid code received after its deadline cannot bind or send a message.");

            var canceled = new FakeSocket();
            canceled.Queue(new { op = 10 });
            canceled.Queue(new { op = 0, t = "READY", s = 1 });
            using (var request = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                await ExpectAsync<OperationCanceledException>(() => transport.BindAsync(QqDestinationKind.Group, code =>
                {
                    request.Cancel();
                    canceled.Queue(GroupBindingEvent(code));
                }, request.Token, (_, _) => Task.FromResult<WebSocket>(canceled)));
            }
            Require(canceled.Disposed && fixture.Requests.Count == noticeRequests, "A canceled binding ignores a subsequent valid code and closes the socket.");

            var stopped = new FakeSocket();
            stopped.Queue(new { op = 10 });
            stopped.Queue(new { op = 0, t = "READY", s = 1 });
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = transport.BindAsync(QqDestinationKind.Group, _ => waiting.TrySetResult(), ct,
                (_, _) => Task.FromResult<WebSocket>(stopped));
            await waiting.Task.WaitAsync(ct);
            await transport.StopAsync();
            await ExpectAsync<OperationCanceledException>(() => pending);
            Require(stopped.Disposed, "Module shutdown cancels and closes the temporary socket.");
            await ExpectAsync<InvalidOperationException>(() => transport.SendTextAsync(group, "stopped", null, ct));
        }
        finally { await transport.StopAsync(); }
        Console.WriteLine("QQ gateway passed fixture tests for single-message recipient binding, replay, expiry, cancellation, and shutdown.");

        static object GroupBindingEvent(string content) => new
        {
            op = 0, t = "GROUP_AT_MESSAGE_CREATE", s = 2,
            d = new { id = "late-group-event", author = new { member_openid = "fixture-sender" }, group_openid = "fixture-group", content },
        };

        async Task<QqDestination> BindAsync(QqDestinationKind kind, string name, string recipient, bool fullGroupEvent = false)
        {
            var socket = new FakeSocket();
            var showCode = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var binding = transport.BindAsync(kind, code => showCode.SetResult(code), ct, (address, _) =>
            {
                Require(address.AbsoluteUri == fixture.GatewayUri, "Gateway requested over the production QQ HTTPS API.");
                return Task.FromResult<WebSocket>(socket);
            });
            socket.Queue(new { op = 10, d = new { heartbeat_interval = 120 } }, fragmented: true);
            var identify = await socket.Outbound.Reader.ReadAsync(ct);
            Require(identify.GetProperty("op").GetInt32() == 2 && identify.GetProperty("d").GetProperty("intents").GetInt32() == 1 << 25 &&
                identify.GetProperty("d").GetProperty("token").GetString()!.StartsWith("QQBot fixture-token-", StringComparison.Ordinal),
                "Identify contains the minimal group/C2C intent and authenticated token.");
            Require(!showCode.Task.IsCompleted, "Challenge remains hidden until READY.");
            socket.Queue(new { op = 0, t = "READY", s = 42 });
            var code = await showCode.Task.WaitAsync(ct);
            Require(code.Length == 35 && code.StartsWith("SL-", StringComparison.Ordinal) &&
                code[3..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && code != previousChallenge,
                "Every session gets a new 128-bit copyable challenge.");
            var heartbeat = await socket.Outbound.Reader.ReadAsync(ct);
            Require(heartbeat.GetProperty("op").GetInt32() == 1 && heartbeat.GetProperty("d").GetInt64() == 42,
                "Gateway heartbeat carries the latest sequence from READY.");

            socket.Queue(new { op = 0, t = "FRIEND_ADD", s = 43, d = new { openid = "unexpected" } });
            socket.Queue(new { op = 0, t = "GROUP_ADD_ROBOT", s = 44, d = new { group_openid = "unexpected" } });
            socket.Queue(new { op = 0, t = "C2C_MESSAGE_CREATE", s = 45,
                d = new { id = "prefix-not-exact", author = new { user_openid = "unexpected" }, content = "see " + code } });
            socket.Queue(new { op = 0, t = "GROUP_AT_MESSAGE_CREATE", s = 46,
                d = new { id = "bot-sender", author = new { bot = true }, group_openid = "unexpected", content = code } });
            if (previousChallenge != null) socket.Queue(GroupBindingEvent(previousChallenge));
            previousChallenge = code;
            if (kind == QqDestinationKind.Personal)
            {
                socket.Queue(new { op = 0, t = "GROUP_AT_MESSAGE_CREATE", s = 47,
                    d = new { id = "wrong-type", author = new { member_openid = "unexpected" }, group_openid = "unexpected", content = code } });
                socket.Queue(new { op = 0, t = "C2C_MESSAGE_CREATE", s = 48,
                    d = new { id = name + "-event", author = new { user_openid = recipient }, content = " " + code + " " } });
            }
            else
            {
                socket.Queue(new { op = 0, t = "C2C_MESSAGE_CREATE", s = 47,
                    d = new { id = "wrong-type", author = new { user_openid = "unexpected" }, content = code } });
                socket.Queue(new { op = 0, t = "GROUP_MESSAGE_CREATE", s = 48, d = new
                {
                    id = "no-mention", author = new { member_openid = "fixture-sender" }, group_openid = "unexpected",
                    content = code, mentions = Array.Empty<object>()
                } });
                socket.Queue(new { op = 0, t = "GROUP_AT_MESSAGE_CREATE", s = 48,
                    d = new { id = "invalid-openid", author = new { member_openid = "fixture-sender" }, group_openid = "../unexpected", content = code } });
                socket.Queue(new { op = 0, t = fullGroupEvent ? "GROUP_MESSAGE_CREATE" : "GROUP_AT_MESSAGE_CREATE", s = 49, d = new
                {
                    id = name + "-event", author = new { member_openid = "fixture-sender" }, group_openid = recipient,
                    content = "<@fixture-bot> " + code,
                    mentions = new[] { new { member_openid = "fixture-bot", is_you = true } }
                } });
            }
            var destination = await binding.WaitAsync(ct);
            Require(socket.Disposed && destination == new QqDestination(kind, recipient) && fixture.Requests.IsEmpty,
                "The exact current challenge verifies only its selected destination type and closes the socket without a reply.");
            return destination;
        }
    }

    private static void CheckConfiguration()
    {
        var legacy = JsonSerializer.Deserialize<BotConfig>("""
            {"AppId":"11111111","Secret":"encrypted-fixture-secret","Port":18450,
             "Grants":[{"OpenId":"legacy-person","TargetId":"fixture-account","TargetUser":"fixture-user","Permissions":31}]}
            """)!;
        Require(legacy.ReceivesCommands && legacy.Port == 18450 && legacy.Bindings.Length == 0 &&
            legacy.Grants.Single().Permissions.HasFlag(BotPermission.Rdp), "Existing webhook configurations retain their port and grants.");
        var group = new NotificationBinding(new(QqDestinationKind.Group,"group-id"),"");
        var personal = new NotificationBinding(new(QqDestinationKind.Personal,"personal-id"),"fixture-user");
        var updated = legacy with { WebhookEnabled = false, Notifications = [group,personal] };
        var roundtrip = JsonSerializer.Deserialize<BotConfig>(JsonSerializer.Serialize(updated))!;
        Require(!roundtrip.ReceivesCommands && roundtrip.Grants.SequenceEqual(legacy.Grants) && roundtrip.Bindings.SequenceEqual([group,personal]),
            "Notification bindings are persisted separately and do not change saved interactive grants.");
        Require(group.Matches("") && group.Matches("another-account") && personal.Matches("FIXTURE-USER") && !personal.Matches(""),
            "An empty filter includes profile-wide events while named filters match only that Windows account.");
    }

    private static void Require(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private sealed class FakeSocket : WebSocket
    {
        private readonly Channel<(byte[] Bytes, bool End)> _inbound = Channel.CreateUnbounded<(byte[], bool)>();
        internal readonly Channel<JsonElement> Outbound = Channel.CreateUnbounded<JsonElement>();
        internal bool Disposed;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override void Abort() => Dispose();
        public override void Dispose() => Disposed = true;
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        internal void Queue(object payload, bool fragmented = false)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            if (!fragmented) _inbound.Writer.TryWrite((bytes, true));
            else
            {
                _inbound.Writer.TryWrite((bytes[..10], false));
                _inbound.Writer.TryWrite((bytes[10..], true));
            }
        }
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            var frame = await _inbound.Reader.ReadAsync(ct);
            frame.Bytes.CopyTo(buffer.AsSpan());
            return new(frame.Bytes.Length, WebSocketMessageType.Text, frame.End);
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            using var payload = JsonDocument.Parse(buffer.AsMemory());
            Outbound.Writer.TryWrite(payload.RootElement.Clone());
            return Task.CompletedTask;
        }
    }
}
