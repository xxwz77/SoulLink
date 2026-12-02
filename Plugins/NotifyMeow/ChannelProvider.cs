using System.Net.Http.Json;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 0;
    public static string Id => "notify-meow";
    public static string Name => "MeoW";
    public static ChannelField[] Fields =>
    [
        new("nickname", "MeoW 昵称", Secret: true),
        new("title", "自定义标题", Required: false)
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        var nickname = c.Get("nickname").Trim();
        if (nickname.Length == 0 || nickname is "." or ".." || nickname.Contains('/') || nickname.Contains('\\'))
            throw new InvalidOperationException("MeoW 昵称无效。");

        var customTitle = c.Get("title").Trim();
        using var response = await c.Http.PostAsJsonAsync($"https://api.chuckfang.com/{Uri.EscapeDataString(nickname)}",
            new { title = customTitle.Length == 0 ? title : customTitle, msg = body }, ct);
        var result = await ChannelContext.ReadJsonAsync(response, ct);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("status", out var status) ||
            status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var code))
            throw new InvalidOperationException("MeoW 返回了无法识别的响应。");
        if (code != 200)
            throw new InvalidOperationException($"MeoW 拒绝推送（状态码 {code}）。");
    }
}
