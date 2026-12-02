using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 0;
    public static string Id => "notify-serverchan";
    public static string Name => "Server酱";
    public static ChannelField[] Fields => [new("sendKey", "Server酱 SendKey", Secret: true)];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        var key = c.Get("sendKey").Trim();
        if (key.Length == 0 || key.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_'))
            throw new InvalidOperationException("Server酱 SendKey 无效。");

        var endpoint = $"https://sctapi.ftqq.com/{key}.send";
        if (key.StartsWith("sctp", StringComparison.Ordinal))
        {
            var match = Regex.Match(key, @"^sctp([0-9]{1,20})t.+$");
            if (!match.Success)
                throw new InvalidOperationException("Server酱³ SendKey 格式无效。");
            endpoint = $"https://{match.Groups[1].Value}.push.ft07.com/send/{key}.send";
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["title"] = title,
            ["desp"] = body
        });
        using var response = await c.Http.PostAsync(endpoint, content, ct);
        var result = await ChannelContext.ReadJsonAsync(response, ct);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("code", out var status) ||
            status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var code))
            throw new InvalidOperationException("Server酱返回了无法识别的响应。");
        if (code != 0)
            throw new InvalidOperationException($"Server酱拒绝推送（状态码 {code}）。");
    }
}
