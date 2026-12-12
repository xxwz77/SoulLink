using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SoulLink.Relay;
using SoulLink.RemoteProtocol;

namespace SoulLink.Services;

internal static partial class RemoteDeviceTunnel
{
    private sealed record Request(string? RequestId, string? Method, string? Path, string? Query, string? Body,
        int? VideoBitrateKbps, SessionTrustHost.Scope? SessionTrust);
    private sealed record AgentInfo(bool Ok, string? Account, int Session, int Pid, int Port, bool RemoteControlEnabled,
        bool CloudEncoding);
    private sealed record AgentCursor(double Nx, double Ny, bool Visible);
    private sealed record AgentResult(bool Ok, AgentCursor? Cursor, string? State, string? Mask);
    private sealed record ReplyHeader(int Status, string ContentType,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? CloudEncoding);

    internal sealed class CloudRelayRate(int? bitrate)
    {
        private readonly object _sync = new();
        private long _revision;
        private int? _bitrate = bitrate;
        internal event Action? Updated;

        internal (long Revision, int? Bitrate) Snapshot()
        {
            lock (_sync) return (_revision, _bitrate);
        }

        internal void Set(int? next)
        {
            lock (_sync)
            {
                if (_bitrate == next) return;
                _bitrate = next;
                _revision++;
            }
            Updated?.Invoke();
        }
    }

    private const int EnvelopeLimit = 768 * 1024;
    private const int ConcurrentLimit = 24;
    private const int StreamLimit = 4;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HttpMessageInvoker SocketTransport = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(12)
    });
    private static readonly HttpClient LocalAgent = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 64 * 1024
    };
    private static readonly HttpClient LocalFeatures = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 16 * 1024 * 1024
    };

    internal static async Task RunAsync(Uri endpoint, string deviceId, string deviceToken,
        Func<(bool CanLive, bool CanControl)> permissions, CloudRelayRate rate, WebHost.OfficialRelayLease localFeatures,
        Action<Action> connected, CancellationToken ct)
    {
        if (!RemoteLink.IsIdentifier(deviceId)) throw new InvalidOperationException("设备编号无效。");
        Uri root = new UriBuilder(endpoint) { Scheme = "wss", Port = endpoint.Port }.Uri;
        Uri controlUri = new(root, $"/api/remote/tunnel/{deviceId}/control");
        using var control = await ConnectAsync(controlUri, deviceToken, ct, controlChannel: true).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var cloudStreams = new CloudStreams(rate);
        Task rateUpdates = cloudStreams.ApplyRatesAsync(permissions, linked.Token);
        Task experimentalUpdates = PublishExperimentalStateAsync(control, linked.Token);
        Task lanUpdates = RemoteLink.PublishLanAddressAsync(endpoint, deviceId, deviceToken, linked.Token);
        Task trustUpdates = RemoteLink.PublishSessionTrustAsync(endpoint, deviceId, deviceToken, linked.Token);
        var active = new List<(Task Task, bool Stream)>();
        try
        {
            connected(control.Abort);
            while (control.State == WebSocketState.Open)
            {
                byte[]? json = await ReceiveMessageAsync(control, linked.Token).ConfigureAwait(false);
                if (json == null) break;
                Request? request;
                try { request = JsonSerializer.Deserialize<Request>(json, Json); }
                catch (JsonException) { continue; }
                if (request == null || !RemoteLink.IsIdentifier(request.RequestId)) continue;

                active.RemoveAll(job => job.Task.IsCompleted);
                var reply = new Uri(root, $"/api/remote/tunnel/{deviceId}/reply/{request.RequestId}");
                bool stream = request.Path == "/stream";
                bool overloaded = active.Count >= ConcurrentLimit ||
                    (stream && active.FindAll(job => job.Stream).Count >= StreamLimit);
                var work = ReplyAsync(reply, deviceToken, request, permissions, cloudStreams, localFeatures, overloaded, linked.Token);
                if (overloaded) await work.ConfigureAwait(false);
                else active.Add((work, stream));
            }
        }
        finally
        {
            linked.Cancel();
            foreach (var job in active) await job.Task.ConfigureAwait(false);
            await Task.WhenAll(rateUpdates, experimentalUpdates, lanUpdates, trustUpdates).ConfigureAwait(false);
        }
    }

    private static async Task ReplyAsync(Uri replyUri, string deviceToken, Request request,
        Func<(bool CanLive, bool CanControl)> permissions,
        CloudStreams cloudStreams, WebHost.OfficialRelayLease localFeatures, bool overloaded, CancellationToken tunnelLifetime)
    {
        // A queued workbench job can outlive its reply. Its grant belongs to this control connection.
        (bool CanLive, bool CanControl) TunnelPermissions() => tunnelLifetime.IsCancellationRequested ? default : permissions();
        try
        {
            using var reply = await ConnectAsync(replyUri, deviceToken, tunnelLifetime).ConfigureAwait(false);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(tunnelLifetime);
            Task peer = WatchReplyAsync(reply, lifetime);
            try
            {
                await RespondAsync(reply, request, TunnelPermissions, cloudStreams, localFeatures, overloaded, lifetime.Token).ConfigureAwait(false);
                using var closeTimeout = CancellationTokenSource.CreateLinkedTokenSource(tunnelLifetime);
                closeTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                await reply.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", closeTimeout.Token).ConfigureAwait(false);
                // Keep the pending receive alive for the relay's close acknowledgement.
                await peer.WaitAsync(closeTimeout.Token).ConfigureAwait(false);
            }
            finally
            {
                lifetime.Cancel();
                await peer.ConfigureAwait(false);
            }
        }
        catch (Exception) { }
    }

    private static async Task RespondAsync(ClientWebSocket reply, Request request, Func<(bool CanLive, bool CanControl)> permissions,
        CloudStreams cloudStreams, WebHost.OfficialRelayLease localFeatures, bool overloaded, CancellationToken ct)
    {
        if (overloaded)
        {
            await ErrorAsync(reply, 429, "本机连接繁忙。", ct).ConfigureAwait(false);
            return;
        }
        SessionTrustHost.Target? trusted = null;
        if (request.SessionTrust is { } grant)
        {
            trusted = SessionTrustHost.Resolve(grant);
            if (trusted == null)
            {
                await ErrorAsync(reply, 403, "授信会话已变更或不可用。", ct).ConfigureAwait(false);
                return;
            }
            if (request.Method == "GET" && request.Path == "/api/session-trust/logs")
            {
                if (grant.Access != "full" || !grant.AllowLogs || !permissions().CanControl)
                    await ErrorAsync(reply, 403, "此会话未授予日志下载权限。", ct).ConfigureAwait(false);
                else
                    await SendTrustedLogsAsync(reply, grant, trusted, request.Query, ct).ConfigureAwait(false);
                return;
            }
        }
        if (request.Method == null || request.Path == null ||
            !RemoteFeatureRoutes.TryMatch(request.Method, request.Path, out var route))
        {
            await ErrorAsync(reply, 404, "远程设备未开放此功能。", ct).ConfigureAwait(false);
            return;
        }
        if (!RemoteFeatureRoutes.TryNormalizeQuery(route, request.Query, out var query, out var values))
        {
            await ErrorAsync(reply, 400, "远程功能查询参数无效。", ct).ConfigureAwait(false);
            return;
        }
        if (request.SessionTrust is { } scope && trusted != null)
        {
            if (!SessionTrustHost.Allows(scope, trusted, route, values))
            {
                await ErrorAsync(reply, 403, "授权不包括该会话或操作。", ct).ConfigureAwait(false);
                return;
            }
            if (scope.Access == "view")
            {
                var ownerPermissions = permissions;
                permissions = () => (ownerPermissions().CanLive, false);
            }
        }
        var (canLive, canControl) = permissions();
        if ((route.RequiresVip && !canLive) || (route.RequiresControl && !canControl))
        {
            await ErrorAsync(reply, 403, "当前账号没有此设备功能的权限。", ct).ConfigureAwait(false);
            return;
        }
        if (!TryBody(route, request.Body, out var body, out var json))
        {
            await ErrorAsync(reply, 400, "请求正文格式或大小无效。", ct).ConfigureAwait(false);
            return;
        }

        using (json)
        {
            if (route.Path is "/api/session-trust/workbench" or "/api/session-trust/workbench/item" or "/api/session-trust/workbench/save")
            {
                if (request.SessionTrust is not { Access: "full" } workbenchScope || trusted == null || !permissions().CanControl)
                    await ErrorAsync(reply, 403, "当前会话未授权工作台设置。", ct).ConfigureAwait(false);
                else
                    await SendJsonAsync(reply, 200, await WebServer.TrustedWorkbenchAsync(route.Path, values,
                        json?.RootElement ?? default, workbenchScope, trusted, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                return;
            }
            switch (route.Kind)
            {
                case RemoteFeatureKind.Status:
                    await SendJsonAsync(reply, 200, WebServer.RemoteStatus(), ct).ConfigureAwait(false);
                    break;
                case RemoteFeatureKind.Sessions:
                    var overview = await WebServer.RemoteOverviewAsync(values.ContainsKey("picks"), canLive, canControl)
                        .ConfigureAwait(false);
                    if (trusted != null)
                    {
                        var filtered = new JsonArray();
                        if (overview["sessions"] is JsonArray all)
                            foreach (var item in all.OfType<JsonObject>())
                                if (item["id"]?.GetValue<string>() == trusted.Id &&
                                    item["sessionId"]?.GetValue<int>() == trusted.SessionId)
                                    filtered.Add(item.DeepClone());
                        overview = new JsonObject
                        {
                            ["ok"] = true, ["snapshotComplete"] = true, ["sessions"] = filtered,
                            ["remoteFeatures"] = canControl, ["remoteFeatureWrites"] = canControl
                        };
                    }
                    await SendJsonAsync(reply, 200, overview, ct).ConfigureAwait(false);
                    break;
                case RemoteFeatureKind.StreamDiagnostics:
                    int diagnosticSession = int.Parse(values["sessionId"], CultureInfo.InvariantCulture);
                    if (trusted != null && WebServer.FindRemoteAgent(diagnosticSession)?.AccountId != trusted.Id)
                    {
                        await ErrorAsync(reply, 403, "代理不属于该授信会话。", ct).ConfigureAwait(false);
                        break;
                    }
                    var diagnostics = await WebServer.LiveDiagnosticsAsync(diagnosticSession, ct, preferCloud: true).ConfigureAwait(false);
                    if (!permissions().CanLive)
                        await ErrorAsync(reply, 403, "当前账号没有远程直播权限。", ct).ConfigureAwait(false);
                    else
                        await SendJsonAsync(reply, 200, diagnostics, ct).ConfigureAwait(false);
                    break;
                case RemoteFeatureKind.Stream:
                case RemoteFeatureKind.StreamInput:
                case RemoteFeatureKind.StreamIdr:
                    await ProxyAgentAsync(reply, route.Kind, int.Parse(values["sessionId"], CultureInfo.InvariantCulture),
                        body, request.VideoBitrateKbps, cloudStreams, permissions, ct, trusted?.Id)
                        .ConfigureAwait(false);
                    break;
                default:
                    await ProxyFeatureAsync(reply, route, request.Method, query, values, body, json?.RootElement ?? default,
                        permissions, localFeatures, ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    private static async Task SendTrustedLogsAsync(ClientWebSocket reply, SessionTrustHost.Scope scope,
        SessionTrustHost.Target target, string? query, CancellationToken ct)
    {
        string? selector = query?.TrimStart('?');
        if (selector is not { Length: 14 } || !selector.StartsWith("day=", StringComparison.Ordinal) ||
            !DateTime.TryParseExact(selector[4..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            await ErrorAsync(reply, 400, "日志日期无效。", ct).ConfigureAwait(false);
            return;
        }
        FileStream? source;
        try { source = await SessionTrustHost.CollectLogsAsync(target, day, ct).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            source = null;
        }
        await using var zip = source;
        if (zip == null || SessionTrustHost.Resolve(scope) != target)
        {
            await ErrorAsync(reply, 404, "该会话没有可验证的当日日志。", ct).ConfigureAwait(false);
            return;
        }
        await SendHeaderAsync(reply, 200, "application/zip", ct).ConfigureAwait(false);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await zip.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
            await reply.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
    }

    private static bool TryBody(RemoteFeatureRoute route, string? encoded, out byte[]? body, out JsonDocument? json)
    {
        body = null;
        json = null;
        if (!route.NeedsBody) return string.IsNullOrEmpty(encoded);
        if (string.IsNullOrEmpty(encoded) || encoded.Length > ((route.BodyLimit + 2) / 3) * 4) return false;
        try
        {
            body = Convert.FromBase64String(encoded);
            if (body.Length == 0 || body.Length > route.BodyLimit) return false;
            json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object) return true;
            json.Dispose();
            json = null;
            return false;
        }
        catch (Exception error) when (error is FormatException or JsonException) { return false; }
    }

    private static async Task ProxyFeatureAsync(ClientWebSocket reply, RemoteFeatureRoute route, string method,
        string query, IReadOnlyDictionary<string, string> values, byte[]? body, JsonElement json,
        Func<(bool CanLive, bool CanControl)> permissions, WebHost.OfficialRelayLease localFeatures, CancellationToken ct)
    {
        if (!WebServer.CheckRemoteFeatureTarget(route, values, json, out string reason))
        {
            await ErrorAsync(reply, 403, reason, ct).ConfigureAwait(false);
            return;
        }
        if (route.Path == "/api/workbench" || route.Path.StartsWith("/api/workbench/", StringComparison.Ordinal))
        {
            bool CanWrite() => permissions().CanControl;
            if (route.RequiresControl && !CanWrite())
            {
                await ErrorAsync(reply, 403, "当前账号没有此设备功能的权限。", ct).ConfigureAwait(false);
                return;
            }
            bool includedControl = false;
            bool CanReadWithControl() => includedControl = CanWrite();
            var result = await WebServer.RemoteWorkbenchAsync(method, route.Path, values, json,
                method == "GET" ? CanReadWithControl : CanWrite, ct).ConfigureAwait(false);
            if (includedControl && !CanWrite())
                result = await WebServer.RemoteWorkbenchAsync(method, route.Path, values, json, () => false, ct).ConfigureAwait(false);
            await SendFeatureJsonAsync(reply, 200, JsonSerializer.SerializeToUtf8Bytes(result), ct).ConfigureAwait(false);
            return;
        }

        bool taskEdit = route.Kind is RemoteFeatureKind.TaskRead or RemoteFeatureKind.TaskWrite;
        if (taskEdit && !WebServer.BgiTaskEditEnabled)
        {
            await ErrorAsync(reply, 404, "BGI 任务编辑模块未启用。", ct).ConfigureAwait(false);
            return;
        }
        int port = localFeatures.GetBackendPort(taskEdit, ct);
        if (port == 0)
        {
            await ErrorAsync(reply, 503, "电脑端网页访问或任务编辑服务未启动。", ct).ConfigureAwait(false);
            return;
        }

        var origin = new UriBuilder("http", "127.0.0.1", port).Uri;
        using var request = new HttpRequestMessage(method == "POST" ? HttpMethod.Post : HttpMethod.Get,
            new Uri(origin, route.Path + query));
        request.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
        if (route.Kind is RemoteFeatureKind.MainRead or RemoteFeatureKind.MainWrite or RemoteFeatureKind.TaskRead or RemoteFeatureKind.TaskWrite)
        {
            // The local listeners use the app session for trusted proxy requests.
            string? cookie = App.Config.Settings.WebAuthToken;
            if (!RemoteLink.IsIdentifier(cookie))
            {
                await ErrorAsync(reply, 503, "电脑端网页会话未准备好。", ct).ConfigureAwait(false);
                return;
            }
            request.Headers.Add("Cookie", "soullink_sid=" + cookie);
        }
        if (taskEdit && !await WebHost.WaitForManagedTaskEditAsync(port, ct).ConfigureAwait(false))
        {
            await ErrorAsync(reply, 503, "无法确认运行中的任务编辑服务及其账号绑定。", ct).ConfigureAwait(false);
            return;
        }
        if (body != null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        if (route.RequiresControl && !permissions().CanControl)
        {
            await ErrorAsync(reply, 403, "当前账号没有此设备功能的权限。", ct).ConfigureAwait(false);
            return;
        }
        if (route.Kind == RemoteFeatureKind.TaskWrite && !WebServer.CheckRemoteFeatureTarget(route, values, json, out reason))
        {
            await ErrorAsync(reply, 403, reason, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            using var response = await LocalFeatures.SendAsync(request, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 || response.Content.Headers.ContentType?.MediaType != "application/json")
            {
                await ErrorAsync(reply, status is >= 400 and <= 599 ? status : 502,
                    "电脑端功能接口没有返回有效的数据。", ct).ConfigureAwait(false);
                return;
            }

            var payload = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            payload = WebServer.RemoteFeatureJson(route, permissions().CanControl, payload);
            await SendFeatureJsonAsync(reply, status, payload, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            await ErrorAsync(reply, 502, "电脑端功能接口没有响应或数据无效。", ct).ConfigureAwait(false);
        }
    }

    private static async Task SendFeatureJsonAsync(ClientWebSocket reply, int status, byte[] payload, CancellationToken ct)
    {
        await SendHeaderAsync(reply, status, "application/json; charset=utf-8", ct).ConfigureAwait(false);
        for (int offset = 0; offset < payload.Length; offset += 32 * 1024)
            await reply.SendAsync(payload.AsMemory(offset, Math.Min(payload.Length - offset, 32 * 1024)),
                WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
    }

    private static async Task WatchReplyAsync(ClientWebSocket socket, CancellationTokenSource lifetime)
    {
        byte[] buffer = new byte[256];
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), lifetime.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
        finally { lifetime.Cancel(); }
    }

    private static async Task ProxyAgentAsync(ClientWebSocket reply, RemoteFeatureKind kind, int session, byte[]? body,
        int? videoBitrate, CloudStreams cloudStreams, Func<(bool CanLive, bool CanControl)> permissions,
        CancellationToken ct, string? trustedTarget = null)
    {
        bool stream = kind == RemoteFeatureKind.Stream;
        bool input = kind == RemoteFeatureKind.StreamInput;

        var target = WebServer.FindRemoteAgent(session);
        if (target == null || (trustedTarget != null && target.Value.AccountId != trustedTarget))
        {
            await ErrorAsync(reply, 403, "目标会话离线或未开启远控。", ct).ConfigureAwait(false);
            return;
        }

        var agent = target.Value;
        var cloudTarget = new CloudTarget(session, agent);
        long rateRevision = cloudStreams.RateRevision;
        Uri origin = new UriBuilder("http", "127.0.0.1", agent.Port).Uri;
        using var localTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        localTimeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var proof = AgentRequest(HttpMethod.Get, new Uri(origin, "/api/info"), agent.Token, null);
        AgentInfo? identity;
        try
        {
            using var proofResponse = await LocalAgent.SendAsync(proof, localTimeout.Token).ConfigureAwait(false);
            identity = proofResponse.IsSuccessStatusCode
                ? JsonSerializer.Deserialize<AgentInfo>(
                    await proofResponse.Content.ReadAsStringAsync(localTimeout.Token).ConfigureAwait(false), Json)
                : null;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException)
        {
            identity = null;
        }
        if (identity == null || !identity.Ok || !identity.RemoteControlEnabled || identity.Pid != agent.Pid ||
            identity.Port != agent.Port || identity.Session != session ||
            !string.Equals(identity.Account, agent.AccountId, StringComparison.OrdinalIgnoreCase) ||
            WebServer.FindRemoteAgent(session) != target)
        {
            await ErrorAsync(reply, 502, "无法验证目标会话的本机代理。", ct).ConfigureAwait(false);
            return;
        }

        if (stream && videoBitrate.HasValue && !IsCloudBitrate(videoBitrate))
        {
            await ErrorAsync(reply, 400, "云端视频码率超出范围。", ct).ConfigureAwait(false);
            return;
        }

        using var liveDemand = stream ? RdpLiveDemand.Begin(agent.AccountId, session) : null;
        bool cloud = stream && identity.CloudEncoding && videoBitrate.HasValue && agent.Token.Length > 0;
        string path = stream ? cloud ? $"{BitratePath(WebDirect.CloudVideoPath, videoBitrate!.Value)}&v=2" : "/stream?v=2"
            : input ? "/api/input"
            : identity.CloudEncoding && cloudStreams.IsActive(cloudTarget) ? WebDirect.CloudIdrPath : "/api/idr";
        if (cloud) localTimeout.CancelAfter(TimeSpan.FromSeconds(11));
        using var upstream = AgentRequest(stream ? HttpMethod.Get : HttpMethod.Post, new Uri(origin, path), agent.Token, body);
        HttpResponseMessage response;
        try
        {
            response = await LocalAgent.SendAsync(upstream, stream
                ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                localTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            await ErrorAsync(reply, 502, "目标会话的本机代理没有响应。", ct).ConfigureAwait(false);
            return;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode || (cloud && response.Content.Headers.ContentType?.MediaType != "video/h264"))
            {
                await ErrorAsync(reply, 502, "本机代理未能处理请求。", ct).ConfigureAwait(false);
                return;
            }
            if (!stream)
            {
                AgentResult? result = null;
                try
                {
                    result = JsonSerializer.Deserialize<AgentResult>(
                        await response.Content.ReadAsStringAsync(localTimeout.Token).ConfigureAwait(false), Json);
                }
                catch (JsonException) { }
                if (result?.Ok == true)
                {
                    if (input) await SendJsonAsync(reply, 200, result, ct).ConfigureAwait(false);
                    else await SendJsonAsync(reply, 200, new { ok = true }, ct).ConfigureAwait(false);
                }
                else await ErrorAsync(reply, 502, "本机代理未能处理请求。", ct).ConfigureAwait(false);
                return;
            }

            localTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (cloud) cloudStreams.Track(cloudTarget, rateRevision);
            try
            {
                await SendHeaderAsync(reply, 200, "application/octet-stream", ct, cloud).ConfigureAwait(false);
                using var source = await response.Content.ReadAsStreamAsync(localTimeout.Token).ConfigureAwait(false);
                byte[] buffer = new byte[64 * 1024];
                long recheckAt = Environment.TickCount64 + 1_000;
                while (true)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(), localTimeout.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (Environment.TickCount64 >= recheckAt)
                    {
                        if (!permissions().CanLive || WebServer.FindRemoteAgent(session) != target) break;
                        recheckAt = Environment.TickCount64 + 1_000;
                    }
                    await reply.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Binary, endOfMessage: true, ct)
                        .ConfigureAwait(false);
                }
            }
            finally { if (cloud) cloudStreams.Untrack(cloudTarget); }
        }
    }

    private static bool IsCloudBitrate(int? bitrate) =>
        bitrate is >= CloudSessionVideo.MinBitrateKbps and <= CloudSessionVideo.MaxBitrateKbps;

    private static string BitratePath(string path, int bitrate) =>
        $"{path}?bitrateKbps={bitrate.ToString(CultureInfo.InvariantCulture)}";

    private readonly record struct CloudTarget(int Session, WebServer.RemoteAgent Agent);

    private sealed class CloudStreams : IDisposable
    {
        private readonly CloudRelayRate _rate;
        private readonly Dictionary<CloudTarget, (int Count, long Revision)> _active = new();
        private readonly Channel<byte> _notifications = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        internal CloudStreams(CloudRelayRate rate)
        {
            _rate = rate;
            _rate.Updated += Notify;
        }

        internal long RateRevision => _rate.Snapshot().Revision;

        private void Notify() => _notifications.Writer.TryWrite(0);

        internal void Track(CloudTarget target, long revision)
        {
            lock (_active)
            {
                _active[target] = _active.TryGetValue(target, out var previous)
                    ? (previous.Count + 1, Math.Min(previous.Revision, revision)) : (1, revision);
            }
            if (RateRevision != revision) Notify();
        }

        internal void Untrack(CloudTarget target)
        {
            lock (_active)
            {
                var current = _active[target];
                if (current.Count == 1) _active.Remove(target);
                else _active[target] = (current.Count - 1, current.Revision);
            }
        }

        internal bool IsActive(CloudTarget target)
        {
            lock (_active) return _active.ContainsKey(target);
        }

        internal async Task ApplyRatesAsync(Func<(bool CanLive, bool CanControl)> permissions, CancellationToken ct)
        {
            try
            {
                await foreach (var _ in _notifications.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    var (revision, bitrate) = _rate.Snapshot();
                    if (!IsCloudBitrate(bitrate)) continue;
                    List<CloudTarget> pending = [];
                    lock (_active)
                    {
                        foreach (var entry in _active)
                            if (entry.Value.Revision < revision) pending.Add(entry.Key);
                        foreach (var target in pending) _active[target] = (_active[target].Count, revision);
                    }
                    foreach (var target in pending)
                    {
                        if (RateRevision != revision) break;
                        if (!permissions().CanLive || !IsActive(target) || WebServer.FindRemoteAgent(target.Session) != target.Agent)
                            continue;
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(3));
                        var origin = new UriBuilder("http", "127.0.0.1", target.Agent.Port).Uri;
                        using var request = AgentRequest(HttpMethod.Post,
                            new Uri(origin, BitratePath(WebDirect.CloudBitratePath, bitrate!.Value)), target.Agent.Token, null);
                        try { using var response = await LocalAgent.SendAsync(request, timeout.Token).ConfigureAwait(false); }
                        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        public void Dispose() => _rate.Updated -= Notify;
    }

    private static HttpRequestMessage AgentRequest(HttpMethod method, Uri uri, string token, byte[]? body)
    {
        var request = new HttpRequestMessage(method, uri);
        if (token.Length > 0) request.Headers.Add(WebDirect.TokenHeader, token);
        if (body != null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        return request;
    }

    private static async Task<ClientWebSocket> ConnectAsync(Uri endpoint, string token, CancellationToken ct,
        bool controlChannel = false)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        socket.Options.SetRequestHeader(RemoteLink.PlatformHeader, RemoteLink.ClientPlatform);
        socket.Options.SetRequestHeader(RemoteLink.VersionHeader, RemoteLink.ClientVersion);
        if (controlChannel)
        {
            socket.Options.SetRequestHeader("X-SoulLink-Cloud-Encoding", "1");
            socket.Options.SetRequestHeader("X-SoulLink-Session-Trust", "1");
            socket.Options.CollectHttpResponseDetails = true;
        }
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await socket.ConnectAsync(endpoint, SocketTransport, timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch (WebSocketException ex) when (controlChannel && socket.HttpStatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            socket.Dispose();
            throw new HttpRequestException("设备授权已失效。", ex, System.Net.HttpStatusCode.Unauthorized);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<byte[]?> ReceiveMessageAsync(ClientWebSocket socket, CancellationToken ct)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[8 * 1024];
        while (true)
        {
            var packet = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (packet.MessageType == WebSocketMessageType.Close) return null;
            if (packet.MessageType != WebSocketMessageType.Text || output.Length + packet.Count > EnvelopeLimit)
                throw new InvalidDataException("远程请求格式无效。");
            output.Write(buffer, 0, packet.Count);
            if (packet.EndOfMessage) return output.ToArray();
        }
    }

    private static Task ErrorAsync(ClientWebSocket socket, int status, string error, CancellationToken ct) =>
        SendJsonAsync(socket, status, new { ok = false, error }, ct);

    private static async Task SendJsonAsync(ClientWebSocket socket, int status, object body, CancellationToken ct)
    {
        await SendHeaderAsync(socket, status, "application/json; charset=utf-8", ct).ConfigureAwait(false);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
    }

    private static ValueTask SendHeaderAsync(ClientWebSocket socket, int status, string contentType, CancellationToken ct,
        bool? cloudEncoding = null) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new ReplyHeader(status, contentType, cloudEncoding), Json).AsMemory(),
            WebSocketMessageType.Text, endOfMessage: true, ct);
}
