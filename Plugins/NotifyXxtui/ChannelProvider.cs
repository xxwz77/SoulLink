using System.Net.Http;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 0;
    private static readonly HashSet<string> SupportedChannels = new(StringComparer.Ordinal)
    {
        "WX_MP", "WX_QY_ROBOT", "DING_ROBOT", "BARK", "SMS_VOICE", "EMAIL", "FEI_SHU_ROBOT", "CUSTOM_HTTP"
    };

    public static string Id => "notify-xxtui";
    public static string Name => "xxtui 信息推送";
    public static ChannelField[] Fields =>
    [
        new("apiKey", "xxtui API Key", Secret: true),
        new("channels", "渠道（多个渠道以逗号分隔）", Default: "WX_MP", Required: false),
        new("from", "消息来源", Default: "SoulLink", Required: false)
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        var key = c.Get("apiKey").Trim();
        if (key.Length == 0 || key is "." or ".." || key.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("xxtui API Key 无效。");

        var channels = c.Get("channels").Split([',', '，'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(channel => channel.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        if (channels.Any(channel => !SupportedChannels.Contains(channel)))
            throw new InvalidOperationException("xxtui 渠道应为 WX_MP、WX_QY_ROBOT、DING_ROBOT、BARK、SMS_VOICE、EMAIL、FEI_SHU_ROBOT 或 CUSTOM_HTTP。");
        if (c.IsFlowNotification && (title.Length > 20 || body.Length > 4000))
            throw new InvalidOperationException("通知标题或正文超过 xxtui 的 20／4000 字符限制，未发送。");

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["title"] = Limit(title, 20),
            ["content"] = Limit(body, 4000),
            ["from"] = Limit(c.Get("from").Trim(), 20),
            ["channel"] = channels.Length == 0 ? "WX_MP" : string.Join(",", channels)
        });
        using var response = await c.Http.PostAsync($"https://www.xxtui.com/xxtui/{Uri.EscapeDataString(key)}", content, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType is "application/json")
        {
            var result = await ChannelContext.ReadJsonAsync(response, ct);
            if (result.ValueKind == JsonValueKind.Object &&
                ((result.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False) ||
                 (result.TryGetProperty("code", out var code) &&
                  int.TryParse(code.ToString(), out var status) && status is not (0 or 200))))
                throw new InvalidOperationException("xxtui 拒绝推送，请检查 API Key、渠道和推送额度。");
        }
    }

    private static string Limit(string value, int length)
    {
        if (value.Length <= length)
            return value;
        return value[..(char.IsHighSurrogate(value[length - 1]) ? length - 1 : length)];
    }
}
