using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 8 * 1024 * 1024;
    public static string Id => "notify-onebot";
    public static string Name => "OneBot";
    public static ChannelField[] Fields =>
    [
        new("endpoint", "OneBot HTTP API 地址"),
        new("userId", "私聊 QQ 号（可与群号同时填写）", Required: false),
        new("groupId", "QQ群号（可与私聊 QQ 号同时填写）", Required: false),
        new("token", "访问 Token", Secret: true, Required: false)
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        if (!Uri.TryCreate(c.Get("endpoint").Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("OneBot HTTP API 地址无效。");
        var path = uri.AbsolutePath.TrimEnd('/');
        var endpoint = new UriBuilder(uri)
        {
            Path = path.EndsWith("/send_msg", StringComparison.Ordinal) ? path : path + "/send_msg"
        }.Uri;
        var user = c.Get("userId").Trim();
        var group = c.Get("groupId").Trim();
        if (user.Length == 0 && group.Length == 0)
            throw new InvalidOperationException("请填写 OneBot 私聊 QQ 号或群号。");
        if (!IsValidId(user) || !IsValidId(group))
            throw new InvalidOperationException("OneBot 私聊 QQ 号和群号须为正整数。");

        var token = c.Get("token").Trim();
        if (token.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("OneBot 访问 Token 无效。");

        var text = string.IsNullOrWhiteSpace(title) ? body : $"{title}\n{body}";
        var message = new List<object> { new { type = "text", data = new { text } } };
        if (c.Image is { Length: > 0 } image)
            message.Add(new { type = "image", data = new { file = $"base64://{Convert.ToBase64String(image)}" } });

        var sends = new List<Task>(2);
        if (user.Length > 0)
            sends.Add(SendToAsync(c, endpoint, token, "private", "user_id", user, message, ct));
        if (group.Length > 0)
            sends.Add(SendToAsync(c, endpoint, token, "group", "group_id", group, message, ct));
        await Task.WhenAll(sends);
    }

    private static bool IsValidId(string value) =>
        value.Length == 0 || (value.All(char.IsAsciiDigit) && long.TryParse(value, out var id) && id > 0);

    private static async Task SendToAsync(ChannelContext c, Uri endpoint, string token, string type, string idKey,
        string id, List<object> message, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new Dictionary<string, object>
            {
                ["message_type"] = type,
                [idKey] = id,
                ["message"] = message
            })
        };
        if (token.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await c.Http.SendAsync(request, ct);
        var result = await ChannelContext.ReadJsonAsync(response, ct);
        var target = type == "private" ? "私聊" : "群聊";
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("status", out var status) ||
            status.ValueKind != JsonValueKind.String || !status.ValueEquals("ok") ||
            (result.TryGetProperty("retcode", out var retcode) &&
             (retcode.ValueKind != JsonValueKind.Number || !retcode.TryGetInt32(out var code) || code != 0)))
            throw new InvalidOperationException($"OneBot 未确认{target}消息。");
    }
}
