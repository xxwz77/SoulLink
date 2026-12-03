using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using static SoulLink.Plugins.QqBot.QqTransport;

namespace SoulLink.Plugins.QqBot;

internal enum QqDestinationKind { Personal = 1, Group = 2 }

internal sealed record QqDestination(QqDestinationKind Kind, string OpenId)
{
    internal bool IsValid => Kind is (QqDestinationKind.Personal or QqDestinationKind.Group) && ValidOpenId(OpenId);
    internal string Label => Kind == QqDestinationKind.Group ? "QQ群" : "QQ 私聊";
}

internal sealed record QqBindingMatch(QqDestination Recipient, string MessageId, string? GroupMemberOpenId = null);

internal sealed class QqBindingAttempt(TimeSpan verificationTime, CancellationToken ct)
{
    private readonly TaskCompletionSource<QqBindingMatch> _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _issuedAt;
    private int _claimed;

    internal string Code { get; } = "SL-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    internal Task<QqBindingMatch> Received => _received.Task;

    internal void Start() => Volatile.Write(ref _issuedAt, Stopwatch.GetTimestamp());
    internal void Complete(QqBindingMatch match) => _received.TrySetResult(match);

    // Recognize binding IDs before command dispatch, including late and duplicate delivery.
    internal static bool TryClaimEvent(string? eventType, JsonElement data, QqBindingAttempt? attempt, out QqBindingMatch? claimed)
    {
        claimed = null;
        bool group = eventType is "GROUP_AT_MESSAGE_CREATE" or "GROUP_MESSAGE_CREATE";
        if ((!group && eventType != "C2C_MESSAGE_CREATE") || String(data, "content") is not { Length: <= 4096 } raw)
            return false;
        string text = raw.Trim();
        int end = group ? text.IndexOf('>') : -1;
        string? mentioned = LeadingMention(text, end);
        if (mentioned != null) text = text[(end + 1)..].Trim();
        if (text.Length != 35 || !text.StartsWith("SL-", StringComparison.Ordinal) ||
            text.AsSpan(3).IndexOfAnyExcept("0123456789abcdef") >= 0) return false;
        if (attempt?.Code != text) return true;

        var author = Member(data, "author");
        string? messageId = String(data, "id");
        if (author.ValueKind != JsonValueKind.Object || Member(author, "bot").ValueKind == JsonValueKind.True ||
            Int(data, "message_type") is { } type && type != 0 || !VisibleAscii(messageId, 512)) return true;

        string? sender = group ? String(author, "member_openid") : String(author, "user_openid") ?? String(author, "id");
        string? destination = group ? String(data, "group_openid") : sender;
        if (!ValidOpenId(sender) || !ValidOpenId(destination)) return true;
        if (group)
        {
            if (mentioned != null && (!ValidOpenId(mentioned) || mentioned.Equals("all", StringComparison.OrdinalIgnoreCase)))
                return true;
            // The platform directs the @ event to this bot. A full-group event needs a verified mention.
            var mentions = Member(data, "mentions");
            if ((eventType == "GROUP_MESSAGE_CREATE" || mentions.ValueKind == JsonValueKind.Array && mentions.GetArrayLength() > 0) &&
                !IsMentionOfThisBot(data, mentioned)) return true;
        }

        if (attempt.TryClaim())
            claimed = new(new(group ? QqDestinationKind.Group : QqDestinationKind.Personal, destination!), messageId!, group ? sender : null);
        return true;
    }

    private bool TryClaim()
    {
        long issuedAt = Volatile.Read(ref _issuedAt);
        return issuedAt != 0 && !ct.IsCancellationRequested && Stopwatch.GetElapsedTime(issuedAt) < verificationTime &&
            Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
    }
}

internal static class QqGateway
{
    private const int GroupAndC2CIntent = 1 << 25;
    private const int InteractionIntent = 1 << 26;
    private const int MaximumFrameBytes = 256 * 1024;

    internal sealed class Session
    {
        internal string? Id;
        internal long? Sequence;
        internal void Reset() { Id = null; Sequence = null; }
    }

    internal sealed class Disconnected(string message, int? closeCode = null, int? retryDelaySeconds = null)
        : InvalidOperationException(message)
    {
        internal int? CloseCode { get; } = closeCode;
        internal int? RetryDelaySeconds { get; } = retryDelaySeconds;
    }

    internal static async Task ListenAsync(WebSocket socket, string accessToken, Session session,
        Action onReady, Func<string?, JsonElement, bool> dispatch, CancellationToken ct, bool receiveInteractions = false)
    {
        var hello = await ReceiveAsync(socket, ct).ConfigureAwait(false);
        if (Int(hello, "op") != 10)
            throw new InvalidDataException("QQ 网关未完成握手。");
        int interval = Int(Member(hello, "d"), "heartbeat_interval") ?? 45_000;
        if (interval is < 100 or > 300_000)
            throw new InvalidDataException("QQ 网关心跳间隔无效。");

        string token = $"QQBot {accessToken}";
        bool authenticated = session.Id != null && session.Sequence.HasValue;
        if (authenticated)
            await SendAsync(socket, new { op = 6, d = new { token, session_id = session.Id, seq = session.Sequence } }, ct)
                .ConfigureAwait(false);
        else
            await SendAsync(socket, new { op = 2, d = new { token, intents = GroupAndC2CIntent | (receiveInteractions ? InteractionIntent : 0), shard = new[] { 0, 1 } } }, ct)
                .ConfigureAwait(false);

        bool awaitingHeartbeat = false;
        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var nextFrame = ReceiveAsync(socket, exchange.Token);
        var heartbeat = Task.Delay(interval, exchange.Token);
        try
        {
            while (true)
            {
                await Task.WhenAny(nextFrame, heartbeat).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (nextFrame.IsCompleted)
                {
                    var frame = await nextFrame.ConfigureAwait(false);
                    switch (Int(frame, "op"))
                    {
                        case 7: throw new Disconnected("QQ 网关要求重连（op 7）。");
                        case 9:
                            if (Member(frame, "d").ValueKind != JsonValueKind.True) session.Reset();
                            throw new Disconnected("QQ 网关返回无效会话（op 9）。", retryDelaySeconds: 3);
                        case 1:
                            await SendHeartbeatAsync().ConfigureAwait(false);
                            break;
                        case 11:
                            awaitingHeartbeat = false;
                            break;
                        case 0:
                            string? type = String(frame, "t");
                            var data = Member(frame, "d");
                            if (type == "READY")
                            {
                                session.Reset();
                                session.Id = String(data, "session_id");
                                authenticated = true;
                                onReady();
                            }
                            else if (type == "RESUMED" && authenticated)
                                onReady();
                            else if (authenticated && !dispatch(type, data))
                                throw new Disconnected("QQ 消息队列繁忙，重连后继续接收。");

                            if (authenticated && Member(frame, "s") is { ValueKind: JsonValueKind.Number } number &&
                                number.TryGetInt64(out long sequence) && sequence >= 0)
                                session.Sequence = sequence;
                            break;
                    }
                    nextFrame = ReceiveAsync(socket, exchange.Token);
                }
                if (heartbeat.IsCompleted)
                {
                    if (awaitingHeartbeat) throw new Disconnected("QQ 网关未确认心跳。");
                    await SendHeartbeatAsync().ConfigureAwait(false);
                    heartbeat = Task.Delay(interval, exchange.Token);
                }
            }
        }
        finally
        {
            await exchange.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(nextFrame, heartbeat).ConfigureAwait(false); }
            catch { /* Any protocol failure is already propagated by the exchange. */ }
        }

        async Task SendHeartbeatAsync()
        {
            await SendAsync(socket, new { op = 1, d = session.Sequence }, ct).ConfigureAwait(false);
            awaitingHeartbeat = true;
        }
    }

    private static async Task<JsonElement> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close)
            {
                int? code = (int?)socket.CloseStatus;
                throw new Disconnected(code.HasValue ? $"QQ 网关关闭连接（{code}）。" : "QQ 网关关闭连接。", code);
            }
            if (part.MessageType != WebSocketMessageType.Text || message.Length + part.Count > MaximumFrameBytes)
                throw new InvalidDataException("QQ 网关消息格式或大小无效。");
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) break;
        }
        using var document = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length), new JsonDocumentOptions { MaxDepth = 32 });
        return document.RootElement.Clone();
    }

    private static ValueTask SendAsync(WebSocket socket, object data, CancellationToken ct)
        => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(data).AsMemory(), WebSocketMessageType.Text, true, ct);
}
