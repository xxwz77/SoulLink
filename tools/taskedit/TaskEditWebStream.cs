using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.TaskEdit;

internal sealed partial class TaskEditServer
{
    private const string WebStreamPath = "/api/web-stream/";
    private const int StreamBufferBytes = 32 * 1024;
    private const int MaxWebInputBytes = 16 * 1024;
    private const string H264ContentType = "video/h264";
    private enum WebVideoFormat { AnnexB, FramedAnnexB, FragmentedMp4 }

    private async Task<bool> TryHandleWebStreamAsync(HttpListenerContext ctx, string path, CancellationToken ct)
    {
        if (!path.StartsWith(WebStreamPath, StringComparison.OrdinalIgnoreCase)) return false;

        if (!_auth.MatchesAnyCookie(ctx))
        {
            await WriteWebInputErrorAsync(ctx, 401, "请先登录网页远控").ConfigureAwait(false);
            return true;
        }
        // A cross-origin browser cannot send this header without CORS permission.
        if (ctx.Request.Headers["X-SoulLink-Web-Stream"] != "1")
        {
            await WriteWebInputErrorAsync(ctx, 403, "需要同源的网页远控请求").ConfigureAwait(false);
            return true;
        }
        if (!int.TryParse(ctx.Request.Headers["X-SoulLink-Web-Session"], NumberStyles.None,
                CultureInfo.InvariantCulture, out int expectedSession) || expectedSession <= 0)
        {
            await WriteWebInputErrorAsync(ctx, 400, "缺少有效的网页远控会话").ConfigureAwait(false);
            return true;
        }

        string resource = path[WebStreamPath.Length..];
        int slash = resource.IndexOf('/');
        string account = slash > 0 ? Uri.UnescapeDataString(resource[..slash]) : "";
        string action = slash > 0 ? resource[(slash + 1)..] : "";
        if (string.IsNullOrWhiteSpace(account) || account.Length > 128 || account.Contains('/') || account.Contains('\\') ||
            action is not ("info" or "stream" or "fmp4" or "idr" or "input"))
        {
            await WriteWebInputErrorAsync(ctx, 404, "没有该网页远控资源").ConfigureAwait(false);
            return true;
        }

        string method = action is "info" or "stream" or "fmp4" ? "GET" : "POST";
        if (ctx.Request.HttpMethod != method)
        {
            ctx.Response.Headers["Allow"] = method;
            await WriteWebInputErrorAsync(ctx, 405, "此网页远控资源只支持 " + method).ConfigureAwait(false);
            return true;
        }

        string version = action == "stream" ? ctx.Request.QueryString["v"] : null;
        if (version is not (null or "2"))
        {
            await WriteWebInputErrorAsync(ctx, 400, "不支持此直播协议").ConfigureAwait(false);
            return true;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var content = action == "input"
                ? await ReadWebInputAsync(ctx, deadline.Token).ConfigureAwait(false)
                : null;
            if (action == "input" && content == null) return true;

            var target = await _proxy.ResolveWebStreamSourceAsync(account, deadline.Token).ConfigureAwait(false);
            // Account agents have a fixed adjacent port. The authenticated primary listener leases a loopback port.
            if (target.Status != 200 || target.Session <= 0 || target.Port == _config.WebPort || target.Port == _proxy.InternalPort ||
                (!target.PrimarySession && (target.Port < _config.WebPort || target.Port - _config.WebPort > 61)))
            {
                int status = target.Status is 403 or 404 ? target.Status : 503;
                await WriteWebInputErrorAsync(ctx, status, status == 403 ? "网页远控已关闭" : "找不到当前会话的视频代理",
                        status == 503 ? "agent_unavailable" : null)
                    .ConfigureAwait(false);
                return true;
            }
            if (target.Session != expectedSession)
            {
                await WriteWebInputErrorAsync(ctx, 409, "账号会话已变更，请刷新后重试").ConfigureAwait(false);
                return true;
            }

            var agent = new WebAgentConnection(target.Port, target.Token);
            var reply = await agent.ReadInfoAsync(deadline.Token).ConfigureAwait(false);
            using var info = reply.Info;
            if (info == null)
            {
                await WriteAgentVideoErrorAsync(ctx, reply.Status, checkingIdentity: true).ConfigureAwait(false);
                return true;
            }
            if (!WebAgentConnection.MatchesAccount(info.RootElement, target.Account) ||
                ReadInfoInt(info.RootElement, "session") != target.Session ||
                ReadInfoInt(info.RootElement, "port") != target.Port ||
                (target.Pid > 0 && ReadInfoInt(info.RootElement, "pid") != target.Pid) ||
                (target.PrimarySession && (!info.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)))
            {
                await WriteWebInputErrorAsync(ctx, 503, "视频代理与当前 Windows 会话不匹配", "agent_identity").ConfigureAwait(false);
                return true;
            }

            var metadata = info.RootElement;
            bool hasRemoteState = metadata.TryGetProperty("remoteControlEnabled", out var enabled);
            if ((hasRemoteState || target.PrimarySession) && enabled.ValueKind != JsonValueKind.True)
            {
                await WriteWebInputErrorAsync(ctx, 403, "网页远控已关闭").ConfigureAwait(false);
                return true;
            }

            int streamVersion = WebAgentConnection.StreamVersion(metadata);
            switch (action)
            {
                case "info":
                    await WriteWebInputResponseAsync(ctx, 200, JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        ok = true,
                        account = target.Account,
                        session = target.Session,
                        streamVersion,
                        remoteControlEnabled = true,
                        captureWidth = ReadInfoInt(metadata, "captureWidth"),
                        captureHeight = ReadInfoInt(metadata, "captureHeight"),
                        captureOriginX = ReadInfoInt(metadata, "captureOriginX"),
                        captureOriginY = ReadInfoInt(metadata, "captureOriginY")
                    })).ConfigureAwait(false);
                    break;
                case "stream" or "fmp4" when (version == "2" || action == "fmp4") && streamVersion < 2:
                    await WriteWebInputErrorAsync(ctx, 409, "当前代理不支持带帧边界的直播", "video_protocol").ConfigureAwait(false);
                    break;
                case "stream":
                    await RelayWebVideoAsync(ctx, agent, version == "2" ? WebVideoFormat.FramedAnnexB : WebVideoFormat.AnnexB,
                        deadline).ConfigureAwait(false);
                    break;
                case "fmp4":
                    await RelayWebVideoAsync(ctx, agent, WebVideoFormat.FragmentedMp4, deadline).ConfigureAwait(false);
                    break;
                default:
                    await ForwardWebAgentCommandAsync(ctx, agent, action == "input" ? "api/input" : "api/idr", content,
                        deadline.Token).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or JsonException or FormatException)
        {
            var (message, issue) = ex switch
            {
                OperationCanceledException => ("等待电脑端视频代理响应超时", "agent_timeout"),
                JsonException or FormatException => ("电脑端视频代理返回了无效的会话信息", "agent_identity"),
                InvalidDataException => ("电脑端视频代理返回了无效的视频数据", "video_protocol"),
                _ => ("无法连接电脑端视频代理", "agent_unreachable")
            };
            await WriteWebInputErrorAsync(ctx, 503, message, issue).ConfigureAwait(false);
        }

        return true;
    }

    private static int ReadInfoInt(JsonElement info, string name) =>
        info.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int result) ? result : 0;

    private static async Task RelayWebVideoAsync(HttpListenerContext ctx, WebAgentConnection agent, WebVideoFormat format,
        CancellationTokenSource deadline)
    {
        // The Agent may wait up to 25 seconds for the encoder's first keyframe.
        deadline.CancelAfter(TimeSpan.FromSeconds(27));
        using var request = agent.CreateRequest(HttpMethod.Get, format == WebVideoFormat.AnnexB ? "stream" : "stream?v=2");
        using var upstream = await WebAgentConnection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            deadline.Token).ConfigureAwait(false);
        if (upstream.StatusCode != HttpStatusCode.OK)
        {
            await WriteAgentVideoErrorAsync(ctx, (int)upstream.StatusCode, checkingIdentity: false).ConfigureAwait(false);
            return;
        }
        if (!string.Equals(upstream.Content.Headers.ContentType?.MediaType, H264ContentType, StringComparison.OrdinalIgnoreCase))
        {
            await WriteWebInputErrorAsync(ctx, 503, "电脑端视频代理返回的不是 H.264 视频", "video_protocol").ConfigureAwait(false);
            return;
        }

        using var source = await upstream.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        if (format == WebVideoFormat.FragmentedMp4)
        {
            await RelayWebFmp4Async(ctx, source, agent, deadline).ConfigureAwait(false);
            return;
        }
        var response = PrepareWebVideoResponse(ctx, H264ContentType);

        byte[] rentedBuffer = ArrayPool<byte>.Shared.Rent(StreamBufferBytes);
        try
        {
            // Writes detect a closed client as frames arrive. The timeout also releases a stalled connection.
            using var abortOnTimeout = deadline.Token.Register(static state => AbortWebStream((HttpListenerResponse)state), response);
            using var output = response.OutputStream;
            var buffer = rentedBuffer.AsMemory(0, StreamBufferBytes);
            while (true)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                int count = await source.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                if (count == 0) break;
                await output.WriteAsync(buffer[..count], deadline.Token).ConfigureAwait(false);
                await output.FlushAsync(deadline.Token).ConfigureAwait(false);
            }
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException or ObjectDisposedException)
        {
            AbortWebStream(response);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedBuffer);
        }
    }

    private static HttpListenerResponse PrepareWebVideoResponse(HttpListenerContext ctx, string contentType)
    {
        var response = ctx.Response;
        response.ContentType = contentType;
        response.SendChunked = true;
        response.Headers["X-Accel-Buffering"] = "no";
        SetWebMediaHeaders(ctx);
        return response;
    }

    private static void AbortWebStream(HttpListenerResponse response)
    {
        try { response.Abort(); }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
    }

    private static async Task<ByteArrayContent> ReadWebInputAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var request = ctx.Request;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
            !string.Equals(mediaType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            await WriteWebInputErrorAsync(ctx, 415, "网页输入需要 JSON").ConfigureAwait(false);
            return null;
        }
        if (request.ContentLength64 > MaxWebInputBytes)
        {
            await WriteWebInputErrorAsync(ctx, 413, "网页输入过长").ConfigureAwait(false);
            return null;
        }

        int capacity = request.ContentLength64 >= 0 ? (int)request.ContentLength64 : MaxWebInputBytes;
        var data = new byte[capacity + 1];
        int count = await request.InputStream.ReadAtLeastAsync(data.AsMemory(), data.Length, false, ct).ConfigureAwait(false);
        if (count == 0 || count > capacity)
        {
            await WriteWebInputErrorAsync(ctx, count == 0 ? 400 : 413, count == 0 ? "缺少网页输入" : "网页输入过长")
                .ConfigureAwait(false);
            return null;
        }

        var content = new ByteArrayContent(data, 0, count);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private static async Task ForwardWebAgentCommandAsync(HttpListenerContext ctx, WebAgentConnection agent,
        string path, HttpContent content, CancellationToken ct)
    {
        using var command = agent.CreateRequest(HttpMethod.Post, path);
        command.Content = content;
        using var response = await WebAgentConnection.Http.SendAsync(command, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            int status = (int)response.StatusCode;
            await WriteWebInputErrorAsync(ctx, status is 401 or 403 ? 403 : 502, "代理拒绝网页远控请求")
                .ConfigureAwait(false);
            return;
        }

        byte[] result = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        await WriteWebInputResponseAsync(ctx, 200, result).ConfigureAwait(false);
    }

    private static Task WriteAgentVideoErrorAsync(HttpListenerContext ctx, int agentStatus, bool checkingIdentity)
    {
        var (status, message, issue) = agentStatus switch
        {
            403 when !checkingIdentity => (403, "当前会话已关闭网页远控", "agent_auth"),
            401 or 403 => (503, "电脑端未能通过视频代理的内部鉴权", "agent_auth"),
            503 when !checkingIdentity => (503, "视频代理已连接，但未能提供首帧", "first_frame_timeout"),
            >= 500 => (503, "电脑端视频代理发生内部错误", "agent_error"),
            _ => (503, "电脑端视频代理返回了意外的响应", "video_protocol")
        };
        ctx.Response.Headers["X-SoulLink-Agent-Status"] = agentStatus.ToString(CultureInfo.InvariantCulture);
        return WriteWebInputErrorAsync(ctx, status, message, issue);
    }

    private static Task WriteWebInputErrorAsync(HttpListenerContext ctx, int status, string message, string issue = null)
    {
        if (issue != null) ctx.Response.Headers["X-SoulLink-Video-Issue"] = issue;
        return WriteWebInputResponseAsync(ctx, status, JsonSerializer.SerializeToUtf8Bytes(new { ok = false, error = message }));
    }

    private static async Task WriteWebInputResponseAsync(HttpListenerContext ctx, int status, byte[] result)
    {
        SetWebMediaHeaders(ctx);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = result.Length;
        await ctx.Response.OutputStream.WriteAsync(result).ConfigureAwait(false);
        ctx.Response.Close();
    }

    private static void SetWebMediaHeaders(HttpListenerContext ctx)
    {
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }
}
