using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 10 * 1024 * 1024;
    public static string Id => "notify-telegram";
    public static string Name => "Telegram";
    public static ChannelField[] Fields =>
    [
        new("botToken", "机器人 Token", Secret: true),
        new("chatId", "聊天 ID 或 @频道名"),
        new("apiBaseUrl", "Bot API 地址（留空使用官方地址）", Required: false),
        new("proxyUrl", "独立代理地址（留空使用系统设置）", Secret: true, Required: false),
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        var token = c.Get("botToken").Trim();
        if (token.Length == 0 || token.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not (':' or '_' or '-')))
            throw new InvalidOperationException("请填写有效的 Telegram 机器人 Token。");

        var chatId = c.Get("chatId").Trim();
        if (chatId.Length == 0)
            throw new InvalidOperationException("请填写 Telegram 聊天 ID 或频道名。");

        var endpoint = GetApiPrefix(c.Get("apiBaseUrl")) + token;
        using var proxyClient = CreateProxyClient(c.Get("proxyUrl"));
        var http = proxyClient ?? c.Http;
        var message = c.HasBody(body) ? title + "\n\n" + body : title;
        if (string.IsNullOrWhiteSpace(message))
            throw new InvalidOperationException("Telegram 通知内容为空。");

        if (c.Image is { Length: > 0 and <= MaxFlowScreenshotBytes } image)
        {
            using var photo = new MultipartFormDataContent();
            var bytes = new ByteArrayContent(image);
            bytes.Headers.ContentType = new MediaTypeHeaderValue(ChannelContext.ScreenshotMediaType(image));
            photo.Add(bytes, "photo", ChannelContext.ScreenshotFileName(image));
            photo.Add(new StringContent(chatId), "chat_id");
            if (message.Length <= 1024)
                photo.Add(new StringContent(message), "caption");
            using var response = await http.PostAsync(endpoint + "/sendPhoto", photo, ct).ConfigureAwait(false);
            await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            if (message.Length <= 1024)
                return;
        }

        for (var offset = 0; offset < message.Length;)
        {
            var count = Math.Min(4096, message.Length - offset);
            if (offset + count < message.Length && char.IsHighSurrogate(message[offset + count - 1]))
                count--;
            using var response = await http.PostAsJsonAsync(endpoint + "/sendMessage", new
            {
                chat_id = chatId,
                text = message.Substring(offset, count),
                disable_web_page_preview = true,
            }, ct).ConfigureAwait(false);
            await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            offset += count;
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw TelegramError((int)response.StatusCode);
        var result = await ChannelContext.ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
        {
            return;
        }
        var errorCode = result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("error_code", out var code) && code.ValueKind == JsonValueKind.Number &&
            code.TryGetInt32(out var parsed) ? parsed : 0;
        throw TelegramError(errorCode);
    }

    private static string GetApiPrefix(string value)
    {
        var configured = value.Trim();
        if (configured.Length == 0)
            return "https://api.telegram.org/bot";
        if (!configured.Contains("://", StringComparison.Ordinal))
            configured = "https://" + configured;
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
        {
            throw new InvalidOperationException("Telegram Bot API 地址无效。");
        }
        var prefix = uri.AbsoluteUri.TrimEnd('/');
        return prefix.EndsWith("/bot", StringComparison.Ordinal) ? prefix : prefix + "/bot";
    }

    private static HttpClient? CreateProxyClient(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5") ||
            uri.Host.Length == 0 || uri.AbsolutePath is not ("" or "/") ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new InvalidOperationException("Telegram 代理地址无效。");
        }
        var proxy = new WebProxy(new UriBuilder(uri) { UserName = "", Password = "" }.Uri);
        if (uri.UserInfo.Length != 0)
        {
            var credentials = uri.UserInfo.Split(':', 2);
            proxy.Credentials = new NetworkCredential(Uri.UnescapeDataString(credentials[0]),
                credentials.Length == 2 ? Uri.UnescapeDataString(credentials[1]) : "");
        }
        return new HttpClient(new HttpClientHandler { Proxy = proxy, AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 1024 * 1024,
        };
    }

    private static InvalidOperationException TelegramError(int code) => new(code switch
    {
        400 => "Telegram 拒绝请求。请确认聊天 ID 正确，并先给机器人发送一条消息。",
        401 or 404 => "Telegram 无法验证机器人，请检查 Token 和 Bot API 地址。",
        403 => "Telegram 机器人无权向该聊天发送消息。",
        429 => "Telegram 发送频率受限，请稍后重试。",
        0 => "Telegram 返回了无效的发送结果。",
        _ => $"Telegram 发送失败（{code}）。",
    });
}
