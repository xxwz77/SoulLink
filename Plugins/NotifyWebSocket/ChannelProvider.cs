using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 8 * 1024 * 1024;
    public static string Id => "notify-websocket";
    public static string Name => "WebSocket";
    public static ChannelField[] Fields => [new("endpoint", "WebSocket URL（ws:// 或 wss://）", Secret: true)];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        if (!Uri.TryCreate(c.Get("endpoint").Trim(), UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("ws" or "wss") || endpoint.UserInfo.Length != 0 ||
            endpoint.Fragment.Length != 0)
            throw new InvalidOperationException("WebSocket URL 无效。");

        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            @event = title,
            timestamp = c.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            screenshot = c.Image,
            message = body,
            data = (object?)null
        });
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(endpoint, ct);
        await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, ct);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }
}
