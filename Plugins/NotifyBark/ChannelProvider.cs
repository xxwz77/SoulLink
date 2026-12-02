using System.Net.Http.Json;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 0;
    public static string Id => "notify-bark";
    public static string Name => "Bark";
    public static ChannelField[] Fields =>
    [
        new("endpoint", "Bark 服务地址", Default: "https://api.day.app"),
        new("deviceKeys", "设备密钥（可用逗号、分号或空格分隔）", Secret: true),
        new("group", "通知分组", Default: "default", Required: false),
        new("sound", "声音", Default: "minuet", Required: false),
        new("icon", "图标 URL", Required: false),
        new("level", "中断级别（active / critical / timeSensitive / passive）", Default: "active", Required: false),
        new("subtitle", "副标题", Required: false),
        new("volume", "重要警告音量（0–10）", Required: false),
        new("badge", "角标数字", Required: false),
        new("call", "重复铃声（1 开启）", Required: false),
        new("autoCopy", "自动复制（1 开启）", Required: false),
        new("copy", "复制内容", Required: false),
        new("isArchive", "归档（1 开启）", Required: false),
        new("url", "点击跳转 URL", Required: false),
        new("action", "点击行为（none 时不打开）", Required: false)
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        var address = c.Get("endpoint").Trim();
        if (!address.Contains("://", StringComparison.Ordinal))
            address = "https://" + address;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Bark 服务地址无效。");

        var deviceKeys = c.Get("deviceKeys").Split([',', '，', ';', '；', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
        if (deviceKeys.Length == 0 || deviceKeys.Any(key => key is "." or ".."))
            throw new InvalidOperationException("请填写有效的 Bark 设备密钥。");

        var payload = new Dictionary<string, object> { ["title"] = title, ["body"] = body };
        foreach (var field in new[] { "group", "sound", "icon", "subtitle", "call", "autoCopy", "copy", "isArchive", "url", "action" })
        {
            var value = c.Get(field);
            if (value.Length != 0)
                payload[field] = value;
        }

        var level = c.Get("level").Trim();
        if (level is not ("" or "active" or "critical" or "timeSensitive" or "passive"))
            throw new InvalidOperationException("Bark 中断级别无效。");
        if (level.Length != 0)
            payload["level"] = level;

        var volume = c.Get("volume").Trim();
        if (volume.Length != 0)
        {
            if (!int.TryParse(volume, out var value) || value is < 0 or > 10)
                throw new InvalidOperationException("Bark 音量须为 0 到 10 的整数。");
            payload["volume"] = volume;
        }

        var badge = c.Get("badge").Trim();
        if (badge.Length != 0)
        {
            if (!int.TryParse(badge, out var value))
                throw new InvalidOperationException("Bark 角标须为整数。");
            payload["badge"] = value;
        }

        var endpoint = uri.AbsoluteUri.TrimEnd('/');
        await Task.WhenAll(deviceKeys.Select((key, index) => SendToDeviceAsync(c,
            $"{endpoint}/{Uri.EscapeDataString(key)}", payload, index + 1, ct)));
    }

    private static async Task SendToDeviceAsync(ChannelContext c, string endpoint,
        Dictionary<string, object> payload, int device, CancellationToken ct)
    {
        using var response = await c.Http.PostAsJsonAsync(endpoint, payload, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Bark 设备 {device} 返回 HTTP {(int)response.StatusCode}。");
        var result = await ChannelContext.ReadJsonAsync(response, ct);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("code", out var code) ||
            code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var status) || status != 200)
            throw new InvalidOperationException($"Bark 设备 {device} 未确认推送。");
    }
}
