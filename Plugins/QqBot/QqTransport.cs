using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace SoulLink.Plugins.QqBot;

internal sealed partial class QqTransport
{
    internal const string CallbackPath = "/qqbot/";
    internal const int MaximumImageBytes = 5_000_000;
    internal const int MaximumTextLength = 2000;
    private const int MaximumCallbackBytes = 256 * 1024;
    private const int MaximumReplyBytes = 128 * 1024;
    private const int MaximumRememberedMessages = 4096;
    private const int CallbackSkewSeconds = 600;
    private static readonly Uri ApiBase = new("https://api.bot.qq.com/");
    internal static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(8)
    }) { Timeout = TimeSpan.FromSeconds(25) };

    private sealed record Authorization(string Value, DateTimeOffset RefreshAfter);
    private sealed class ApiException(string operation, int code, HttpStatusCode status)
        : HttpRequestException($"{operation}失败（{(code == 0 ? $"HTTP {(int)status}" : $"QQ 错误码 {code}")}）。", null, status)
    {
        internal int Code { get; } = code;
    }
    private sealed record Inbound(string OpenId, string Text, string MessageId, string Index, string? GroupOpenId)
    {
        internal QqGroupSender? GroupSender => GroupOpenId == null ? null : new(GroupOpenId, OpenId);
    }
    private sealed class ListenerRun(HttpListener listener)
    {
        internal readonly HttpListener Listener = listener;
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly Channel<Inbound> Queue = Channel.CreateBounded<Inbound>(new BoundedChannelOptions(128)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        internal readonly Dictionary<(string? Group, string User, string Message, string Index), long> Seen = new();
        internal readonly Queue<((string? Group, string User, string Message, string Index) Key, long Until)> Expirations = new();
        internal int PendingDispatches;
        internal bool Suspended;
        internal Task Completion = Task.CompletedTask;
    }

    private readonly string _appId;
    private readonly string _secret;
    private readonly int _port;
    private readonly Func<string, string, string, CancellationToken, Task> _onMessage;
    private readonly Func<QqGroupSender, string, string, CancellationToken, Task>? _onGroupMessage;
    private readonly Func<QqGroupSender, bool>? _acceptGroup;
    private readonly Action<string> _status;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _now;
    private readonly Ed25519PrivateKeyParameters? _privateKey;
    private readonly Ed25519PublicKeyParameters? _publicKey;
    private readonly object _lifecycle = new();
    private readonly SemaphoreSlim _tokenGate = new(1);
    private ListenerRun? _active;
    private CancellationTokenSource? _outboundLifetime;
    private Task _stopping = Task.CompletedTask;
    private Authorization? _token;
    private int _messageSequence;

    internal QqTransport(string appId, string secret, int port,
        Func<string, string, string, CancellationToken, Task> onMessage, Action<string> status, HttpClient http,
        Func<QqGroupSender, string, string, CancellationToken, Task>? onGroupMessage = null,
        Func<QqGroupSender, bool>? acceptGroup = null)
        : this(appId, secret, port, onMessage, status, http, () => DateTimeOffset.UtcNow, onGroupMessage, acceptGroup) { }

    internal QqTransport(string appId, string secret, int port, Func<string, string, string, CancellationToken, Task> onMessage,
        Action<string> status, HttpClient http, Func<DateTimeOffset> now,
        Func<QqGroupSender, string, string, CancellationToken, Task>? onGroupMessage = null,
        Func<QqGroupSender, bool>? acceptGroup = null)
    {
        if (appId.Length is < 1 or > 32 || !appId.All(char.IsAsciiDigit)) throw new ArgumentException("QQ AppID 无效。", nameof(appId));
        if (string.IsNullOrWhiteSpace(secret) || secret.Length > 512) throw new ArgumentException("QQ AppSecret 无效。", nameof(secret));
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "QQ 回调端口无效。");
        _appId = appId;
        _secret = secret;
        _port = port;
        _onMessage = onMessage;
        _onGroupMessage = onGroupMessage;
        _acceptGroup = acceptGroup;
        _status = status;
        _http = http;
        _now = now;
        if (port == 0) return;
        byte[] source = Encoding.UTF8.GetBytes(secret);
        var seed = new byte[Ed25519PrivateKeyParameters.KeySize];
        for (int i = 0; i < seed.Length; i++) seed[i] = source[i % source.Length];
        _privateKey = new Ed25519PrivateKeyParameters(seed, 0);
        _publicKey = _privateKey.GeneratePublicKey();
        CryptographicOperations.ZeroMemory(seed);
        CryptographicOperations.ZeroMemory(source);
    }

    internal void Start()
    {
        lock (_lifecycle)
        {
            if (_active != null || _outboundLifetime != null) return;
            if (!_stopping.IsCompleted) throw new InvalidOperationException("QQ 回调服务正在停止。");
            if (_port == 0)
            {
                _outboundLifetime = new();
                Report("已启用 QQ 通知模式。");
                return;
            }
            var listener = new HttpListener { IgnoreWriteExceptions = true };
            listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            try { listener.Start(); }
            catch { listener.Close(); throw; }
            var run = new ListenerRun(listener);
            _active = run;
            run.Completion = Task.Run(() => Task.WhenAll(DispatchAsync(run), AcceptAsync(run), AcceptAsync(run), AcceptAsync(run), AcceptAsync(run)));
        }
        Report("QQ 本机回调已启动。");
    }

    internal Task StopAsync()
    {
        lock (_lifecycle)
        {
            if (_outboundLifetime is { } outbound)
            {
                _outboundLifetime = null;
                return _stopping = StopOutboundAsync(outbound);
            }
            if (_active is not { } run) return _stopping;
            _active = null;
            _stopping = StopRunAsync(run);
            return _stopping;
        }
    }

    private static async Task StopOutboundAsync(CancellationTokenSource lifetime)
    {
        using (lifetime) await lifetime.CancelAsync().ConfigureAwait(false);
    }

    internal bool TrySuspendForUpdate()
    {
        lock (_lifecycle)
        {
            if (_active is not { } run) return true;
            if (run.PendingDispatches != 0) return false;
            run.Suspended = true;
            return true;
        }
    }

    internal void ResumeAfterFailedUpdate()
    {
        lock (_lifecycle)
        {
            if (_active is { } run) run.Suspended = false;
        }
    }

    private static async Task StopRunAsync(ListenerRun run)
    {
        using var lifetime = run.Lifetime;
        Task cancellation = lifetime.CancelAsync();
        run.Listener.Close();
        run.Queue.Writer.TryComplete();
        await Task.WhenAll(cancellation, run.Completion).ConfigureAwait(false);
    }

    private async Task AcceptAsync(ListenerRun run)
    {
        var ct = run.Lifetime.Token;
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await run.Listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException)
            {
                if (!ct.IsCancellationRequested) Report("QQ 本机回调监听已中断。");
                return;
            }
            try
            {
                try { await HandleAsync(run, context).ConfigureAwait(false); }
                catch (JsonException) { context.Response.StatusCode = 400; }
                catch (InvalidDataException) { context.Response.StatusCode = 413; }
                catch (OperationCanceledException) { context.Response.StatusCode = 503; }
                finally { context.Response.Close(); }
            }
            catch (Exception error) when (error is HttpListenerException or IOException or InvalidOperationException) { }
        }
    }

    private async Task HandleAsync(ListenerRun run, HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;
        var response = context.Response;
        if (request.RemoteEndPoint?.Address is not { } address || !IPAddress.IsLoopback(address) ||
            request.Url is not { } url || url.AbsolutePath is not (CallbackPath or "/qqbot") || url.Query.Length != 0)
        { response.StatusCode = 404; return; }
        if (request.HttpMethod != "POST") { response.StatusCode = 405; response.Headers["Allow"] = "POST"; return; }
        string[]? appHeader = request.Headers.GetValues("X-Bot-Appid");
        if (appHeader != null && (appHeader.Length != 1 || appHeader[0] != _appId))
        { response.StatusCode = 401; return; }
        if (request.ContentLength64 > MaximumCallbackBytes) { response.StatusCode = 413; return; }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var ct = deadline.Token;
        byte[] body = await ReadLimitedAsync(request.InputStream, MaximumCallbackBytes, ct).ConfigureAwait(false);
        using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        JsonElement root = json.RootElement;
        if (Int(root, "op") == 13)
        {
            string? challenge = String(Member(root, "d"), "plain_token");
            string? eventTime = String(Member(root, "d"), "event_ts");
            if (appHeader == null || !IsCurrentTimestamp(eventTime) || !IsChallenge(challenge))
            { response.StatusCode = 400; return; }
            byte[] input = Encoding.UTF8.GetBytes(eventTime + challenge);
            var signer = new Ed25519Signer();
            signer.Init(true, _privateKey);
            signer.BlockUpdate(input, 0, input.Length);
            await ReplyAsync(response, new { plain_token = challenge, signature = Convert.ToHexStringLower(signer.GenerateSignature()) }, ct)
                .ConfigureAwait(false);
            return;
        }

        if (!Verify(request, body)) { response.StatusCode = 401; return; }
        if (Int(root, "op") == 0)
        {
            var type = String(root, "t");
            var data = Member(root, "d");
            var message = type switch
            {
                "C2C_MESSAGE_CREATE" => ReadMessage(data, group: false),
                "GROUP_AT_MESSAGE_CREATE" when _onGroupMessage != null => ReadMessage(data, group: true),
                "GROUP_MESSAGE_CREATE" when _onGroupMessage != null => ReadMessage(data, group: true, fullGroup: true),
                _ => null,
            };
            if (message != null)
            {
                if (message.GroupSender is { } sender && _acceptGroup?.Invoke(sender) != true)
                {
                    if (QqCommandText.IsIdentityRequest(message.Text))
                        Report("未处理 QQ 群聊 ID 请求：请检查是否已启用群聊指令并绑定该群。");
                }
                else if (!QueueMessage(run, message))
                { response.StatusCode = 503; return; }
            }
        }
        await ReplyAsync(response, new { op = 12, d = 0 }, ct).ConfigureAwait(false);
    }

    private bool Verify(HttpListenerRequest request, byte[] body)
    {
        string? timestamp = SingleHeader(request, "X-Signature-Timestamp");
        string? signed = SingleHeader(request, "X-Signature-Ed25519");
        if (!IsCurrentTimestamp(timestamp) || signed is not { Length: 128 }) return false;
        var signature = new byte[64];
        if (Convert.FromHexString(signed, signature, out _, out int written) != System.Buffers.OperationStatus.Done ||
            written != signature.Length) return false;
        byte[] prefix = Encoding.ASCII.GetBytes(timestamp!);
        var signer = new Ed25519Signer();
        signer.Init(false, _publicKey);
        signer.BlockUpdate(prefix, 0, prefix.Length);
        signer.BlockUpdate(body, 0, body.Length);
        return signer.VerifySignature(signature);
    }

    private bool IsCurrentTimestamp(string? text)
    {
        long now = _now().ToUnixTimeSeconds();
        return text is { Length: > 0 and <= 12 } && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) &&
            seconds >= now - CallbackSkewSeconds && seconds <= now + CallbackSkewSeconds;
    }

    // The validation challenge signs a platform nonce. It must not sign text shaped like the JSON of an event.
    private static bool IsChallenge(string? challenge) => challenge is { Length: > 0 and <= 256 } &&
        challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+' or '/' or '=');

    private static string? SingleHeader(HttpListenerRequest request, string name)
        => request.Headers.GetValues(name) is [var value] ? value : null;

    private static Inbound? ReadMessage(JsonElement data, bool group, bool fullGroup = false)
    {
        if (Int(data, "message_type") is { } type && type != 0) return null;
        var author = Member(data, "author");
        if (Member(author, "bot").ValueKind == JsonValueKind.True) return null;
        string? groupOpenId = group ? String(data, "group_openid") : null;
        if (group && !ValidOpenId(groupOpenId)) return null;
        string? openId = group ? String(author, "member_openid") : String(author, "user_openid") ?? String(author, "id");
        string? id = String(data, "id");
        string? text = String(data, "content");
        if (!ValidOpenId(openId) || !VisibleAscii(id, 512) || string.IsNullOrWhiteSpace(text) || text.Length > 4096) return null;
        if (group)
        {
            text = text.TrimStart();
            int end = text.IndexOf('>');
            string? mentionedId = LeadingMention(text, end);
            if (fullGroup && !IsMentionOfThisBot(data, mentionedId)) return null;
            if (mentionedId != null)
                text = text[(end + 1)..].TrimStart();
            if (string.IsNullOrWhiteSpace(text) || fullGroup && !QqCommandText.IsIdentityRequest(text)) return null;
        }
        var ext = Member(Member(data, "message_scene"), "ext");
        string? index = null;
        if (ext.ValueKind == JsonValueKind.Array)
            foreach (var item in ext.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } value && value.StartsWith("msg_idx=", StringComparison.Ordinal))
                { index = value[8..]; break; }
        if (!VisibleAscii(index, 256)) index = Int(data, "msg_seq")?.ToString(CultureInfo.InvariantCulture) ?? "";
        // The same group message can reach the identity route through either event envelope.
        if (group && QqCommandText.IsIdentityRequest(text)) index = "";
        return new(openId!, text, id!, index!, groupOpenId);
    }

    private static string? LeadingMention(string text, int end)
    {
        if (end <= 2) return null;
        if (text.StartsWith("<@", StringComparison.Ordinal)) return text[2..end];
        const string prefix = "<qqbot-at-user id=\"";
        if (end <= prefix.Length || !text.StartsWith(prefix, StringComparison.Ordinal) || text[end - 1] != '/') return null;
        var value = text.AsSpan(prefix.Length, end - prefix.Length - 1).TrimEnd();
        return value is { Length: > 1 } && value[^1] == '"' ? value[..^1].ToString() : null;
    }

    private static bool IsMentionOfThisBot(JsonElement data, string? mentionedId)
    {
        var mentions = Member(data, "mentions");
        if (mentions.ValueKind != JsonValueKind.Array || mentions.GetArrayLength() != 1) return false;
        var mention = mentions[0];
        if (Member(mention, "is_you").ValueKind != JsonValueKind.True) return false;
        var scope = Member(mention, "scope");
        if (mentionedId == null) return String(mention, "scope") == "single";
        if (!ValidOpenId(mentionedId) || mentionedId.Equals("all", StringComparison.OrdinalIgnoreCase)) return false;
        return (scope.ValueKind == JsonValueKind.Undefined || String(mention, "scope") == "single") &&
            (String(mention, "member_openid") == mentionedId || String(mention, "id") == mentionedId);
    }

    private bool QueueMessage(ListenerRun run, Inbound message)
    {
        lock (_lifecycle)
        {
            if (!ReferenceEquals(_active, run)) return false;
            long now = _now().ToUnixTimeSeconds();
            while (run.Expirations.TryPeek(out var entry) && entry.Until < now)
            {
                run.Expirations.Dequeue();
                run.Seen.Remove(entry.Key);
            }
            var key = (message.GroupOpenId, message.OpenId, message.MessageId, message.Index);
            if (run.Seen.ContainsKey(key)) return true;
            if (run.Suspended || run.Seen.Count >= MaximumRememberedMessages || !run.Queue.Writer.TryWrite(message)) return false;
            run.PendingDispatches++;
            long until = now + 2 * CallbackSkewSeconds;
            run.Seen.Add(key, until);
            run.Expirations.Enqueue((key, until));
            return true;
        }
    }

    private async Task DispatchAsync(ListenerRun run)
    {
        var ct = run.Lifetime.Token;
        try
        {
            await foreach (var message in run.Queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    lock (_lifecycle)
                    {
                        if (!ReferenceEquals(_active, run)) return;
                    }
                    // The handler may synchronously invoke the host dispatcher.
                    ct.ThrowIfCancellationRequested();
                    if (message.GroupSender is { } sender)
                    {
                        if (_onGroupMessage != null && _acceptGroup?.Invoke(sender) == true)
                            await _onGroupMessage(sender, message.Text, message.MessageId, ct).ConfigureAwait(false);
                    }
                    else await _onMessage(message.OpenId, message.Text, message.MessageId, ct).ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested) { return; }
                catch (Exception) { Report(message.GroupOpenId == null ? "处理 QQ 私聊消息失败。" : "处理 QQ 群聊消息失败。"); }
                finally { lock (_lifecycle) { run.PendingDispatches--; } }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task SendTextAsync(string openId, string text, string? msgId, CancellationToken ct)
        => await SendTextAsync(new QqDestination(QqDestinationKind.Personal, openId), text, msgId, ct).ConfigureAwait(false);

    internal async Task SendTextAsync(QqDestination recipient, string text, string? msgId, CancellationToken ct,
        Func<bool>? authorized = null)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumTextLength) throw new ArgumentException("QQ 消息文字须为 1–2000 字符。", nameof(text));
        using var lifetime = LinkLifetime(ct);
        var fields = MessageFields(0, msgId);
        fields["content"] = text;
        await SendMessageAsync(RecipientPath(recipient), fields, lifetime.Token, authorized).ConfigureAwait(false);
    }

    internal async Task<QqDestination> BindAsync(QqDestinationKind kind, Action<string> showCode, CancellationToken ct,
        Func<Uri, CancellationToken, Task<WebSocket>>? connect = null, TimeSpan? verificationTimeout = null)
    {
        using var lifetime = LinkLifetime(ct);
        using var binding = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        binding.CancelAfter(TimeSpan.FromSeconds(25));
        var verificationTime = verificationTimeout ?? TimeSpan.FromMinutes(1);
        try
        {
            var gateway = await GetGatewayAsync(binding.Token).ConfigureAwait(false);
            using var socket = await (connect ?? ConnectGatewayAsync)(gateway.Address, binding.Token).ConfigureAwait(false);
            var destination = await QqGateway.WaitForBindingAsync(socket, gateway.Token, kind, code =>
            {
                binding.CancelAfter(verificationTime);
                showCode(code);
            }, verificationTime, binding.Token).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            return destination;
        }
        catch (OperationCanceledException) when (binding.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            throw new TimeoutException("QQ 绑定已超时，请重新开始。");
        }
    }

    private async Task<(Uri Address, string Token)> GetGatewayAsync(CancellationToken ct)
    {
        var token = await AccessTokenAsync(ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, "gateway"));
        AddAuthorization(request, token);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        using var body = await ReadApiResultAsync(response, "获取 QQ 网关", ct).ConfigureAwait(false);
        if (!Uri.TryCreate(String(body.RootElement, "url"), UriKind.Absolute, out var address) ||
            address.Scheme != "wss" || address.IdnHost is not ("api.bot.qq.com" or "api.sgroup.qq.com") ||
            !address.IsDefaultPort || address.UserInfo.Length != 0 || address.Fragment.Length != 0)
            throw new InvalidDataException("QQ 网关地址无效。");
        return (address, token.Value);
    }

    private async Task<WebSocket> ConnectGatewayAsync(Uri address, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(address, _http, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static bool IsSupportedImage(byte[] jpeg)
        => jpeg is [0xff, 0xd8, _, _, ..] && jpeg.Length <= MaximumImageBytes;

    internal async Task SendImageAsync(string openId, byte[] jpeg, string? msgId, CancellationToken ct,
        Func<bool>? authorized = null)
    {
        if (!IsSupportedImage(jpeg))
            throw new ArgumentException("QQ 图片须为 5 MB 内的 JPEG。", nameof(jpeg));
        using var lifetime = LinkLifetime(ct);
        string user = RecipientPath(new(QqDestinationKind.Personal, openId));
        var fields = MessageFields(7, msgId);
        using var upload = await ApiAsync(user + "/files",
            new { file_type = 1, file_name = "image.jpg", file_data = Convert.ToBase64String(jpeg), srv_send_msg = false },
            lifetime.Token, authorized).ConfigureAwait(false);
        if (String(upload.RootElement, "file_info") is not { Length: > 0 } info)
            throw new InvalidDataException("QQ 图片上传未返回文件信息。");
        fields["media"] = new { file_info = info };
        await SendMessageAsync(user, fields, lifetime.Token, authorized).ConfigureAwait(false);
    }

    private CancellationTokenSource LinkLifetime(CancellationToken caller)
    {
        lock (_lifecycle)
        {
            var lifetime = _active?.Lifetime ?? _outboundLifetime ?? throw new InvalidOperationException("QQ 机器人未运行。");
            return CancellationTokenSource.CreateLinkedTokenSource(caller, lifetime.Token);
        }
    }

    private Dictionary<string, object> MessageFields(int type, string? id)
    {
        var fields = new Dictionary<string, object> { ["msg_type"] = type };
        if (!string.IsNullOrEmpty(id))
        {
            if (!VisibleAscii(id, 512)) throw new ArgumentException("QQ 回复消息编号无效。", nameof(id));
            fields["msg_id"] = id;
            fields["msg_seq"] = (int)(unchecked((uint)(Interlocked.Increment(ref _messageSequence) - 1)) % 65535) + 1;
        }
        return fields;
    }

    private async Task SendMessageAsync(string user, Dictionary<string, object> fields, CancellationToken ct, Func<bool>? authorized)
    {
        using var sent = await ApiAsync(user + "/messages", fields, ct, authorized).ConfigureAwait(false);
        if (String(sent.RootElement, "id") is not { Length: > 0 })
            throw new InvalidDataException("QQ 接口未确认消息发送。");
    }

    private Task<JsonDocument> ApiAsync(string path, object body, CancellationToken ct, Func<bool>? authorized)
        => ApiAsync(HttpMethod.Post, path, body, "调用 QQ 接口", ct, authorized);

    private async Task<JsonDocument> ApiAsync(HttpMethod method, string path, object? body, string operation,
        CancellationToken ct, Func<bool>? authorized, bool retryUnauthorized = true)
    {
        EnsureAuthorized();
        var token = await AccessTokenAsync(ct).ConfigureAwait(false);
        EnsureAuthorized();
        using var first = await RequestAsync(method, path, body, token, ct).ConfigureAwait(false);
        if (first.StatusCode != HttpStatusCode.Unauthorized)
            return await ReadApiResultAsync(first, operation, ct).ConfigureAwait(false);

        Interlocked.CompareExchange(ref _token, null, token);
        if (!retryUnauthorized) return await ReadApiResultAsync(first, operation, ct).ConfigureAwait(false);
        token = await AccessTokenAsync(ct).ConfigureAwait(false);
        EnsureAuthorized();
        using var second = await RequestAsync(method, path, body, token, ct).ConfigureAwait(false);
        return await ReadApiResultAsync(second, operation, ct).ConfigureAwait(false);

        void EnsureAuthorized()
        {
            ct.ThrowIfCancellationRequested();
            if (authorized?.Invoke() == false) throw new InvalidOperationException("QQ 操作授权已变更。");
        }
    }

    private async Task<Authorization> AccessTokenAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _token) is { } cached && cached.RefreshAfter > _now()) return cached;
        await _tokenGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_token is { } current && current.RefreshAfter > _now()) return current;
            using var response = await RequestAsync(HttpMethod.Post, "app/getAppAccessToken", new { appId = _appId, clientSecret = _secret }, null, ct)
                .ConfigureAwait(false);
            using var result = await ReadApiResultAsync(response, "获取 QQ 访问凭证", ct).ConfigureAwait(false);
            string? value = String(result.RootElement, "access_token");
            int duration = Int(result.RootElement, "expires_in") ??
                (int.TryParse(String(result.RootElement, "expires_in"), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ? seconds : 0);
            if (!VisibleAscii(value, 4096) || duration is < 1 or > 7200)
                throw new InvalidDataException("QQ 凭证响应无效。");
            var token = new Authorization(value!, _now().AddSeconds(duration - Math.Min(60, duration / 2)));
            Volatile.Write(ref _token, token);
            return token;
        }
        finally { _tokenGate.Release(); }
    }

    private async Task<HttpResponseMessage> RequestAsync(HttpMethod method, string path, object? body, Authorization? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(ApiBase, path));
        if (body != null) request.Content = JsonContent.Create(body);
        if (token != null) AddAuthorization(request, token);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private void AddAuthorization(HttpRequestMessage request, Authorization token)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("QQBot", token.Value);
        request.Headers.TryAddWithoutValidation("X-Union-Appid", _appId);
    }

    private static async Task<JsonDocument> ReadApiResultAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaximumReplyBytes) throw new InvalidDataException("QQ 接口响应过大。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        byte[] bytes = await ReadLimitedAsync(stream, MaximumReplyBytes, deadline.Token).ConfigureAwait(false);
        JsonDocument? result = null;
        try { result = JsonDocument.Parse(bytes); }
        catch (JsonException) when (!response.IsSuccessStatusCode) { }
        catch (JsonException) { throw new InvalidDataException("QQ 接口响应格式无效。"); }
        int code = result == null ? 0 : Int(result.RootElement, "code") ?? 0;
        if (response.IsSuccessStatusCode && code == 0 && result != null) return result;
        result?.Dispose();
        throw new ApiException(operation, code, response.StatusCode);
    }

    internal static string LookupFailure(Exception error) => error switch
    {
        ApiException { StatusCode: { } status, Code: not 0 } api => $"HTTP {(int)status} · QQ 错误码 {api.Code}",
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
        InvalidDataException => "QQ 接口未返回有效的发送确认",
        _ => error.GetType().Name,
    };

    private static async Task<byte[]> ReadLimitedAsync(Stream source, int maximum, CancellationToken ct)
    {
        using var response = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            int size = await source.ReadAsync(chunk.AsMemory(), ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
            if (size == 0) return response.ToArray();
            if (response.Length + size > maximum) throw new InvalidDataException("QQ 请求或响应超过大小上限。");
            response.Write(chunk, 0, size);
        }
    }

    private static async Task ReplyAsync(HttpListenerResponse response, object data, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(data);
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.Headers["Cache-Control"] = "no-store";
        await response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static string RecipientPath(QqDestination recipient) => recipient.IsValid
        ? (recipient.Kind == QqDestinationKind.Personal ? "v2/users/" : "v2/groups/") + recipient.OpenId
        : throw new ArgumentException("QQ 接收者 OpenID 无效。", nameof(recipient));
    internal static bool ValidOpenId(string? id) => id is { Length: > 0 and <= 256 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    internal static bool VisibleAscii(string? text, int max) => text is { Length: > 0 } &&
        text.Length <= max && text.All(c => c is >= '!' and <= '~');
    internal static JsonElement Member(JsonElement data, string key)
        => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var next) ? next : default;
    internal static string? String(JsonElement data, string key) => Member(data, key) is { ValueKind: JsonValueKind.String } text
        ? text.GetString() : null;
    internal static int? Int(JsonElement data, string key) => Member(data, key) is { ValueKind: JsonValueKind.Number } number &&
        number.TryGetInt32(out int value) ? value : null;

    private void Report(string value)
    {
        try { _status(value); }
        catch { /* A UI observer cannot interrupt the callback service. */ }
    }
}

internal static class QqCommandText
{
    internal static bool IsIdentityRequest(string raw)
    {
        string text = raw.Trim().TrimStart('/', '／').Trim();
        if (text == "绑定") return true;
        if (!text.EndsWith("ID", StringComparison.OrdinalIgnoreCase)) return false;
        return text[..^2].TrimEnd() is "我的" or "获取";
    }
}
