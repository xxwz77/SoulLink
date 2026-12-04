using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SoulLink.Plugins.QqBot;

internal static class QqGatewayFixture
{
    internal static async Task CheckConcurrentCallbackAsync(QqTransport transport,
        Func<object, Task<HttpResponseMessage>> callback, CancellationToken ct)
    {
        var socket = new FakeSocket();
        string code = "";
        var pending = transport.BindAsync(value => code = value, ct, (_, _) => Task.FromResult<WebSocket>(socket));
        socket.Queue(new { op = 10 });
        await socket.Outbound.Reader.ReadAsync(ct);
        socket.Queue(new { op = 0, t = "READY", s = 1 });
        var duplicate = new
        {
            op = 0, t = "GROUP_AT_MESSAGE_CREATE", s = 2,
            d = new { id = "simultaneous-claim", group_openid = "fixture-race-group", author = new { member_openid = "member" }, content = code }
        };
        var webhook = callback(duplicate);
        socket.Queue(duplicate);
        using var ack = await webhook.WaitAsync(ct);
        Require(ack.IsSuccessStatusCode && await pending == new QqBindingMatch(new(QqDestinationKind.Group, "fixture-race-group"), "simultaneous-claim", "member") &&
            socket.Disposed, "Simultaneous delivery reuses the same binding result and acknowledges the webhook.");
    }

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
            await ExpectAsync<InvalidOperationException>(() => transport.BindAsync(_ => { }, ct, (_, _) =>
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
            await ExpectAsync<InvalidOperationException>(() => transport.BindAsync(_ => prematureChallenge = true,
                ct, (_, _) => Task.FromResult<WebSocket>(rejected)));
            Require(rejected.Disposed && !prematureChallenge, "Invalid gateway credentials stop the socket, with no challenge.");

            var expired = new FakeSocket();
            expired.Queue(new { op = 10 });
            expired.Queue(new { op = 0, t = "READY", s = 1 });
            await ExpectAsync<TimeoutException>(() => transport.BindAsync(code =>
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
                await ExpectAsync<OperationCanceledException>(() => transport.BindAsync(code =>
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
            var pending = transport.BindAsync(_ => waiting.TrySetResult(), ct,
                (_, _) => Task.FromResult<WebSocket>(stopped));
            await waiting.Task.WaitAsync(ct);
            await transport.StopAsync();
            await ExpectAsync<OperationCanceledException>(() => pending);
            Require(stopped.Disposed, "Module shutdown cancels and closes the temporary socket.");
            await ExpectAsync<InvalidOperationException>(() => transport.SendTextAsync(group, "stopped", null, ct));
        }
        finally { await transport.StopAsync(); }
        await CheckPersistentAsync(appId, secret);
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
            var binding = transport.BindAsync(code => showCode.SetResult(code), ct, (address, _) =>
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
            socket.Queue(new { op = 0, t = "AT_MESSAGE_CREATE", s = 47,
                d = new { id = "wrong-scene", author = new { user_openid = "unexpected" }, content = code } });
            socket.Queue(new { op = 0, t = "GROUP_MESSAGE_CREATE", s = 48, d = new
            {
                id = "no-mention", author = new { member_openid = "fixture-sender" }, group_openid = "unexpected",
                content = code, mentions = Array.Empty<object>()
            } });
            socket.Queue(new { op = 0, t = "GROUP_AT_MESSAGE_CREATE", s = 49,
                d = new { id = "invalid-openid", author = new { member_openid = "fixture-sender" }, group_openid = "../unexpected", content = code } });
            socket.Queue(new { op = 0, t = "GROUP_MESSAGE_CREATE", s = 50, d = new
            {
                id = "wrong-mention", author = new { member_openid = "fixture-sender" }, group_openid = "unexpected",
                content = "<@another-bot> " + code, mentions = new[] { new { member_openid = "fixture-bot", is_you = true } }
            } });
            if (kind == QqDestinationKind.Personal)
            {
                socket.Queue(new { op = 0, t = "C2C_MESSAGE_CREATE", s = 48,
                    d = new { id = name + "-event", author = new { user_openid = recipient }, content = " " + code + " " } });
            }
            else if (fullGroupEvent)
            {
                socket.Queue(new { op = 0, t = "GROUP_MESSAGE_CREATE", s = 51, d = new
                {
                    id = name + "-event", author = new { member_openid = "fixture-sender" }, group_openid = recipient,
                    content = "<qqbot-at-user id=\"fixture-bot\" /> " + code,
                    mentions = new[] { new { member_openid = "fixture-bot", is_you = true, scope = "single" } }
                } });
            }
            else
            {
                socket.Queue(new { op = 0, t = "GROUP_AT_MESSAGE_CREATE", s = 51, d = new
                {
                    id = name + "-event", author = new { member_openid = "fixture-sender" }, group_openid = recipient,
                    content = code
                } });
            }
            socket.Queue(GroupBindingEvent(code));
            var match = await binding.WaitAsync(ct);
            Require(socket.Disposed && match == new QqBindingMatch(new(kind, recipient), name + "-event",
                kind == QqDestinationKind.Group ? "fixture-sender" : null) && fixture.Requests.IsEmpty,
                "The first qualified message binds its own destination type and closes the socket without a reply.");
            return match.Recipient;
        }
    }

    private static async Task CheckPersistentAsync(string appId, string secret)
    {
        using var fixture = new QqApiFixture { GatewayUri = "wss://sandbox.api.sgroup.qq.com/websocket/" };
        using var http = new HttpClient(fixture, disposeHandler: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var first = new FakeSocket();
        var next = new FakeSocket();
        var dispatches = Channel.CreateUnbounded<(string User, string Text, string Id)>();
        var groupDispatches = Channel.CreateUnbounded<(QqGroupSender Sender, string Text, string Id)>();
        var statusUpdates = Channel.CreateUnbounded<string>();
        var history = new ConcurrentQueue<string>();
        int connections = 0;
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();

        var transport = new QqTransport(appId, secret, port, (user, text, id, _) =>
        {
            dispatches.Writer.TryWrite((user, text, id));
            return Task.CompletedTask;
        }, _ => { }, http, onGroupMessage: (sender, text, id, _) =>
        {
            groupDispatches.Writer.TryWrite((sender, text, id));
            return Task.CompletedTask;
        }, acceptGroupMessage: (_, text) => QqCommandText.IsPublicRequest(text), gatewayStatus: status =>
        {
            history.Enqueue(status);
            statusUpdates.Writer.TryWrite(status);
        });
        transport.Start(receiveGateway: true, connectGateway: (address, _) =>
        {
            Require(address.IdnHost == "sandbox.api.sgroup.qq.com", "The exact official sandbox gateway is allowed.");
            return Task.FromResult<WebSocket>(Interlocked.Increment(ref connections) == 1 ? first : next);
        });
        try
        {
            var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var binding = transport.BindAsync(code => shown.SetResult(code), ct);
            first.Queue(new { op = 10 });
            var identify = await first.Outbound.Reader.ReadAsync(ct);
            Require(identify.GetProperty("op").GetInt32() == 2 && !shown.Task.IsCompleted && connections == 1,
                "A local listener alone does not show an ID and binding reuses the existing WebSocket.");
            first.Queue(PrivateMessage(10, "unidentified", "我的ID"));
            first.Queue(new { op = 0, t = "READY", s = 11, d = new { session_id = "fixture-session" } });
            string challenge = await shown.Task.WaitAsync(ct);
            first.Queue(new { op = 0, t = "C2C_MESSAGE_CREATE", id = "envelope-only", s = 12,
                d = new { author = new { user_openid = "member" }, content = challenge } });
            first.Queue(PrivateMessage(13, "inbound-binding-message", challenge));
            first.Queue(PrivateMessage(14, "private-identity", "我的ID"));
            Require(await binding.WaitAsync(ct) == new QqBindingMatch(new(QqDestinationKind.Personal, "member"), "inbound-binding-message") &&
                !first.Disposed, "The authenticated event binds C2C with d.id and leaves the ordinary gateway running.");
            Require(await dispatches.Reader.ReadAsync(ct) == ("member", "我的ID", "private-identity"),
                "An ordinary C2C command still arrives on the same gateway after binding.");

            first.Queue(new { op = 7 });
            next.Queue(new { op = 10 });
            var resume = await next.Outbound.Reader.ReadAsync(ct);
            Require(resume.GetProperty("op").GetInt32() == 6 &&
                resume.GetProperty("d").GetProperty("session_id").GetString() == "fixture-session" &&
                resume.GetProperty("d").GetProperty("seq").GetInt64() == 14 && first.Disposed,
                "A new WebSocket resumes the last accepted dispatch after a reconnect.");
            next.Queue(PrivateMessage(14, "private-identity", "我的ID"));
            next.Queue(PrivateMessage(15, "while-reconnecting", "我的ID"));
            next.Queue(new { op = 0, t = "RESUMED", s = 16 });
            Require(await dispatches.Reader.ReadAsync(ct) == ("member", "我的ID", "while-reconnecting"),
                "Replayed duplicates are suppressed and a missed event before RESUMED is delivered.");

            next.Queue(GroupMessage(17, "group-identity", fullGroup: true, "我的ID"));
            next.Queue(GroupMessage(18, "group-identity", fullGroup: false, "我的ID"));
            next.Queue(GroupMessage(19, "next-group-identity", fullGroup: false, "我的ID"));
            var groupSender = new QqGroupSender("fixture-unbound-group", "fixture-group-member");
            Require(await groupDispatches.Reader.ReadAsync(ct) == (groupSender, "我的ID", "group-identity") &&
                await groupDispatches.Reader.ReadAsync(ct) == (groupSender, "我的ID", "next-group-identity"),
                "Gateway group identity preserves the group and member OpenIDs and the original message ID, with cross-envelope replay suppressed.");

            next.Queue(PrivateMessage(20, "private-menu", "菜单"));
            next.Queue(GroupMessage(21, "group-menu", fullGroup: true, "／菜单"));
            next.Queue(GroupMessage(22, "group-menu", fullGroup: false, "／菜单"));
            next.Queue(GroupMessage(23, "group-help", fullGroup: false, "帮助"));
            Require(await dispatches.Reader.ReadAsync(ct) == ("member", "菜单", "private-menu") &&
                await groupDispatches.Reader.ReadAsync(ct) == (groupSender, "／菜单", "group-menu") &&
                await groupDispatches.Reader.ReadAsync(ct) == (groupSender, "帮助", "group-help"),
                "Gateway menu requests keep the original d.id, strip bot mentions and ignore dual-delivery duplicates.");

            next.QueueClose(4914);
            while (!(await statusUpdates.Reader.ReadAsync(ct)).Contains("4914", StringComparison.Ordinal)) { }
            await transport.StopAsync().WaitAsync(ct);
            Require(next.Disposed && connections == 2 && history.Any(text => text.Contains("已连接")) &&
                history.Any(text => text.Contains("离线")) && !history.Any(text => text.Contains(challenge) || text.Contains(secret)),
                "A fatal close stops retrying and reports safe connection diagnostics.");
        }
        finally { await transport.StopAsync(); }

        static object PrivateMessage(long sequence, string id, string content) => new
        {
            op = 0, t = "C2C_MESSAGE_CREATE", id = "envelope-" + id, s = sequence,
            d = new { id, author = new { user_openid = "member" }, content }
        };

        static object GroupMessage(long sequence, string id, bool fullGroup, string text) => new
        {
            op = 0, t = fullGroup ? "GROUP_MESSAGE_CREATE" : "GROUP_AT_MESSAGE_CREATE",
            id = "envelope-" + sequence, s = sequence,
            d = new
            {
                id, group_openid = "fixture-unbound-group", group_id = "different-group-id",
                author = new { member_openid = "fixture-group-member", id = "different-author-id" },
                content = fullGroup ? "<qqbot-at-user id=\"fixture-bot\" /> " + text : "<@fixture-bot> " + text,
                mentions = new[] { new { member_openid = "fixture-bot", is_you = true, scope = "single" } },
                message_scene = new { ext = new[] { $"msg_idx={sequence}" } }
            }
        };
    }

    private static void CheckConfiguration()
    {
        var legacy = JsonSerializer.Deserialize<BotConfig>("""
            {"AppId":"11111111","Secret":"encrypted-fixture-secret","Port":18450,
             "Grants":[{"OpenId":"legacy-person","TargetId":"fixture-account","TargetUser":"fixture-user","Permissions":31}]}
            """)!;
        Require(legacy.ReceivesCommands && legacy.Port == 18450 && legacy.Bindings.Length == 0 &&
            legacy.PrivateManagers == null && legacy.GroupManagers == null &&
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
        private readonly Channel<(byte[] Bytes, bool End, int? CloseCode)> _inbound = Channel.CreateUnbounded<(byte[], bool, int?)>();
        internal readonly Channel<JsonElement> Outbound = Channel.CreateUnbounded<JsonElement>();
        internal bool Disposed;
        private WebSocketCloseStatus? _closeStatus;
        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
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
            if (!fragmented) _inbound.Writer.TryWrite((bytes, true, null));
            else
            {
                _inbound.Writer.TryWrite((bytes[..10], false, null));
                _inbound.Writer.TryWrite((bytes[10..], true, null));
            }
        }
        internal void QueueClose(int code) => _inbound.Writer.TryWrite(([], true, code));
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            var frame = await _inbound.Reader.ReadAsync(ct);
            if (frame.CloseCode is { } code)
            {
                _closeStatus = (WebSocketCloseStatus)code;
                return new(0, WebSocketMessageType.Close, true, _closeStatus, null);
            }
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
