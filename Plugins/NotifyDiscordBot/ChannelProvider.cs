using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static partial class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 10 * 1024 * 1024;
    private const string ApiBase = "https://discord.com/api/v10";
    private static readonly char[] IdSeparators = [',', '，', ';', '；', ' ', '\r', '\n', '\t'];

    public static string Id => "notify-discord-bot";
    public static string Name => "Discord Bot";
    public static ChannelField[] Fields =>
    [
        new("botToken", "机器人 Token", Secret: true),
        new("channelIds", "频道 ID（可填多个，用逗号分隔）", Required: false),
        new("userIds", "私信用户 ID（可填多个，用逗号分隔）", Required: false),
        new("format", "消息格式（Plain / Embed）", Default: "Plain", Required: false),
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        var token = ReadToken(c);
        var targets = ParseIds(c.Get("channelIds"), "频道").Select(id => (Id: id, IsDirect: false))
            .Concat(ParseIds(c.Get("userIds"), "私信用户").Select(id => (Id: id, IsDirect: true)))
            .ToArray();
        if (targets.Length == 0)
            throw new InvalidOperationException("请至少填写一个 Discord 频道或私信用户 ID。");

        var format = c.Get("format").Trim();
        var image = c.Image is { Length: > 0 and <= MaxFlowScreenshotBytes } attachment ? attachment : null;
        var payload = CreatePayload(c, format, title, body, image);
        var successfulChannels = new HashSet<string>(StringComparer.Ordinal);
        var failureCount = 0;
        var lastError = "";
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var channelId = target.IsDirect
                    ? await GetDirectChannelAsync(c, token, target.Id, ct).ConfigureAwait(false)
                    : target.Id;
                if (successfulChannels.Contains(channelId))
                    continue;
                using var request = CreateRequest(HttpMethod.Post, $"/channels/{channelId}/messages", token);
                request.Content = CreateContent(payload, image);
                using var response = await c.Http.SendAsync(request, ct).ConfigureAwait(false);
                EnsureDiscordSuccess(response, "发送");
                successfulChannels.Add(channelId);
            }
            catch (InvalidOperationException ex)
            {
                lastError = ex.Message;
                failureCount++;
            }
            catch (HttpRequestException)
            {
                lastError = "Discord 网络请求失败。";
                failureCount++;
            }
            catch (JsonException)
            {
                lastError = "Discord 返回了无效的响应。";
                failureCount++;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastError = "Discord 请求超时。";
                failureCount++;
            }
        }
        if (successfulChannels.Count == 0)
            throw new InvalidOperationException($"Discord 的 {targets.Length} 个推送目标均发送失败。{lastError}");
        if (c.IsFlowNotification && failureCount != 0)
            throw new InvalidOperationException($"Discord 已提交至 {successfulChannels.Count} 个频道，{failureCount} 个推送目标失败。{lastError}");
        if (failureCount != 0)
            Trace.TraceWarning($"Discord 有 {failureCount} 个推送目标发送失败。{lastError}");
    }

    private static Dictionary<string, object> CreatePayload(ChannelContext context, string format, string title, string body, byte[]? image)
    {
        string? fileName = image == null ? null : ChannelContext.ScreenshotFileName(image);
        var payload = new Dictionary<string, object>
        {
            ["allowed_mentions"] = new { parse = Array.Empty<string>() },
        };
        if (format.Equals("Embed", StringComparison.OrdinalIgnoreCase))
        {
            var embed = new Dictionary<string, object>
            {
                ["title"] = Limit(title, 256, context.IsFlowNotification),
                ["description"] = Limit(body, 4096, context.IsFlowNotification),
                ["color"] = 0x3B82F6,
                ["timestamp"] = context.Timestamp.ToUniversalTime(),
            };
            if (fileName != null)
                embed["image"] = new { url = "attachment://" + fileName };
            payload["embeds"] = new[] { embed };
        }
        else
        {
            if (format.Length != 0 && !format.Equals("Plain", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Discord Bot 消息格式可填写 Plain 或 Embed。");
            var footer = $"-# {Limit(title, 256, context.IsFlowNotification)}\n-# {context.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            payload["content"] = context.HasBody(body) ? Limit(body, 1999 - footer.Length, context.IsFlowNotification) + "\n" + footer : footer;
        }
        if (fileName != null)
            payload["attachments"] = new[] { new { id = 0, filename = fileName } };
        return payload;
    }

    private static HttpContent CreateContent(Dictionary<string, object> payload, byte[]? image)
    {
        if (image == null)
            return JsonContent.Create(payload);
        var bytes = new ByteArrayContent(image);
        bytes.Headers.ContentType = new MediaTypeHeaderValue(ChannelContext.ScreenshotMediaType(image));
        return new MultipartFormDataContent
        {
            { JsonContent.Create(payload), "payload_json" },
            { bytes, "files[0]", ChannelContext.ScreenshotFileName(image) },
        };
    }

    private static async Task<string> GetDirectChannelAsync(ChannelContext c, string token, string userId, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Post, "/users/@me/channels", token);
        request.Content = JsonContent.Create(new { recipient_id = userId });
        using var response = await c.Http.SendAsync(request, ct).ConfigureAwait(false);
        EnsureDiscordSuccess(response, "打开私信");
        var result = await ChannelContext.ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || !IsSnowflake(id.GetString()))
        {
            throw new InvalidOperationException("Discord 私信响应缺少频道 ID。");
        }
        return id.GetString()!;
    }

    private static string ReadToken(ChannelContext c)
    {
        var token = c.Get("botToken").Trim();
        if (token.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase))
            token = token[4..].Trim();
        if (token.Length == 0 || token.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-')))
            throw new InvalidOperationException("请填写有效的 Discord 机器人 Token。");
        return token;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path, string token)
    {
        var request = new HttpRequestMessage(method, ApiBase + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);
        return request;
    }

    private static void EnsureDiscordSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Discord {operation}失败（HTTP {(int)response.StatusCode}）。");
    }

    private static IEnumerable<string> ParseIds(string value, string label)
    {
        foreach (var id in value.Split(IdSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Distinct(StringComparer.Ordinal))
        {
            if (!IsSnowflake(id))
                throw new InvalidOperationException($"Discord {label} ID 应为数字。");
            yield return id;
        }
    }

    private static bool IsSnowflake(string? value) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
        parsed != 0 && value![0] != '0';

    private static string Limit(string value, int max, bool strict)
    {
        if (value.Length <= max)
            return value;
        if (strict) throw new InvalidOperationException($"通知文字超过 Discord Bot 的 {max} 字符限制，未发送。");
        var length = char.IsHighSurrogate(value[max - 2]) ? max - 2 : max - 1;
        return value[..length] + "…";
    }
}
