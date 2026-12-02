using System.Globalization;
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

internal sealed class QqBindingProof
{
    private readonly QqDestination _destination;
    private readonly DateTimeOffset _expires;
    private int _confirmed;

    private QqBindingProof(QqDestination destination, string code, DateTimeOffset expires)
    {
        _destination = destination;
        _expires = expires;
        Code = code;
    }

    internal string Code { get; }
    internal static QqBindingProof Create(QqBindingMatch match, DateTimeOffset now)
    {
        string code;
        do { code = NewCode(); } while (code == match.Challenge);
        return new(match.Destination, code, now.AddMinutes(2));
    }
    internal static string NewCode() => RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
    internal bool IsExpired(DateTimeOffset now) => now >= _expires;
    internal QqDestination? Confirm(string value, DateTimeOffset now) => !IsExpired(now) && value == Code &&
        Interlocked.Exchange(ref _confirmed, 1) == 0 ? _destination : null;
}

internal sealed record QqBindingMatch(QqDestination Destination, string MessageId, string Challenge);

internal static class QqGateway
{
    private const int GroupAndC2CIntent = 1 << 25;
    private const int MaximumFrameBytes = 256 * 1024;

    internal static async Task<QqBindingMatch> WaitForBindingAsync(WebSocket socket, string accessToken,
        QqDestinationKind kind, Action<string> showCode, CancellationToken ct)
    {
        var hello = await ReceiveAsync(socket, ct).ConfigureAwait(false);
        if (Int(hello, "op") != 10)
            throw new InvalidDataException("QQ 网关未完成握手。");
        int interval = Int(Member(hello, "d"), "heartbeat_interval") ?? 45_000;
        if (interval is < 100 or > 300_000)
            throw new InvalidDataException("QQ 网关心跳间隔无效。");

        await SendAsync(socket, new { op = 2, d = new { token = $"QQBot {accessToken}", intents = GroupAndC2CIntent, shard = new[] { 0, 1 } } }, ct)
            .ConfigureAwait(false);
        string? code = null;
        long? sequence = null;
        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var nextFrame = ReceiveAsync(socket, exchange.Token);
        var heartbeat = Task.Delay(interval, exchange.Token);
        try
        {
            while (true)
            {
                await Task.WhenAny(nextFrame, heartbeat).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (heartbeat.IsCompleted)
                {
                    await SendAsync(socket, new { op = 1, d = sequence }, ct).ConfigureAwait(false);
                    heartbeat = Task.Delay(interval, exchange.Token);
                }
                if (!nextFrame.IsCompleted) continue;

                var frame = await nextFrame.ConfigureAwait(false);
                switch (Int(frame, "op"))
                {
                    case 7: throw new InvalidOperationException("QQ 网关要求重连，请重新开始绑定。");
                    case 9: throw new InvalidOperationException("QQ 网关鉴权失败，请检查 AppID、AppSecret 与单聊、群聊事件权限。");
                    case 1: await SendAsync(socket, new { op = 1, d = sequence }, ct).ConfigureAwait(false); break;
                    case 0:
                        if (Member(frame, "s") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out long s))
                            sequence = s;
                        string? type = String(frame, "t");
                        if (code == null && type == "READY")
                        {
                            code = QqBindingProof.NewCode();
                            showCode(code);
                        }
                        else if (code != null && Match(kind, type, Member(frame, "d"), code) is { } match)
                        {
                            ct.ThrowIfCancellationRequested();
                            return match;
                        }
                        break;
                }
                nextFrame = ReceiveAsync(socket, exchange.Token);
            }
        }
        finally
        {
            await exchange.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(nextFrame, heartbeat).ConfigureAwait(false); }
            catch { /* Any protocol failure is already propagated by the exchange. */ }
        }
    }

    internal static QqBindingMatch? Match(QqDestinationKind kind, string? type, JsonElement data, string code)
    {
        var author = Member(data, "author");
        if (author.ValueKind != JsonValueKind.Object || Member(author, "bot").ValueKind == JsonValueKind.True ||
            Int(data, "message_type") is { } messageType && messageType != 0) return null;
        string? id = null;
        if (kind == QqDestinationKind.Personal && type == "C2C_MESSAGE_CREATE")
            id = String(author, "user_openid") ?? String(author, "id");
        else if (kind == QqDestinationKind.Group && type is ("GROUP_AT_MESSAGE_CREATE" or "GROUP_MESSAGE_CREATE"))
            id = String(data, "group_openid");
        string? message = String(data, "id");
        if (!ValidOpenId(id) || !VisibleAscii(message, 512) || String(data, "content") is not { } content)
            return null;

        content = content.Trim();
        if (type == "GROUP_MESSAGE_CREATE")
        {
            var mentions = Member(data, "mentions");
            if (mentions.ValueKind != JsonValueKind.Array || !mentions.EnumerateArray().Any(x =>
                    Member(x, "is_you").ValueKind == JsonValueKind.True)) return null;
            int end = content.IndexOf('>');
            if (content.StartsWith("<@", StringComparison.Ordinal) && end > 2)
                content = content[(end + 1)..].TrimStart();
        }
        return content == code ? new(new(kind, id!), message!, code) : null;
    }

    private static async Task<JsonElement> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close) throw new InvalidOperationException("QQ 网关已关闭连接。");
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
