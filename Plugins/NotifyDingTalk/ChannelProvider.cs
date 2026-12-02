using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 0;
    public static string Id => "notify-dingtalk";
    public static string Name => "钉钉";
    public static ChannelField[] Fields =>
    [
        new("webhookUrl", "群机器人 Webhook 地址", Secret: true),
        new("secret", "加签密钥", Secret: true),
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        if (!Uri.TryCreate(c.Get("webhookUrl").Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0)
        {
            throw new InvalidOperationException("钉钉 Webhook 地址无效。");
        }
        var secret = c.Get("secret").Trim();
        if (secret.Length == 0)
            throw new InvalidOperationException("请填写钉钉机器人加签密钥。");

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(timestamp + "\n" + secret));
        var query = uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped)
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith("timestamp=", StringComparison.OrdinalIgnoreCase) &&
                           !part.StartsWith("sign=", StringComparison.OrdinalIgnoreCase));
        var endpoint = new UriBuilder(uri)
        {
            Query = string.Join("&", query.Concat(
                ["timestamp=" + timestamp, "sign=" + Uri.EscapeDataString(Convert.ToBase64String(signature))])),
            Fragment = "",
        };

        using var response = await c.Http.PostAsJsonAsync(endpoint.Uri, new
        {
            msgtype = "text",
            text = new { content = c.HasBody(body) ? title + "\n\n" + body : title },
            at = new { atUserIds = Array.Empty<string>(), isAtAll = false },
        }, ct).ConfigureAwait(false);
        var result = await ChannelContext.ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("errcode", out var code) ||
            code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var error))
        {
            throw new InvalidOperationException("钉钉返回了无效的发送结果。");
        }
        if (error != 0)
            throw new InvalidOperationException($"钉钉机器人拒绝消息（错误码 {error}）。");
    }
}
