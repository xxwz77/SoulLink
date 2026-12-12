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
            string message = response.StatusCode switch
            {
                HttpStatusCode.NotFound => "当前 SoulLink 服务器没有提供路线仓库或此历史版本。",
                HttpStatusCode.Forbidden => "此账号没有路线上传权限。",
                HttpStatusCode.Conflict => "路线仓库正在处理另一份请求，请稍后重试。",
                HttpStatusCode.RequestEntityTooLarge when route == "/package" => "路线 ZIP 上传不能超过 64 MB。",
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
}
