using System.Net.Http.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 8 * 1024 * 1024;
    public static string Id => "notify-webhook";
    public static string Name => "Webhook";
    public static ChannelField[] Fields =>
    [
        new("endpoint", "Webhook URL", Secret: true),
        new("sendTo", "接收目标（send_to）", Required: false)
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        if (!Uri.TryCreate(c.Get("endpoint").Trim(), UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 ||
            endpoint.Fragment.Length != 0)
            throw new InvalidOperationException("Webhook URL 无效。");

        using var response = await c.Http.PostAsJsonAsync(endpoint, new
        {
            send_to = c.Get("sendTo"),
            @event = title,
            timestamp = c.Timestamp,
            screenshot = c.Image,
            message = body,
            data = (object?)null
        }, ct);
        response.EnsureSuccessStatusCode();
    }
}
