using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal static partial class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 10 * 1024 * 1024;
    private const string ApiBase = "https://ilinkai.weixin.qq.com";
    private const int PollTimeoutMilliseconds = 40_000;

    public static string Id => "notify-wechat-clawbot";
    public static string Name => "微信 ClawBot";
    public static ChannelField[] Fields =>
    [
        new("botToken", "机器人 Token（扫码获取）", Secret: true),
        new("userId", "微信用户 ID（扫码获取）", Secret: true),
        new("contextToken", "推送会话令牌（扫码获取）", Secret: true),
        new("baseUrl", "微信接口地址（扫码获取）", Required: false),
        new("cursor", "会话游标（自动维护）", Secret: true, Required: false),
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        var account = ReadAccount(c);
        var contextToken = c.Get("contextToken");
        if (string.IsNullOrWhiteSpace(contextToken))
            throw new InvalidOperationException("请先扫码绑定微信 ClawBot。");

        var timestamp = c.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var message = c.HasBody(body) ? title + "\n\n" + body : title;
        var text = $"[SoulLink] {message}\n🕐 {timestamp}";
        await SendItemAsync(c, account, contextToken, new { type = 1, text_item = new { text } }, ct).ConfigureAwait(false);
        if (c.Image is { Length: > 0 and <= MaxFlowScreenshotBytes } image)
            await SendImageAsync(c, account, contextToken, image, ct).ConfigureAwait(false);
    }

    private static async Task SendItemAsync(ChannelContext c, Account account, string contextToken, object item,
        CancellationToken ct)
    {
        var result = await PostAsync(c, account.BaseUrl, "sendmessage", account.BotToken, new
        {
            msg = new
            {
                from_user_id = "",
                to_user_id = account.UserId,
                client_id = "openclaw-weixin-" + Guid.NewGuid().ToString("N"),
                message_type = 2,
                message_state = 2,
                context_token = contextToken,
                item_list = new[] { item },
            },
            base_info = BaseInfo(),
        }, ct).ConfigureAwait(false);
        if (ReadInt(result, "ret") == -2 &&
            ReadString(result, "errmsg").Contains("prepare", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("微信 ClawBot 推送权限已过期。请在微信里给 ClawBot 发一条私信后重试。");
        }
        EnsureSuccess(result, "发送");
    }

    public static async Task<IReadOnlyDictionary<string, string>> BindAsync(ChannelContext c, Action<string> progress,
        Action<string> showQr, CancellationToken ct)
    {
        progress("正在获取微信 ClawBot 登录二维码…");
        Account account;
        using (var login = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            login.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                account = await ScanAsync(c, progress, showQr, login.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && login.IsCancellationRequested)
            {
                throw new InvalidOperationException("微信 ClawBot 扫码超时，请重新发起绑定。");
            }
            finally
            {
                showQr("");
            }
        }

        using var verify = CancellationTokenSource.CreateLinkedTokenSource(ct);
        verify.CancelAfter(TimeSpan.FromSeconds(90));
        var code = RandomNumberGenerator.GetInt32(1000, 10000).ToString(CultureInfo.InvariantCulture);
        progress($"请在微信里给刚绑定的 ClawBot 发送验证码 {code}。");
        var cursor = "";
        var timeout = PollTimeoutMilliseconds;
        try
        {
            while (true)
            {
                var batch = await PollAsync(c, account, cursor, timeout, verify.Token).ConfigureAwait(false);
                if (batch is null)
                    continue;
                EnsureSuccess(batch.Value, "接收绑定验证码");
                cursor = NextCursor(batch.Value, cursor);
                timeout = NextTimeout(batch.Value);
                foreach (var message in MessagesFrom(batch.Value, account.UserId))
                {
                    var token = ReadString(message, "context_token");
                    if (token.Length != 0 && VerificationMatches(message, code))
                    {
                        return new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["botToken"] = account.BotToken,
                            ["userId"] = account.UserId,
                            ["contextToken"] = token,
                            ["baseUrl"] = account.BaseUrl,
                            ["cursor"] = cursor,
                        };
                    }
                }
                await Task.Delay(500, verify.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && verify.IsCancellationRequested)
        {
            throw new InvalidOperationException("微信 ClawBot 未收到绑定验证码，请重新发起绑定。");
        }
    }

    public static async Task RunAsync(ChannelContext c, Action<IReadOnlyDictionary<string, string>> update,
        CancellationToken ct)
    {
        var account = ReadAccount(c);
        var contextToken = c.Get("contextToken");
        var cursor = c.Get("cursor");
        var timeout = PollTimeoutMilliseconds;
        var failed = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            JsonElement? batch;
            try
            {
                batch = await PollAsync(c, account, cursor, timeout, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
            {
                failed = await BackoffAsync(failed, ct).ConfigureAwait(false);
                continue;
            }

            if (batch is null)
                continue;
            if (ReadInt(batch.Value, "errcode") == -14 || ReadInt(batch.Value, "ret") == -14)
                throw new InvalidOperationException("微信 ClawBot 登录已失效，请重新扫码绑定。");
            if (ReadInt(batch.Value, "ret") != 0 || ReadInt(batch.Value, "errcode") != 0)
            {
                failed = await BackoffAsync(failed, ct).ConfigureAwait(false);
                continue;
            }

            var nextCursor = NextCursor(batch.Value, cursor);
            var nextContextToken = contextToken;
            foreach (var message in MessagesFrom(batch.Value, account.UserId))
            {
                var token = ReadString(message, "context_token");
                if (token.Length != 0)
                    nextContextToken = token;
            }
            if (nextCursor != cursor || nextContextToken != contextToken)
            {
                ct.ThrowIfCancellationRequested();
                update(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["cursor"] = nextCursor,
                    ["contextToken"] = nextContextToken,
                });
                cursor = nextCursor;
                contextToken = nextContextToken;
            }
            timeout = NextTimeout(batch.Value);
            failed = 0;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    private static async Task<Account> ScanAsync(ChannelContext c, Action<string> progress, Action<string> showQr,
        CancellationToken ct)
    {
        var result = await PostAsync(c, ApiBase, "get_bot_qrcode?bot_type=3", "",
            new { local_token_list = Array.Empty<string>() }, ct).ConfigureAwait(false);
        EnsureSuccess(result, "获取二维码");
        var code = ReadString(result, "qrcode");
        if (code.Length == 0)
            throw new InvalidOperationException("微信 ClawBot 未返回二维码。");
        var qrPayload = ReadString(result, "qrcode_img_content");
        if (qrPayload.Length == 0)
            qrPayload = $"https://liteapp.weixin.qq.com/q/{Uri.EscapeDataString(code)}?bot_type=3";
        showQr(qrPayload);
        progress("请用微信扫描二维码，并在手机上确认。");

        var pollingBase = ApiBase;
        var scanned = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{pollingBase}/ilink/bot/get_qrcode_status?qrcode={Uri.EscapeDataString(code)}");
            AddAppHeaders(request);
            JsonElement status;
            using (var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(40));
                try
                {
                    status = await ReadResponseAsync(c, request, requestTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    continue;
                }
            }

            var state = ReadString(status, "status");
            switch (state)
            {
                case "confirmed":
                    var token = ReadString(status, "bot_token");
                    var userId = ReadString(status, "ilink_user_id");
                    if (token.Length == 0 || userId.Length == 0)
                        throw new InvalidOperationException("微信确认登录后缺少账号凭证，请重新扫码。");
                    return new Account(token, userId, NormalizeApiBase(ReadString(status, "baseurl"), pollingBase));
                case "expired":
                    throw new InvalidOperationException("微信 ClawBot 二维码已过期，请重新发起绑定。");
                case "need_verifycode":
                case "confirmed_but_need_verifycode":
                case "verify_code_blocked":
                    throw new InvalidOperationException("微信登录要求额外的手机验证码，请稍后重新扫码。");
                case "binded_redirect":
                    throw new InvalidOperationException("这个微信 ClawBot 已经绑定，请重新扫码。");
                case "scaned_but_redirect":
                    var redirect = ReadString(status, "redirect_host");
                    if (redirect.Length != 0)
                        pollingBase = NormalizeApiBase("https://" + redirect, ApiBase);
                    break;
                case "scaned" when !scanned:
                    scanned = true;
                    progress("已扫码，请在手机上确认。");
                    break;
            }
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
    }

    private static async Task<JsonElement?> PollAsync(ChannelContext c, Account account, string cursor, int timeout,
        CancellationToken ct)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        requestTimeout.CancelAfter(timeout);
        try
        {
            return await PostAsync(c, account.BaseUrl, "getupdates", account.BotToken, new
            {
                get_updates_buf = cursor,
                base_info = BaseInfo(),
            }, requestTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            return null;
        }
    }

    private static async Task<JsonElement> PostAsync(ChannelContext c, string apiBase, string path, string token,
        object payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{apiBase}/ilink/bot/{path}")
        {
            Content = JsonContent.Create(payload),
        };
        AddAppHeaders(request);
        request.Headers.TryAddWithoutValidation("AuthorizationType", "ilink_bot_token");
        request.Headers.TryAddWithoutValidation("X-WECHAT-UIN", RandomWechatUin());
        if (token.Length != 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await ReadResponseAsync(c, request, ct).ConfigureAwait(false);
    }

    private static async Task<JsonElement> ReadResponseAsync(ChannelContext c, HttpRequestMessage request,
        CancellationToken ct)
    {
        using var response = await c.Http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"微信 ClawBot 请求失败（HTTP {(int)response.StatusCode}）。");
        var result = await ChannelContext.ReadJsonAsync(response, ct).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Object
            ? result
            : throw new InvalidOperationException("微信 ClawBot 返回了无效数据。");
    }

    private static object BaseInfo() => new { channel_version = "1.0.2", bot_agent = "SoulLink" };

    private static void AddAppHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("iLink-App-Id", "bot");
        request.Headers.TryAddWithoutValidation("iLink-App-ClientVersion", "65538");
    }

    private static string RandomWechatUin()
    {
        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        var value = BinaryPrimitives.ReadUInt32BigEndian(bytes).ToString(CultureInfo.InvariantCulture);
        return Convert.ToBase64String(Encoding.ASCII.GetBytes(value));
    }

    private static Account ReadAccount(ChannelContext c)
    {
        var token = c.Get("botToken").Trim();
        var userId = c.Get("userId").Trim();
        if (token.Length == 0 || userId.Length == 0)
            throw new InvalidOperationException("请先扫码绑定微信 ClawBot。");
        return new Account(token, userId, NormalizeApiBase(c.Get("baseUrl"), ApiBase));
    }

    private static string NormalizeApiBase(string value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath != "/" || (!uri.IdnHost.EndsWith(".qq.com", StringComparison.OrdinalIgnoreCase) &&
                                       !uri.IdnHost.EndsWith(".wechat.com", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("微信 ClawBot 返回了无效的微信接口地址。");
        }
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static void EnsureSuccess(JsonElement result, string operation)
    {
        var error = ReadInt(result, "errcode");
        var ret = ReadInt(result, "ret");
        if (error == -14 || ret == -14)
            throw new InvalidOperationException("微信 ClawBot 登录已失效，请重新扫码绑定。");
        if (error != 0 || ret != 0)
            throw new InvalidOperationException($"微信 ClawBot {operation}失败（{(error != 0 ? error : ret)}）。");
    }

    private static bool VerificationMatches(JsonElement message, string code)
    {
        if (!message.TryGetProperty("item_list", out var items) || items.ValueKind != JsonValueKind.Array)
            return false;
        return items.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
            ReadInt(item, "type") == 1 && item.TryGetProperty("text_item", out var content) &&
            ReadString(content, "text").Trim().Equals(code, StringComparison.Ordinal));
    }

    private static IEnumerable<JsonElement> MessagesFrom(JsonElement batch, string userId)
    {
        if (!batch.TryGetProperty("msgs", out var messages) || messages.ValueKind != JsonValueKind.Array)
            return [];
        return messages.EnumerateArray().Where(message => ReadString(message, "from_user_id") == userId);
    }

    private static string NextCursor(JsonElement batch, string cursor)
    {
        var nextCursor = ReadString(batch, "get_updates_buf");
        return nextCursor.Length == 0 ? cursor : nextCursor;
    }

    private static int NextTimeout(JsonElement batch)
    {
        var advertised = ReadInt(batch, "longpolling_timeout_ms");
        return advertised > 0 ? (int)Math.Clamp((long)advertised + 5000, 5000, 55_000) : PollTimeoutMilliseconds;
    }

    private static async Task<int> BackoffAsync(int failures, CancellationToken ct)
    {
        failures++;
        await Task.Delay(failures >= 3 ? 30_000 : 2000, ct).ConfigureAwait(false);
        return failures >= 3 ? 0 : failures;
    }

    private static string ReadString(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        ? value.GetString() ?? "" : "";

    private static int ReadInt(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number) ? number : 0;

    private sealed record Account(string BotToken, string UserId, string BaseUrl);
}
