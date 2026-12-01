using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    internal static object? DesktopPluginSession
    {
        get { lock (Sync) return _activeAccount; }
    }

    internal static CancellationToken DesktopPluginAccountLifetime
    {
        get { lock (Sync) return _activeAccount?.Lifetime.Token ?? new CancellationToken(canceled: true); }
    }

    internal static async Task<HttpResponseMessage> OpenDesktopPluginAsync(string path, CancellationToken cancellationToken)
    {
        if (!path.StartsWith("/api/remote/desktop/plugins/", StringComparison.Ordinal) ||
            path.IndexOfAny(['\\', '?', '#']) >= 0)
            throw new ArgumentException("无效的插件仓库路径。", nameof(path));
        ActiveAccount account;
        lock (Sync) account = _activeAccount ?? throw new InvalidOperationException("请先登录 SoulLink 服务器。");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(account.Lifetime.Token, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(account.Endpoint, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.Token);
        request.Headers.Add(PlatformHeader, ClientPlatform);
        request.Headers.Add(VersionHeader, ClientVersion);
        var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, lifetime.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            ExpireAccount(account);
            throw new InvalidOperationException("SoulLink 登录已失效，请重新登录。");
        }
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw new InvalidOperationException(response.StatusCode == HttpStatusCode.NotFound
            ? "当前 SoulLink 服务器没有提供插件仓库或该版本的下载。"
            : $"SoulLink 插件仓库请求失败（HTTP {(int)response.StatusCode}）。");
    }
}
