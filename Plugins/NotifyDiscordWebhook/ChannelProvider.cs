using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 10 * 1024 * 1024;
    public static string Id => "notify-discord-webhook";
    public static string Name => "Discord Webhook";
    public static ChannelField[] Fields =>
    [
        new("webhookUrl", "频道 Webhook 地址", Secret: true),
        new("username", "发送者名称", Default: "SoulLink", Required: false),
        new("avatarUrl", "发送者头像地址", Required: false),
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        var url = c.Get("webhookUrl").Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0)
        {
            throw new InvalidOperationException("Discord Webhook 地址无效。");
        }

        var query = uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped)
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith("with_components=", StringComparison.OrdinalIgnoreCase) &&
                           !part.StartsWith("wait=", StringComparison.OrdinalIgnoreCase));
        var endpoint = new UriBuilder(uri)
        {
            Query = string.Join("&", query.Concat(["with_components=true", "wait=true"])),
            Fragment = "",
        };

        var timestamp = c.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss",
            System.Globalization.CultureInfo.InvariantCulture);
        var message = c.HasBody(body) ? body : title;
        object[] content =
        [
            new { type = 10, content = Limit(message, 3650, c.IsFlowNotification) },
            new { type = 10, content = $"-# {Limit(title, 256, c.IsFlowNotification)}\n-# {timestamp}" },
        ];
        var image = c.Image is { Length: > 0 and <= MaxFlowScreenshotBytes } attachment ? attachment : null;
        if (image != null)
        {
            content =
            [
                new
                {
                    type = 9,
                    components = content,
                    accessory = new
                    {
                        type = 11,
                        media = new { url = "attachment://" + ChannelContext.ScreenshotFileName(image) },
                        description = "通知截图",
                    },
                },
            ];
        }
        var payload = new Dictionary<string, object>
        {
            ["flags"] = 1 << 15,
            ["components"] = new[] { new { type = 17, components = content } },
            ["allowed_mentions"] = new { parse = Array.Empty<string>() },
        };
        var username = c.Get("username").Trim();
        if (username.Length != 0)
            payload["username"] = Limit(username, 80);
        var avatarUrl = c.Get("avatarUrl").Trim();
        if (avatarUrl.Length != 0)
        {
            if (!Uri.TryCreate(avatarUrl, UriKind.Absolute, out var avatar) ||
                avatar.Scheme is not ("http" or "https") || avatar.Host.Length == 0 || avatar.UserInfo.Length != 0)
            {
                throw new InvalidOperationException("Discord 头像地址无效。");
            }
            payload["avatar_url"] = avatar.AbsoluteUri;
        }

        using var requestContent = CreateContent(payload, image);
        using var response = await c.Http.PostAsync(endpoint.Uri, requestContent, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Discord Webhook 发送失败（HTTP {(int)response.StatusCode}）。");
    }

    private static HttpContent CreateContent(Dictionary<string, object> payload, byte[]? image)
    {
        if (image == null)
            return JsonContent.Create(payload);

        string filename = ChannelContext.ScreenshotFileName(image);
        payload["attachments"] = new[] { new { id = 0, filename } };
        var bytes = new ByteArrayContent(image);
        bytes.Headers.ContentType = new MediaTypeHeaderValue(ChannelContext.ScreenshotMediaType(image));
        return new MultipartFormDataContent
        {
            { JsonContent.Create(payload), "payload_json" },
            { bytes, "files[0]", filename },
        };
    }

    private static string Limit(string value, int max, bool strict = false)
    {
        if (value.Length <= max)
            return value;
        if (strict) throw new InvalidOperationException($"通知文字超过 Discord Webhook 的 {max} 字符限制，未发送。");
        var length = char.IsHighSurrogate(value[max - 2]) ? max - 2 : max - 1;
        return value[..length] + "…";
    }
}
