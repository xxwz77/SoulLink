using System.Diagnostics;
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
    private sealed class ImageDeliveryException(string detail, Exception cause) : IOException(detail, cause);
    private sealed record Inbound(string OpenId, string Text, string MessageId, string Index, string? GroupOpenId, bool Interaction = false)
    {
        internal QqGroupSender? GroupSender => GroupOpenId == null ? null : new(GroupOpenId, OpenId);
    }
    private sealed class InboundRun(HttpListener? listener, bool receiveGateway)
    {
        internal readonly HttpListener? Listener = listener;
        internal readonly bool ReceiveGateway = receiveGateway;
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly Channel<Inbound> Queue = Channel.CreateBounded<Inbound>(new BoundedChannelOptions(128)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        internal readonly Dictionary<(string? Group, string User, string Message, string Index, bool Interaction), long> Seen = new();
        internal readonly Dictionary<(string? Group, string User, string Message, bool Interaction), (bool Gateway, int Count)> Sources = new();
        internal readonly Queue<((string? Group, string User, string Message, string Index, bool Interaction) Key, long Until)> Expirations = new();
        internal QqBindingAttempt? Binding;
        internal TaskCompletionSource ReadinessChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool GatewayReady;
        internal bool InteractionReady;
        internal bool WebhookReceivedEvent;
        internal string? GatewayIssue;
        internal bool GatewayStopped;
        internal int PendingDispatches;
        internal bool Suspended;
        internal Task Completion = Task.CompletedTask;
    }

    private readonly string _appId;
    private readonly string _secret;
    private readonly int _port;
    private readonly Func<string, string, string, CancellationToken, Task> _onMessage;
    private readonly Func<string, string, string, CancellationToken, Task>? _onInteraction;
    private readonly Func<QqGroupSender, string, string, CancellationToken, Task>? _onGroupMessage;
    private readonly Func<QqGroupSender, string, bool>? _acceptGroupMessage;
    private readonly Action<string> _status;
    private readonly Action<string>? _gatewayStatus;
    private readonly Action<string>? _receiverStatus;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _now;
    private readonly Ed25519PrivateKeyParameters? _privateKey;
    private readonly Ed25519PublicKeyParameters? _publicKey;
    private readonly object _lifecycle = new();
    private readonly SemaphoreSlim _tokenGate = new(1);
    private InboundRun? _active;
    private Task _stopping = Task.CompletedTask;
    private Authorization? _token;
    private int _messageSequence;

    internal QqTransport(string appId, string secret, int port,
        Func<string, string, string, CancellationToken, Task> onMessage, Action<string> status, HttpClient http,
        Func<QqGroupSender, string, string, CancellationToken, Task>? onGroupMessage = null,
        Func<QqGroupSender, string, bool>? acceptGroupMessage = null, Action<string>? gatewayStatus = null,
        Action<string>? receiverStatus = null, Func<string, string, string, CancellationToken, Task>? onInteraction = null)
        : this(appId, secret, port, onMessage, status, http, () => DateTimeOffset.UtcNow, onGroupMessage, acceptGroupMessage,
            gatewayStatus, receiverStatus, onInteraction) { }

    internal QqTransport(string appId, string secret, int port, Func<string, string, string, CancellationToken, Task> onMessage,
        Action<string> status, HttpClient http, Func<DateTimeOffset> now,
        Func<QqGroupSender, string, string, CancellationToken, Task>? onGroupMessage = null,
        Func<QqGroupSender, string, bool>? acceptGroupMessage = null, Action<string>? gatewayStatus = null,
        Action<string>? receiverStatus = null, Func<string, string, string, CancellationToken, Task>? onInteraction = null)
    {
        if (appId.Length is < 1 or > 32 || !appId.All(char.IsAsciiDigit)) throw new ArgumentException("QQ AppID 无效。", nameof(appId));
        if (string.IsNullOrWhiteSpace(secret) || secret.Length > 512) throw new ArgumentException("QQ AppSecret 无效。", nameof(secret));
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "QQ 回调端口无效。");
        _appId = appId;
        _secret = secret;
        _port = port;
        _onMessage = onMessage;
        _onInteraction = onInteraction;
        _onGroupMessage = onGroupMessage;
        _acceptGroupMessage = acceptGroupMessage;
        _status = status;
        _gatewayStatus = gatewayStatus;
        _receiverStatus = receiverStatus;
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

    internal void Start(bool receiveGateway = false, Func<Uri, CancellationToken, Task<WebSocket>>? connectGateway = null)
    {
        lock (_lifecycle)
        {
            if (_active != null) return;
            if (!_stopping.IsCompleted) throw new InvalidOperationException("QQ 接收服务正在停止。");
            HttpListener? listener = null;
            if (_port != 0)
            {
                listener = new HttpListener { IgnoreWriteExceptions = true };
                listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
                try { listener.Start(); }
                catch (HttpListenerException error) when (receiveGateway)
                {
                    listener.Close();
                    listener = null;
                    ReportReceiver($"QQ 本机回调启动失败（{error.ErrorCode}）。");
                }
                catch { listener.Close(); throw; }
            }

            var run = new InboundRun(listener, receiveGateway);
            _active = run;
            if (listener != null) ReportReceiver("QQ 本机回调已监听，等待平台投递。");
            if (receiveGateway) ReportGateway("正在连接 QQ 网关…");
            else if (listener == null) ReportReceiver("已启用 QQ 通知模式。");
            if (listener != null || receiveGateway)
                run.Completion = Task.Run(() => RunInboundAsync(run, connectGateway ?? ConnectGatewayAsync));
        }
    }

    private Task RunInboundAsync(InboundRun run, Func<Uri, CancellationToken, Task<WebSocket>> connectGateway)
    {
        var workers = new List<Task> { DispatchAsync(run) };
        if (run.Listener != null)
            for (int i = 0; i < 4; i++) workers.Add(AcceptAsync(run));
        if (run.ReceiveGateway) workers.Add(MaintainGatewayAsync(run, connectGateway));
        return Task.WhenAll(workers);
    }

    internal Task StopAsync()
    {
        lock (_lifecycle)
        {
            if (_active is not { } run) return _stopping;
            _active = null;
            _stopping = StopRunAsync(run);
            return _stopping;
        }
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

    private static async Task StopRunAsync(InboundRun run)
    {
        using var lifetime = run.Lifetime;
        Task cancellation = lifetime.CancelAsync();
        run.Listener?.Close();
        run.Queue.Writer.TryComplete();
        await Task.WhenAll(cancellation, run.Completion).ConfigureAwait(false);
    }

    private async Task AcceptAsync(InboundRun run)
    {
        var ct = run.Lifetime.Token;
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await run.Listener!.GetContextAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException)
            {
                if (!ct.IsCancellationRequested) ReportReceiver("QQ 本机回调监听已中断。");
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

    private async Task HandleAsync(InboundRun run, HttpListenerContext context)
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
            if (type is "C2C_MESSAGE_CREATE" or "GROUP_AT_MESSAGE_CREATE" or "GROUP_MESSAGE_CREATE")
                MarkWebhookEvent(run);
            var binding = Volatile.Read(ref run.Binding);
            if (QqBindingAttempt.TryClaimEvent(type, data, binding, out var match))
            {
                try { await ReplyAsync(response, new { op = 12, d = 0 }, ct).ConfigureAwait(false); }
                finally
                {
                    // An unsaved robot may close this temporary listener as soon as the pairing completes.
                    if (match != null) binding!.Complete(match);
                }
                return;
            }
            if (!QueueEvent(run, type, data, fromGateway: false)) { response.StatusCode = 503; return; }
        }
        await ReplyAsync(response, new { op = 12, d = 0 }, ct).ConfigureAwait(false);
    }

    private bool DispatchGatewayEvent(InboundRun run, string? type, JsonElement data, bool bindingOnly)
    {
        var binding = Volatile.Read(ref run.Binding);
        if (QqBindingAttempt.TryClaimEvent(type, data, binding, out var match))
        {
            if (match != null) binding!.Complete(match);
            return true;
        }
        return bindingOnly || QueueEvent(run, type, data, fromGateway: true);
    }

    private bool QueueEvent(InboundRun run, string? type, JsonElement data, bool fromGateway)
    {
        var message = type switch
        {
            "C2C_MESSAGE_CREATE" => ReadMessage(data, group: false),
            "GROUP_AT_MESSAGE_CREATE" when _onGroupMessage != null => ReadMessage(data, group: true),
            "GROUP_MESSAGE_CREATE" when _onGroupMessage != null => ReadMessage(data, group: true, fullGroup: true),
            "INTERACTION_CREATE" when fromGateway && _onInteraction != null => ReadPrivateInteraction(data),
            _ => null,
        };
        if (message == null) return true;
        if (message.GroupSender is not { } sender || _acceptGroupMessage?.Invoke(sender, message.Text) == true)
            return QueueMessage(run, message, fromGateway);
        if (QqCommandText.IsIdentityRequest(message.Text))
            Report("未处理 QQ 群聊 ID 请求：群聊指令未启用。");
        return true;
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
            if (!IsMentionOfThisBot(data, mentionedId, directed: !fullGroup)) return null;
            if (mentionedId != null)
                text = text[(end + 1)..].TrimStart();
            if (string.IsNullOrWhiteSpace(text) || fullGroup && !QqCommandText.IsPublicRequest(text)) return null;
        }
        var ext = Member(Member(data, "message_scene"), "ext");
        string? index = null;
        if (ext.ValueKind == JsonValueKind.Array)
            foreach (var item in ext.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } value && value.StartsWith("msg_idx=", StringComparison.Ordinal))
                { index = value[8..]; break; }
        if (!VisibleAscii(index, 256)) index = Int(data, "msg_seq")?.ToString(CultureInfo.InvariantCulture) ?? "";
        // A public request can arrive through both group event envelopes with different indices.
        if (group && QqCommandText.IsPublicRequest(text)) index = "";
        return new(openId!, text, id!, index!, groupOpenId);
    }

    internal static string? LeadingMention(string text, int end)
    {
        if (end <= 2) return null;
        if (text.StartsWith("<@", StringComparison.Ordinal)) return text[(text[2] == '!' ? 3 : 2)..end];
        const string prefix = "<qqbot-at-user id=\"";
        if (end <= prefix.Length || !text.StartsWith(prefix, StringComparison.Ordinal) || text[end - 1] != '/') return null;
        var value = text.AsSpan(prefix.Length, end - prefix.Length - 1).TrimEnd();
        return value is { Length: > 1 } && value[^1] == '"' ? value[..^1].ToString() : null;
    }

    internal static bool IsMentionOfThisBot(JsonElement data, string? mentionedId, bool directed = false)
    {
        if (Member(data, "mention_everyone").ValueKind == JsonValueKind.True ||
            mentionedId != null && (!ValidOpenId(mentionedId) || mentionedId.Equals("all", StringComparison.OrdinalIgnoreCase)))
            return false;
        var mentions = Member(data, "mentions");
        // Tencent's directed @ event may omit mentions. Full-group delivery needs an explicit self mention.
        if (mentions.ValueKind != JsonValueKind.Array || mentions.GetArrayLength() == 0) return directed;
        if (mentions.GetArrayLength() != 1) return false;
        var mention = mentions[0];
        if (mention.ValueKind != JsonValueKind.Object) return false;
        var self = Member(mention, "is_you").ValueKind;
        if (self != JsonValueKind.True && !(directed && self == JsonValueKind.Undefined)) return false;
        var scope = Member(mention, "scope");
        if (scope.ValueKind != JsonValueKind.Undefined && String(mention, "scope") != "single") return false;
        var memberId = String(mention, "member_openid");
        var id = String(mention, "id");
        if (string.Equals(memberId, "all", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, "all", StringComparison.OrdinalIgnoreCase)) return false;
        if (mentionedId == null) return directed || String(mention, "scope") == "single";
        return memberId == mentionedId || id == mentionedId || (directed && memberId == null && id == null);
    }

    private bool QueueMessage(InboundRun run, Inbound message, bool fromGateway)
    {
        lock (_lifecycle)
        {
            if (!ReferenceEquals(_active, run)) return false;
            long now = _now().ToUnixTimeSeconds();
            while (run.Expirations.TryPeek(out var entry) && entry.Until < now)
            {
                run.Expirations.Dequeue();
                run.Seen.Remove(entry.Key);
                var expired = (entry.Key.Group, entry.Key.User, entry.Key.Message, entry.Key.Interaction);
                var previous = run.Sources[expired];
                if (previous.Count == 1) run.Sources.Remove(expired);
                else run.Sources[expired] = (previous.Gateway, previous.Count - 1);
            }
            var key = (message.GroupOpenId, message.OpenId, message.MessageId, message.Index, message.Interaction);
            var origin = (message.GroupOpenId, message.OpenId, message.MessageId, message.Interaction);
            var firstSource = run.Sources.GetValueOrDefault(origin);
            if (run.Seen.ContainsKey(key) || firstSource.Count != 0 && firstSource.Gateway != fromGateway) return true;
            if (run.Suspended || run.Seen.Count >= MaximumRememberedMessages || !run.Queue.Writer.TryWrite(message)) return false;
            run.PendingDispatches++;
            long until = now + 2 * CallbackSkewSeconds;
            run.Seen.Add(key, until);
            run.Sources[origin] = (fromGateway, firstSource.Count + 1);
            run.Expirations.Enqueue((key, until));
            return true;
        }
    }

    private async Task DispatchAsync(InboundRun run)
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
                        if (_onGroupMessage != null && _acceptGroupMessage?.Invoke(sender, message.Text) == true)
                            await _onGroupMessage(sender, message.Text, message.MessageId, ct).ConfigureAwait(false);
                    }
                    else if (message.Interaction)
                    {
                        await AcknowledgeInteractionAsync(message.MessageId, ct).ConfigureAwait(false);
                        await _onInteraction!(message.OpenId, message.Text, message.MessageId, ct).ConfigureAwait(false);
                    }
                    else await _onMessage(message.OpenId, message.Text, message.MessageId, ct).ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested) { return; }
                catch (Exception) { Report(message.GroupOpenId == null ? "处理 QQ 私聊消息失败。" : "处理 QQ 群聊消息失败。"); }
                finally { lock (_lifecycle) { run.PendingDispatches--; } }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
    }

    internal Task SendTextAsync(string openId, string text, string? msgId, CancellationToken ct, int? msgSeq = null)
        => SendTextAsync(new QqDestination(QqDestinationKind.Personal, openId), text, msgId, ct, msgSeq: msgSeq);

    internal async Task SendTextAsync(QqDestination recipient, string text, string? msgId, CancellationToken ct,
        Func<bool>? authorized = null, int? msgSeq = null, bool interaction = false)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumTextLength) throw new ArgumentException("QQ 消息文字须为 1–2000 字符。", nameof(text));
        using var lifetime = LinkLifetime(ct);
        var fields = MessageFields(0, msgId, msgSeq, interaction);
        fields["content"] = text;
        await SendMessageAsync(RecipientPath(recipient), fields, lifetime.Token, authorized).ConfigureAwait(false);
    }

    internal bool MatchesSecret(string secret) => secret.Length == 0 || string.Equals(secret, _secret, StringComparison.Ordinal);

    internal async Task<QqBindingMatch> BindAsync(Action<string> showCode, CancellationToken ct,
        Func<Uri, CancellationToken, Task<WebSocket>>? connect = null, TimeSpan? verificationTimeout = null)
    {
        using var lifetime = LinkLifetime(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var verificationTime = verificationTimeout ?? TimeSpan.FromMinutes(1);
        var binding = new QqBindingAttempt(verificationTime, deadline.Token);
        InboundRun run;
        lock (_lifecycle)
        {
            run = _active ?? throw new InvalidOperationException("QQ 机器人未运行。");
            lifetime.Token.ThrowIfCancellationRequested();
            if (run.Binding != null) throw new InvalidOperationException("该机器人已有正在进行的绑定。");
            Volatile.Write(ref run.Binding, binding);
        }

        Task? temporaryGateway = null;
        bool issued = false;
        try
        {
            if (!run.ReceiveGateway) temporaryGateway = ListenTemporarilyAsync();
            await WaitForIngressAsync(run, temporaryGateway, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            deadline.CancelAfter(verificationTime);
            binding.Start();
            issued = true;
            showCode(binding.Code);

            if (temporaryGateway != null && run.Listener == null)
            {
                var winner = await Task.WhenAny(binding.Received, temporaryGateway).WaitAsync(deadline.Token).ConfigureAwait(false);
                if (winner == temporaryGateway && !binding.Received.IsCompleted)
                    await temporaryGateway.ConfigureAwait(false);
            }
            var match = await binding.Received.WaitAsync(deadline.Token).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            return match;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            string? issue;
            lock (_lifecycle) issue = run.GatewayIssue;
            throw new TimeoutException(issued ? "未收到 QQ 绑定消息。请确认私聊的是该机器人，再生成绑定 ID。"
                : "QQ 接收通道尚未就绪。" + (issue == null ? "" : " " + issue));
        }
        finally
        {
            if (temporaryGateway != null)
            {
                await deadline.CancelAsync().ConfigureAwait(false);
                try { await temporaryGateway.ConfigureAwait(false); }
                catch (Exception) { /* Result already determined by the binding or authenticated callback. */ }
                SetGatewayState(run, ready: false);
            }
            lock (_lifecycle) Volatile.Write(ref run.Binding, null);
        }

        async Task ListenTemporarilyAsync()
        {
            try
            {
                var endpoint = await GetGatewayAsync(deadline.Token).ConfigureAwait(false);
                using var socket = await (connect ?? ConnectGatewayAsync)(endpoint.Address, deadline.Token).ConfigureAwait(false);
                await QqGateway.ListenAsync(socket, endpoint.Token.Value, new(),
                    () => SetGatewayState(run, ready: true),
                    (type, data) => DispatchGatewayEvent(run, type, data, bindingOnly: true),
                    deadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (!deadline.IsCancellationRequested)
            {
                SetGatewayState(run, ready: false, GatewayFailure(error), stopped: true);
                throw new InvalidOperationException(GatewayFailure(error));
            }
        }
    }

    private async Task WaitForIngressAsync(InboundRun run, Task? temporaryGateway, CancellationToken ct)
    {
        while (true)
        {
            Task change;
            lock (_lifecycle)
            {
                if (run.GatewayReady || run.WebhookReceivedEvent) return;
                if (run.GatewayStopped && run.Listener == null)
                    throw new InvalidOperationException(run.GatewayIssue ?? "QQ 网关未就绪。");
                change = run.ReadinessChanged.Task;
            }
            if (temporaryGateway != null && run.Listener == null)
            {
                if (await Task.WhenAny(change, temporaryGateway).WaitAsync(ct).ConfigureAwait(false) == temporaryGateway)
                    await temporaryGateway.ConfigureAwait(false);
            }
            else await change.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private void MarkWebhookEvent(InboundRun run)
    {
        lock (_lifecycle)
        {
            if (!ReferenceEquals(_active, run) || run.WebhookReceivedEvent) return;
            run.WebhookReceivedEvent = true;
            SignalReadinessChanged(run);
        }
        ReportReceiver("QQ 本机回调已收到验签通过的消息事件。");
    }

    private void SetGatewayState(InboundRun run, bool ready, string? issue = null, bool stopped = false, bool interactions = false)
    {
        lock (_lifecycle)
        {
            if (!ReferenceEquals(_active, run)) return;
            run.GatewayReady = ready;
            run.InteractionReady = ready && interactions;
            run.GatewayIssue = issue;
            run.GatewayStopped = stopped;
            SignalReadinessChanged(run);
        }
    }

    private static void SignalReadinessChanged(InboundRun run)
    {
        run.ReadinessChanged.TrySetResult();
        run.ReadinessChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task MaintainGatewayAsync(InboundRun run, Func<Uri, CancellationToken, Task<WebSocket>> connect)
    {
        int[] delays = [1, 2, 5, 10, 30, 60];
        var session = new QqGateway.Session();
        var ct = run.Lifetime.Token;
        int failures = 0;
        bool receiveInteractions = _onInteraction != null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshake.CancelAfter(TimeSpan.FromSeconds(25));
                Authorization? authorization = null;
                long connectedAt = 0;
                try
                {
                    var endpoint = await GetGatewayAsync(handshake.Token).ConfigureAwait(false);
                    authorization = endpoint.Token;
                    using var socket = await connect(endpoint.Address, handshake.Token).ConfigureAwait(false);
                    await QqGateway.ListenAsync(socket, authorization.Value, session, () =>
                    {
                        handshake.CancelAfter(Timeout.InfiniteTimeSpan);
                        connectedAt = Stopwatch.GetTimestamp();
                        SetGatewayState(run, ready: true, interactions: receiveInteractions);
                        ReportGateway("QQ 网关已连接，正在接收消息。");
                    }, (type, data) => DispatchGatewayEvent(run, type, data, bindingOnly: false), handshake.Token, receiveInteractions).ConfigureAwait(false);
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    string issue = GatewayFailure(error);
                    int? closeCode = (error as QqGateway.Disconnected)?.CloseCode;
                    bool stopped = closeCode is 4914 or 4915;
                    SetGatewayState(run, ready: false, issue, stopped);
                    if (receiveInteractions && connectedAt == 0 && (closeCode is 4013 or 4014 ||
                        error is QqGateway.Disconnected { RetryDelaySeconds: 3 } && session.Id == null))
                    {
                        // Retry the legacy private-message subscription if the application cannot subscribe to button events.
                        receiveInteractions = false;
                        session.Reset();
                        ReportGateway("QQ 交互事件暂不可用，正在重连文本消息通道。");
                    }
                    if (stopped)
                    {
                        ReportGateway($"QQ 网关已停止接收 · {issue}");
                        return;
                    }
                    if (closeCode is 4004 or 4006 or 4007 or 4009 or >= 4900 and <= 4913)
                    {
                        session.Reset();
                        if (authorization != null) Interlocked.CompareExchange(ref _token, null, authorization);
                    }
                    if (connectedAt != 0 && Stopwatch.GetElapsedTime(connectedAt) >= TimeSpan.FromSeconds(5))
                        failures = 0;
                    int delay = closeCode == 4008 || error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                        ? 60 : Math.Max(delays[Math.Min(failures, delays.Length - 1)], (error as QqGateway.Disconnected)?.RetryDelaySeconds ?? 0);
                    failures = Math.Min(failures + 1, delays.Length - 1);
                    ReportGateway($"QQ 网关离线 · {issue}。{delay} 秒后重连。");
                    await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
    }

    private static string GatewayFailure(Exception error) => error switch
    {
        QqGateway.Disconnected { CloseCode: 4004 } => "关闭码 4004，访问凭证失效",
        QqGateway.Disconnected { CloseCode: 4008 } => "关闭码 4008，网关限制连接频率",
        QqGateway.Disconnected { CloseCode: 4914 } => "关闭码 4914，机器人不可用或仅限沙箱",
        QqGateway.Disconnected { CloseCode: 4915 } => "关闭码 4915，机器人已被封禁",
        QqGateway.Disconnected closed => closed.Message.TrimEnd('。'),
        OperationCanceledException => "等待网关握手超时",
        HttpRequestException => LookupFailure(error),
        WebSocketException socket => $"WebSocket 建联或接收失败（{socket.WebSocketErrorCode}）",
        JsonException or InvalidDataException => "QQ 网关地址或消息格式无效",
        _ => $"接收失败（{error.GetType().Name}）"
    };

    private async Task<(Uri Address, Authorization Token)> GetGatewayAsync(CancellationToken ct)
    {
        var token = await AccessTokenAsync(ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, "gateway"));
        AddAuthorization(request, token);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            Interlocked.CompareExchange(ref _token, null, token);
        using var body = await ReadApiResultAsync(response, "获取 QQ 网关", ct).ConfigureAwait(false);
        if (!Uri.TryCreate(String(body.RootElement, "url"), UriKind.Absolute, out var address) ||
            address.Scheme != "wss" || address.IdnHost is not ("api.bot.qq.com" or "api.sgroup.qq.com" or "sandbox.api.sgroup.qq.com") ||
            !address.IsDefaultPort || address.UserInfo.Length != 0 || address.Fragment.Length != 0)
            throw new InvalidDataException("QQ 网关地址无效。");
        return (address, token);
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

    internal Task SendImageAsync(string openId, byte[] jpeg, string? msgId, CancellationToken ct,
        Func<bool>? authorized = null, int? msgSeq = null, bool interaction = false)
        => SendImageAsync(new QqDestination(QqDestinationKind.Personal, openId), jpeg, msgId, ct, authorized, msgSeq, interaction);

    internal async Task SendImageAsync(QqDestination recipient, byte[] jpeg, string? msgId, CancellationToken ct,
        Func<bool>? authorized = null, int? msgSeq = null, bool interaction = false)
    {
        if (!IsSupportedImage(jpeg))
            throw new ArgumentException("QQ 图片须为 5 MB 内的 JPEG。", nameof(jpeg));
        using var lifetime = LinkLifetime(ct);
        string path = RecipientPath(recipient);
        var fields = MessageFields(7, msgId, msgSeq, interaction);
        if (recipient.Kind == QqDestinationKind.Group) fields["content"] = " ";
        string stage = "QQ 图片上传";
        try
        {
            using var upload = await ApiAsync(path + "/files",
                new { file_type = 1, file_name = "image.jpg", file_data = Convert.ToBase64String(jpeg), srv_send_msg = false },
                lifetime.Token, authorized).ConfigureAwait(false);
            if (String(upload.RootElement, "file_info") is not { Length: > 0 } info)
                throw new InvalidDataException("QQ 图片上传未返回文件信息。");
            fields["media"] = new { file_info = info };
            stage = "QQ 图片消息发送";
            await SendMessageAsync(path, fields, lifetime.Token, authorized).ConfigureAwait(false);
        }
        catch (Exception error) when (!lifetime.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            string detail = error switch
            {
                OperationCanceledException => "等待 QQ 回执超时",
                InvalidDataException => "QQ 未返回有效回执",
                HttpRequestException { StatusCode: not null } => LookupFailure(error),
                _ => "与 QQ 的连接中断",
            };
            throw new ImageDeliveryException($"{stage}未获确认（{detail}）。", error);
        }
    }

    private CancellationTokenSource LinkLifetime(CancellationToken caller)
    {
        lock (_lifecycle)
        {
            var lifetime = _active?.Lifetime ?? throw new InvalidOperationException("QQ 机器人未运行。");
            return CancellationTokenSource.CreateLinkedTokenSource(caller, lifetime.Token);
        }
    }

    private Dictionary<string, object> MessageFields(int type, string? id, int? msgSeq, bool interaction = false)
    {
        var fields = new Dictionary<string, object> { ["msg_type"] = type };
        if (!string.IsNullOrEmpty(id))
        {
            if (!VisibleAscii(id, 512)) throw new ArgumentException("QQ 回复消息编号无效。", nameof(id));
            fields[interaction ? "event_id" : "msg_id"] = id;
            if (!interaction)
            {
                if (msgSeq is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(msgSeq));
                fields["msg_seq"] = msgSeq ?? (int)(unchecked((uint)(Interlocked.Increment(ref _messageSequence) - 1)) % 65535) + 1;
            }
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
        int code = result == null ? 0 : ReadBusinessErrorCode(result.RootElement);
        if (response.IsSuccessStatusCode && code == 0 && result != null) return result;
        result?.Dispose();
        throw new ApiException(operation, code, response.StatusCode);
    }

    private static int ReadBusinessErrorCode(JsonElement result)
    {
        int? detail = ReadCode("err_code");
        return detail is int value && value != 0 ? value : ReadCode("code") ?? 0;

        int? ReadCode(string name) => Int(result, name) ??
            (int.TryParse(String(result, name), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int code) ? code : null);
    }

    internal static string LookupFailure(Exception error) => error switch
    {
        ApiException { StatusCode: { } status, Code: not 0 } api => $"HTTP {(int)status} · QQ 错误码 {api.Code}",
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
        InvalidDataException => "QQ 接口未返回有效的发送确认",
        _ => error.GetType().Name,
    };

    internal static string ScreenshotFailure(Exception error) => error switch
    {
        ImageDeliveryException => error.Message,
        ArgumentException { ParamName: "jpeg" } => "图片格式或大小不符合 QQ 要求（JPEG，最大 5 MB）。",
        InvalidOperationException { Message: "会话未上线。" or "目标 Windows 会话尚未上线。" } => "目标 Windows 会话尚未上线。",
        InvalidOperationException { Message: "会话采集代理未就绪。" or "会话采集代理尚未就绪。" } => "会话采集代理未就绪，请在 SoulLink 设置中检查引擎与代理版本。",
        InvalidOperationException { Message: "QQ 操作授权已变更。" or "没有该会话的截图权限。" or "没有该本机账号的截图权限。" or "会话或截图权限已变更。" } =>
            "该对话的会话或截图授权已变化。",
        OperationCanceledException { Message: "目标 Windows 登录已变更。" or "会话或截图授权已变更。" } => error.Message,
        InvalidOperationException { Message: "目标代理暂时无法受理截图。" or "目标 Windows 桌面未返回可用截图。请确认会话已解锁。" or "主会话未返回可用截图。" } => error.Message,
        InvalidOperationException { Message: "目标 Windows 桌面持续返回全黑帧，未发送截图。" or "目标 Windows 桌面的内容受保护，无法截图。"
            or "无法访问目标 Windows 桌面，请确认会话已连接且解锁。" or "目标 Windows 桌面没有可用的受保护采集后端。"
            or "目标 Windows 桌面暂未返回可用的截图帧，请稍后重试。" or "JPEG 编码未保留桌面可见内容，未发送截图。" } => error.Message,
        InvalidOperationException { Message: "无法核实当前会话的采集代理。" or "目标在另一台电脑，局域网手动代理尚未提供会话截图。" or "QQ 机器人未运行。" } => error.Message,
        OperationCanceledException or TimeoutException => "等待会话截图超时。",
        _ => "未能从目标会话取得画面，请查看 SoulLink 的会话代理状态。",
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

    private void ReportGateway(string value)
    {
        try { (_gatewayStatus ?? _status)(value); }
        catch { /* A UI observer cannot interrupt the gateway. */ }
    }

    private void ReportReceiver(string value)
    {
        try { (_receiverStatus ?? _status)(value); }
        catch { /* A UI observer cannot interrupt the callback service. */ }
    }
}

internal static class QqCommandText
{
    internal static string Normalize(string raw) => raw.Trim().TrimStart('/', '／').Trim();

    internal static bool IsHelpRequest(string raw) => Normalize(raw) is "菜单" or "帮助";

    internal static bool IsPublicRequest(string raw) => IsIdentityRequest(raw) || IsHelpRequest(raw);

    internal static bool IsIdentityRequest(string raw)
    {
        string text = Normalize(raw);
        if (text == "绑定") return true;
        if (!text.EndsWith("ID", StringComparison.OrdinalIgnoreCase)) return false;
        return text[..^2].TrimEnd() is "我的" or "获取";
    }
}
