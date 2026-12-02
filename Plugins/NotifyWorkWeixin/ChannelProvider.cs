using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 2 * 1024 * 1024;
    public static string Id => "notify-work-weixin";
    public static string Name => "企业微信";
    public static ChannelField[] Fields => [new("webhookUrl", "群机器人 Webhook 地址", Secret: true)];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        if (!Uri.TryCreate(c.Get("webhookUrl").Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0)
        {
            throw new InvalidOperationException("企业微信 Webhook 地址无效。");
        }

        if (c.Image is { Length: > 0 and <= MaxFlowScreenshotBytes } attachment)
        {
            await PostAsync(c, uri, new
            {
                msgtype = "image",
                image = new
                {
                    base64 = Convert.ToBase64String(attachment),
                    md5 = Convert.ToHexStringLower(MD5.HashData(attachment)),
                },
            }, ct).ConfigureAwait(false);
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }

        var timestamp = c.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss",
            System.Globalization.CultureInfo.InvariantCulture);
        var content = c.HasBody(body) ? title + "\n\n" + body : title;
        var message = timestamp + "\n\n" + content;
        var parts = SplitMessage(message);
        foreach (var part in parts)
            await PostAsync(c, uri, new { msgtype = "text", text = new { content = part } }, ct).ConfigureAwait(false);
    }

    private static async Task PostAsync(ChannelContext c, Uri endpoint, object payload, CancellationToken ct)
    {
        using var response = await c.Http.PostAsJsonAsync(endpoint, payload, ct).ConfigureAwait(false);
        var result = await ChannelContext.ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("errcode", out var code) ||
            code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var error))
        {
            throw new InvalidOperationException("企业微信返回了无效的发送结果。");
        }
        if (error != 0)
            throw new InvalidOperationException($"企业微信群机器人拒绝消息（错误码 {error}）。");
    }

    private static IEnumerable<string> SplitMessage(string message)
    {
        var start = 0;
        var position = 0;
        var byteCount = 0;
        foreach (var rune in message.EnumerateRunes())
        {
            if (byteCount + rune.Utf8SequenceLength > 2048)
            {
                yield return message[start..position];
                start = position;
                byteCount = 0;
            }
            position += rune.Utf16SequenceLength;
            byteCount += rune.Utf8SequenceLength;
        }
        if (position > start)
            yield return message[start..position];
    }
}
