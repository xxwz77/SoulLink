using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.TaskEdit
{
    internal sealed partial class TaskEditServer
    {
        private const string HlsPath = "/api/web-hls/";
        private const int MaxWebInputBytes = 16 * 1024;
        private readonly object _hlsGate = new();
        private readonly Dictionary<int, HlsSource> _hlsSources = new();

        private sealed record HlsSource(string Account, string Token, HlsStreamSession Stream);

        private async Task<bool> TryHandleWebHlsAsync(HttpListenerContext ctx, string path, CancellationToken ct)
        {
            // The account mapping and agent token are only for the internal loopback caller.
            if (path.Equals("/api/web-stream-source", StringComparison.OrdinalIgnoreCase))
            {
                await WriteTextAsync(ctx, 404, "404").ConfigureAwait(false);
                return true;
            }

            bool hls = path.StartsWith(HlsPath, StringComparison.Ordinal);
            bool script = path == "/assets/hls.min.js";
            bool license = path == "/assets/hls-license.txt";
            if (!hls && !script && !license) return false;

            if (hls)
            {
                await WriteHlsAsync(ctx, path, ct).ConfigureAwait(false);
            }
            else if (ctx.Request.HttpMethod is not ("GET" or "HEAD"))
            {
                ctx.Response.Headers["Allow"] = "GET, HEAD";
                await WriteTextAsync(ctx, 405, "只支持 GET / HEAD").ConfigureAwait(false);
            }
            else
            {
                string name = script ? "WebHls.Player" : "WebHls.License";
                using Stream content = typeof(TaskEditServer).Assembly.GetManifestResourceStream(name);
                PrepareHlsResponse(ctx, script ? "text/javascript; charset=utf-8" : "text/plain; charset=utf-8",
                    content.Length);
                if (ctx.Request.HttpMethod == "GET")
                    await content.CopyToAsync(ctx.Response.OutputStream, ct).ConfigureAwait(false);
                ctx.Response.Close();
            }
            return true;
        }

        private async Task WriteHlsAsync(HttpListenerContext ctx, string path, CancellationToken ct)
        {
            string rest = path[HlsPath.Length..];
            int split = rest.IndexOf('/');
            if (split <= 0 || split == rest.Length - 1)
            {
                await WriteTextAsync(ctx, 404, "没有该直播资源").ConfigureAwait(false);
                return;
            }

            string account = Uri.UnescapeDataString(rest[..split]);
            string name = rest[(split + 1)..];
            string viewer = null;
            int viewerSlash = name.IndexOf('/');
            if (viewerSlash > 0)
            {
                viewer = name[..viewerSlash];
                if (!Guid.TryParseExact(viewer, "N", out _))
                {
                    await WriteTextAsync(ctx, 404, "没有该直播资源").ConfigureAwait(false);
                    return;
                }
                name = name[(viewerSlash + 1)..];
            }
            bool playlist = name == "index.m3u8";
            bool input = name == "input" && viewer == null;
            bool watch = name == "watch" && viewer == null;
            bool close = name == "close" && viewer != null;
            bool write = input || watch || close;
            if (account.Length > 128 || account.Contains('/') || account.Contains('\\') ||
                (!playlist && !write &&
                    (!name.EndsWith(".ts", StringComparison.Ordinal) || name.Length > 100 || name.Contains('/'))))
            {
                await WriteTextAsync(ctx, 404, "没有该直播资源").ConfigureAwait(false);
                return;
            }

            if (write ? ctx.Request.HttpMethod != "POST" : ctx.Request.HttpMethod is not ("GET" or "HEAD"))
            {
                string allowed = write ? "POST" : "GET, HEAD";
                ctx.Response.Headers["Allow"] = allowed;
                await WriteTextAsync(ctx, 405, "此直播资源只支持 " + allowed).ConfigureAwait(false);
                return;
            }

            // A cross-origin page cannot attach this header without CORS preflight.
            // This also works when an HTTPS tunnel rewrites the request's scheme or Host.
            string requiredHeader = input ? "X-SoulLink-Web-Input" : "X-SoulLink-Web-Viewer";
            if (write && ctx.Request.Headers[requiredHeader] != "1")
            {
                await WriteWebInputErrorAsync(ctx, 403, "需要同源的网页输入").ConfigureAwait(false);
                return;
            }

            if (close)
            {
                CloseHlsViewer(account, viewer);
                ctx.Response.StatusCode = 204;
                ctx.Response.Close();
                return;
            }

            var target = await _proxy.ResolveWebStreamSourceAsync(account, ct).ConfigureAwait(false);
            if (target.Status != 200 || target.Port <= _config.WebPort ||
                target.Port - _config.WebPort > 61 || target.Port == _proxy.InternalPort)
            {
                int status = target.Status is 403 or 404 ? target.Status : 503;
                string message = status == 403 ? "网页远控已关闭" : "直播暂不可用";
                if (input) await WriteWebInputErrorAsync(ctx, status, message).ConfigureAwait(false);
                else await WriteTextAsync(ctx, status, message).ConfigureAwait(false);
                return;
            }

            if (input)
            {
                await ForwardWebInputAsync(ctx, target.Account, target.Port, target.Token, ct).ConfigureAwait(false);
                return;
            }

            HlsStreamSession session = GetHlsSession(target.Account, target.Port, target.Token, watch || (playlist && viewer == null));
            if (watch)
            {
                string id = session.RegisterViewer();
                if (id != null)
                {
                    string url = HlsPath + Uri.EscapeDataString(target.Account) + "/" + id + "/index.m3u8";
                    await WriteJsonAsync(ctx, JsonSerializer.Serialize(new { url })).ConfigureAwait(false);
                }
                else
                    await WriteTextAsync(ctx, 503, "直播暂不可用").ConfigureAwait(false);
                return;
            }

            byte[] result;
            if (playlist)
            {
                string listing = session == null ? null : await session.GetPlaylistAsync(viewer, ct).ConfigureAwait(false);
                result = listing == null ? null : Encoding.UTF8.GetBytes(listing);
            }
            else
            {
                result = session?.GetSegment(name, viewer);
            }

            if (result == null)
            {
                if (playlist) ctx.Response.Headers["Retry-After"] = "2";
                await WriteTextAsync(ctx, playlist ? 503 : 404, "直播资源暂不可用").ConfigureAwait(false);
                return;
            }

            PrepareHlsResponse(ctx, playlist ? "application/vnd.apple.mpegurl" : "video/mp2t", result.Length);
            if (ctx.Request.HttpMethod == "GET")
                await ctx.Response.OutputStream.WriteAsync(result, ct).ConfigureAwait(false);
            ctx.Response.Close();
        }

        private void CloseHlsViewer(string account, string viewer)
        {
            lock (_hlsGate)
            {
                foreach (var source in _hlsSources.Values)
                    if (string.Equals(source.Account, account, StringComparison.OrdinalIgnoreCase))
                        source.Stream.CloseViewer(viewer);
            }
        }

        private static async Task ForwardWebInputAsync(HttpListenerContext ctx, string account, int port, string token,
            CancellationToken ct)
        {
            var request = ctx.Request;
            if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
                !string.Equals(mediaType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                await WriteWebInputErrorAsync(ctx, 415, "网页输入需要 JSON").ConfigureAwait(false);
                return;
            }
            if (request.ContentLength64 > MaxWebInputBytes)
            {
                await WriteWebInputErrorAsync(ctx, 413, "网页输入过长").ConfigureAwait(false);
                return;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            int capacity = request.ContentLength64 >= 0 ? (int)request.ContentLength64 : MaxWebInputBytes;
            var data = new byte[capacity + 1];
            byte[] result;
            try
            {
                int count = await request.InputStream.ReadAtLeastAsync(data.AsMemory(), data.Length, false, deadline.Token)
                    .ConfigureAwait(false);
                if (count == 0 || count > capacity)
                {
                    await WriteWebInputErrorAsync(ctx, count == 0 ? 400 : 413, count == 0 ? "缺少网页输入" : "网页输入过长")
                        .ConfigureAwait(false);
                    return;
                }

                var agent = new WebAgentConnection(port, token);
                if (!await agent.MatchesAccountAsync(account, requireFramedStream: false, deadline.Token)
                    .ConfigureAwait(false))
                {
                    await WriteWebInputErrorAsync(ctx, 503, "当前账号的输入代理不可用").ConfigureAwait(false);
                    return;
                }

                using var input = agent.CreateRequest(HttpMethod.Post, "api/input");
                input.Content = new ByteArrayContent(data, 0, count);
                input.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var response = await WebAgentConnection.Http.SendAsync(input, HttpCompletionOption.ResponseContentRead,
                    deadline.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    int status = (int)response.StatusCode;
                    await WriteWebInputErrorAsync(ctx, status is 401 or 403 ? 403 : 502, "代理拒绝网页输入")
                        .ConfigureAwait(false);
                    return;
                }
                result = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or IOException or OperationCanceledException or JsonException or FormatException)
            {
                await WriteWebInputErrorAsync(ctx, 502, "代理未响应网页输入").ConfigureAwait(false);
                return;
            }

            await WriteWebInputResponseAsync(ctx, 200, result).ConfigureAwait(false);
        }

        private static Task WriteWebInputErrorAsync(HttpListenerContext ctx, int status, string message) =>
            WriteWebInputResponseAsync(ctx, status, JsonSerializer.SerializeToUtf8Bytes(new { ok = false, error = message }));

        private static async Task WriteWebInputResponseAsync(HttpListenerContext ctx, int status, byte[] result)
        {
            PrepareHlsResponse(ctx, "application/json; charset=utf-8", result.Length);
            ctx.Response.StatusCode = status;
            await ctx.Response.OutputStream.WriteAsync(result).ConfigureAwait(false);
            ctx.Response.Close();
        }

        private HlsStreamSession GetHlsSession(string account, int port, string token, bool create)
        {
            lock (_hlsGate)
            {
                foreach (var entry in _hlsSources)
                {
                    if (entry.Value.Stream.IsActive) continue;
                    entry.Value.Stream.Dispose();
                    _hlsSources.Remove(entry.Key);
                }

                if (_hlsSources.TryGetValue(port, out var source) &&
                    string.Equals(source.Account, account, StringComparison.Ordinal) &&
                    string.Equals(source.Token, token, StringComparison.Ordinal))
                    return source.Stream;
                if (!create) return null;

                source?.Stream.Dispose();
                var session = new HlsStreamSession(port, account, token, _cts.Token);
                _hlsSources[port] = new HlsSource(account, token, session);
                return session;
            }
        }

        private static void PrepareHlsResponse(HttpListenerContext ctx, string contentType, long length)
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = length;
            ctx.Response.Headers["Cache-Control"] = "no-store";
            ctx.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        }
    }
}
