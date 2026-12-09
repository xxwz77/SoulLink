using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed record RouteCloudSession(object Identity, string Key, CancellationToken Lifetime, bool? CanUpload);
internal sealed class RouteRepositoryUnavailableException()
    : IOException("当前 SoulLink 服务器尚未提供新版路线仓库。");

internal static partial class RemoteLink
{
    private static readonly HttpClient RouteRepositoryTransfer = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static string RouteCloudKey(Uri endpoint, string bindingName)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{endpoint.AbsoluteUri}\n{bindingName}")));

    internal static RouteCloudSession? GetRouteCloudSession()
    {
        lock (Sync)
            return _activeAccount is { } account
                ? new(account, RouteCloudKey(account.Endpoint, account.BindingName), account.Lifetime.Token, account.CanUploadRoutes)
                : null;
    }

    static partial void OnRouteRepositoryEvent(Uri endpoint, string bindingName, string? revision, bool? canUpload)
        => RouteRepository.Notify(RouteCloudKey(endpoint, bindingName), revision, canUpload);

    internal static async Task<HttpResponseMessage> OpenRouteRepositoryAsync(RouteCloudSession session, string route,
        HttpMethod method, HttpContent? content, string? etag, CancellationToken ct)
    {
        ActiveAccount account;
        lock (Sync)
        {
            if (_activeAccount is not { } active || !ReferenceEquals(active, session.Identity))
                throw new OperationCanceledException("SoulLink 账号已切换。", ct);
            account = active;
        }
        using var request = CreateCloudRequest(account.Endpoint, "route-upload/repository" + route, method, account.Token);
        if (etag != null) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        request.Content = content;
        var response = await RouteRepositoryTransfer.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotModified) return response;
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                ExpireAccount(account);
                throw new InvalidOperationException("SoulLink 登录已失效，请重新登录。");
            }
            if (route.Length == 0 && method == HttpMethod.Get &&
                response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                throw new RouteRepositoryUnavailableException();
            if (method == HttpMethod.Post && route == "/package"
                && response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
                throw new IOException(await ReadRouteUploadTooLargeAsync(response, ct).ConfigureAwait(false));
            string message = response.StatusCode switch
            {
                HttpStatusCode.NotFound => "当前 SoulLink 服务器没有提供路线仓库或此历史版本。",
                HttpStatusCode.Forbidden => "此账号没有路线上传权限。",
                HttpStatusCode.Conflict => "路线仓库正在处理另一份请求，请稍后重试。",
                HttpStatusCode.RequestEntityTooLarge => "压缩包超过服务器允许的大小。",
                HttpStatusCode.BadRequest => "服务器未能校验路线 ZIP。",
                _ => $"路线仓库请求失败（HTTP {(int)response.StatusCode}）。"
            };
            if (response.Content.Headers.ContentType?.MediaType == "text/plain"
                && response.Content.Headers.ContentLength is > 0 and <= 1024)
            {
                string error = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
                if (error.Length is > 0 and <= 240) message = error;
            }
            throw new IOException(message);
        }
    }

    // Proxies may produce their own 413. Do not mistake it for the archive/merge limit, or retry a POST.
    private static async Task<string> ReadRouteUploadTooLargeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        const string unknown = "服务器拒收路线 ZIP（HTTP 413），未返回具体限额。ZIP 在 512 MiB 内仍失败时，请管理员检查路线仓库上传路径的代理设置。";
        const int maxBytes = 1024;
        var content = response.Content;
        if (!string.Equals(content.Headers.ContentType?.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase)
            || content.Headers.ContentLength is 0 or > maxBytes) return unknown;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await using var stream = await content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            byte[] bytes = new byte[maxBytes + 1];
            int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false,
                cancellationToken: budget.Token).ConfigureAwait(false);
            if (count > maxBytes) return unknown;
            return Encoding.UTF8.GetString(bytes, 0, count).Trim() switch
            {
                "ZIP 大小不能超过 512 MiB。" => "服务器校验发现上传的 ZIP 超过 512 MiB。",
                "合并后的路线包不能超过 512 MiB。" => "上传 ZIP 已到达仓库，但与现有路线合并后超过 512 MiB，未发布。请整理仓库后重试。",
                _ => unknown
            };
        }
        catch (Exception error) when (error is IOException or HttpRequestException
            || error is OperationCanceledException && !ct.IsCancellationRequested)
        { return unknown; }
    }
}
