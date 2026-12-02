using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 10 * 1024 * 1024;
    public static string Id => "notify-feishu";
    public static string Name => "飞书";
    public static ChannelField[] Fields =>
    [
        new("webhookUrl", "自定义群机器人 Webhook 地址", Secret: true),
        new("appId", "截图上传 App ID", Required: false),
        new("appSecret", "截图上传 App Secret", Secret: true, Required: false),
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        if (!Uri.TryCreate(c.Get("webhookUrl").Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0)
        {
            throw new InvalidOperationException("飞书 Webhook 地址无效。");
        }

        var text = c.HasBody(body) ? body : title;
        var timestamp = c.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss",
            System.Globalization.CultureInfo.InvariantCulture);
        var elements = new List<object> { new { tag = "markdown", content = EscapeMarkup(text) } };
        var appId = c.Get("appId").Trim();
        var appSecret = c.Get("appSecret").Trim();
        if (c.IsFlowNotification && c.Image != null && (appId.Length == 0 || appSecret.Length == 0))
            throw new InvalidOperationException("请先配置飞书截图上传的 App ID 和 App Secret。");
        if (c.Image is { Length: > 0 and <= MaxFlowScreenshotBytes } image && appId.Length != 0 && appSecret.Length != 0)
        {
            var imageKey = await UploadImageAsync(c, appId, appSecret, image, ct).ConfigureAwait(false);
            elements.Add(new
            {
                tag = "img",
                img_key = imageKey,
                alt = new { tag = "plain_text", content = "通知截图" },
                scale_type = "fit_horizontal",
                preview = true,
            });
        }
        using var response = await c.Http.PostAsJsonAsync(uri, new
        {
            msg_type = "interactive",
            card = new
            {
                schema = "2.0",
                config = new { width_mode = "compact" },
                header = new
                {
                    title = new { tag = "plain_text", content = title },
                    subtitle = new { tag = "plain_text", content = $"SoulLink · {timestamp}" },
                    template = "blue",
                },
                body = new
                {
                    padding = "12px 12px 20px 12px",
                    elements,
                },
            },
        }, ct).ConfigureAwait(false);
        await ReadResultAsync(response, "拒绝消息", ct).ConfigureAwait(false);
    }

    private static async Task<string> UploadImageAsync(ChannelContext c, string appId, string appSecret, byte[] image,
        CancellationToken ct)
    {
        using var authorization = await c.Http.PostAsJsonAsync(
            "https://open.feishu.cn/open-apis/auth/v3/tenant_access_token/internal",
            new { app_id = appId, app_secret = appSecret }, ct).ConfigureAwait(false);
        var credentials = await ReadResultAsync(authorization, "获取应用令牌失败", ct).ConfigureAwait(false);
        var token = ReadString(credentials, "tenant_access_token");
        if (token.Length == 0)
            throw new InvalidOperationException("飞书响应缺少应用令牌。");

        var bytes = new ByteArrayContent(image);
        bytes.Headers.ContentType = new MediaTypeHeaderValue(ChannelContext.ScreenshotMediaType(image));
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://open.feishu.cn/open-apis/im/v1/images")
        {
            Content = new MultipartFormDataContent
            {
                { bytes, "image", ChannelContext.ScreenshotFileName(image) },
                { new StringContent("message"), "image_type" },
            },
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await c.Http.SendAsync(request, ct).ConfigureAwait(false);
        var result = await ReadResultAsync(response, "上传截图失败", ct).ConfigureAwait(false);
        var imageKey = result.TryGetProperty("data", out var data) ? ReadString(data, "image_key") : "";
        return imageKey.Length > 0 ? imageKey : throw new InvalidOperationException("飞书响应缺少截图引用。");
    }

    private static async Task<JsonElement> ReadResultAsync(HttpResponseMessage response, string failure,
        CancellationToken ct)
    {
        var result = await ChannelContext.ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object ||
            (!result.TryGetProperty("code", out var code) && !result.TryGetProperty("StatusCode", out code)) ||
            code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var error))
        {
            throw new InvalidOperationException("飞书返回了无效的发送结果。");
        }
        if (error != 0)
            throw new InvalidOperationException($"飞书机器人{failure}（错误码 {error}）。");
        return result;
    }

    private static string ReadString(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string EscapeMarkup(string value) => value
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&#60;", StringComparison.Ordinal)
        .Replace(">", "&#62;", StringComparison.Ordinal);
}
