using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class RouteModuleTransport
{
    internal static Task<bool> CanUploadAsync(CancellationToken cancellationToken)
        => RemoteLink.CanUploadRoutesAsync(cancellationToken);

    internal static async Task<(bool Ok, string Message)> UploadAsync(string archive, CancellationToken cancellationToken)
    {
        if (DesktopPlugins.GetActive(DesktopPlugins.RouteUploadId) == null)
            return (false, "请先登录 SoulLink 并启用路线上传模块。");
        return await RemoteLink.UploadRoutePackageAsync(archive, cancellationToken).ConfigureAwait(false);
    }
}

internal static partial class RemoteLink
{
    private sealed record RouteUploadAccess(bool Ok, bool CanUploadRoutes);

    internal static async Task<bool> CanUploadRoutesAsync(CancellationToken cancellationToken)
    {
        ActiveAccount? account;
        CancellationToken accountToken;
        lock (Sync)
        {
            account = _activeAccount;
            if (account == null) return false;
            accountToken = account.Lifetime.Token;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, accountToken);
        var (reply, status) = await RequestWithStatusAsync<RouteUploadAccess>(account.Endpoint, "route-upload/access",
            HttpMethod.Get, account.Token, null, lifetime.Token).ConfigureAwait(false);
        if (status == HttpStatusCode.Unauthorized) ExpireAccount(account);
        return status == HttpStatusCode.OK && reply is { Ok: true, CanUploadRoutes: true } &&
            ReferenceEquals(DesktopPluginSession, account);
    }

    internal static async Task<(bool Ok, string Message)> UploadRoutePackageAsync(string archive, CancellationToken cancellationToken)
    {
        ActiveAccount? account;
        CancellationToken accountToken;
        lock (Sync)
        {
            account = _activeAccount;
            if (account == null) return (false, "请先登录 SoulLink 中转服务器。");
            accountToken = account.Lifetime.Token;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, accountToken);
        if (!await CanUploadRoutesAsync(lifetime.Token).ConfigureAwait(false) || !ReferenceEquals(DesktopPluginSession, account))
            return (false, "请由 SoulLink 后台管理授予路线上传权限。");
        return await RoutePackageUploader.PublishAsync(new Uri(account.Endpoint, "/api/remote/route-upload/package"),
            archive, account.Token, lifetime.Token).ConfigureAwait(false);
    }
}
