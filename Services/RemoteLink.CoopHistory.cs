using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    internal static object? CoopOwnerSession
    {
        get { lock (Sync) return _activeAccount?.SessionIdentity; }
    }

    internal static async Task<HttpStatusCode> CheckCoopAccessAsync(Guid room, CancellationToken ct)
    {
        var session = CoopOwnerSession ?? throw new InvalidOperationException("请先登录 SoulLink 账号。");
        using var request = CreateCoopRoomRequest(room, "", HttpMethod.Get, session);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!ReferenceEquals(session, CoopOwnerSession)) return HttpStatusCode.Unauthorized;
        return response.StatusCode;
    }

    internal static HttpRequestMessage CreateCoopRoomRequest(Guid room, string suffix, HttpMethod method, object session)
    {
        lock (Sync)
        {
            if (_activeAccount is not { } account || !ReferenceEquals(account.SessionIdentity, session))
                throw new HttpRequestException("请登录 SoulLink 远程账号。", null, HttpStatusCode.Unauthorized);
            var request = new HttpRequestMessage(method, new Uri(account.Endpoint,
                "/api/coop/v1/presence/" + room.ToString("N") + suffix));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.Token);
            request.Headers.Add("X-SoulLink-Platform", "windows");
            request.Headers.Add("X-SoulLink-Version", ClientVersion);
            return request;
        }
    }
}
