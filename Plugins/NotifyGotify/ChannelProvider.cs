using System.Net.Http;
using System.Net.Http.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 0;
    public static string Id => "notify-gotify";
    public static string Name => "Gotify";
    public static ChannelField[] Fields =>
    [
        new("endpoint", "Gotify 服务地址"),
        new("appToken", "应用 Token", Secret: true),
        new("priority", "优先级", Default: "3")
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        if (!Uri.TryCreate(c.Get("endpoint").Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Gotify 服务地址无效。");
        var token = c.Get("appToken").Trim();
        if (token.Length == 0 || token.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Gotify 应用 Token 无效。");
        if (!int.TryParse(c.Get("priority"), out var priority))
            throw new InvalidOperationException("Gotify 优先级须为整数。");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{uri.AbsoluteUri.TrimEnd('/')}/message")
        {
            Content = JsonContent.Create(new { title, message = body, priority = Math.Max(0, priority) })
        };
        request.Headers.Add("X-Gotify-Key", token);
        using var response = await c.Http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }
}
