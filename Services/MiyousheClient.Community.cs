using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed partial class MiyousheClient
{
    // 限本机弹窗使用。票据只在这次弹窗的生命周期内存在，不进入 Web 会话和日志。
    internal sealed class CommunityQr(string account, string uid, string revision, string device, string ticket, string png)
    {
        internal readonly string Account = account, Uid = uid, Device = device, Ticket = ticket, Png = png;
        internal readonly string Revision = revision;
        internal readonly long Deadline = Environment.TickCount64 + 120_000;
    }

    private static bool CanAuthorize(string account) => AccountScope.Accounts().Any(a =>
        string.Equals(a.UserName, account, StringComparison.OrdinalIgnoreCase));

    internal async Task<CommunityQr> CreateCommunityQrAsync(string account, CancellationToken ct)
    {
        if (_region != "cn" || !CanAuthorize(account)) throw new InvalidOperationException("请选择本机管理的国服账号");
        var c = await MiyousheCredentialStore.LoadAsync(account, "cn", ct).ConfigureAwait(false);
        if (c == null || c.CookieToken.Length == 0 || c.GameAccountId.Length == 0)
            throw new InvalidOperationException("请先登录米游社国服");
        string device = c.DeviceId.Length > 0 ? c.DeviceId :
            await MiyousheCredentialStore.GetOrCreateDeviceIdAsync(account, ct).ConfigureAwait(false);
        var data = await PassportAsync(device, null, ct).ConfigureAwait(false);
        string ticket = String(data, "ticket"), url = String(data, "url");
        if (ticket.Length is 0 or > 2048 || url.Length is 0 or > 2048)
            throw new InvalidDataException("米游社未返回有效二维码");
        return new(account, c.GameAccountId, c.Revision, device, ticket, CreateQrPng(url));
    }

    internal async Task<string> PollCommunityQrAsync(CommunityQr session, CancellationToken ct)
    {
        if (_region != "cn" || Environment.TickCount64 >= session.Deadline)
            throw new InvalidOperationException("二维码已过期，请重新生成");
        var data = await PassportAsync(session.Device, session.Ticket, ct).ConfigureAwait(false);
        string status = String(data, "status");
        if (status is "Init" or "Scanned") return status;
        if (status != "Confirmed") throw new InvalidOperationException("二维码已过期或扫码已取消");
        if (!data.TryGetProperty("user_info", out var user) || user.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("米游社未返回酒馆授权");
        string uid = String(user, "aid"), mid = String(user, "mid");
        if (!CanAuthorize(session.Account) || uid != session.Uid)
            throw new InvalidOperationException("扫码账号与当前国服账号不一致，原登录已保留");
        string stoken = "";
        foreach (var token in tokens.EnumerateArray())
        {
            if (token.ValueKind != JsonValueKind.Object) continue;
            string type = String(token, "token_type"), value = String(token, "token");
            if (type == "1" || (type.Length == 0 && tokens.GetArrayLength() == 1 && value.StartsWith("v2_", StringComparison.Ordinal)))
            {
                stoken = value;
                break;
            }
        }
        var prior = await MiyousheCredentialStore.LoadAsync(session.Account, "cn", ct).ConfigureAwait(false);
        if (prior == null || prior.Revision != session.Revision || prior.GameAccountId != uid ||
            (prior.CommunityMid.Length > 0 && prior.CommunityMid != mid))
            throw new InvalidOperationException("当前登录已变化，未覆盖本地凭据");
        prior.SToken = stoken;
        prior.StUid = uid;
        prior.Mid = mid;
        prior.DeviceId = session.Device;
        if (!prior.HasCommunitySession) throw new InvalidDataException("米游社未返回完整酒馆授权");
        await MiyousheCredentialStore.SaveAsync(session.Account, "cn", prior, ct, session.Revision).ConfigureAwait(false);
        return "Confirmed";
    }

    private async Task<JsonElement> PassportAsync(string device, string? ticket, CancellationToken ct)
    {
        const string passport = "https://passport-api.mihoyo.com/account/ma-cn-passport/app/";
        const string version = "2.90.1";
        string body = ticket == null ? "{}" : JsonSerializer.Serialize(new { ticket });
        using var request = new HttpRequestMessage(HttpMethod.Post, passport + (ticket == null ? "createQRLogin" : "queryQRLoginStatus"))
            { Content = JsonContent(body) };
        request.Headers.Add("x-rpc-app_id", Profile.AppId);
        request.Headers.Add("x-rpc-client_type", "3");
        request.Headers.Add("x-rpc-device_id", device);
        request.Headers.Add("x-rpc-game_biz", "bbs_cn");
        request.Headers.Add("x-rpc-app_version", version);
        request.Headers.Add("x-rpc-sdk_version", version);
        request.Headers.Add("x-rpc-account_version", version);
        request.Headers.Add("User-Agent", "SoulLink/6");
        request.Headers.Add("DS", CreateDs(_salt, body, null,
            random: RandomNumberGenerator.GetInt32(100001, 200001).ToString(CultureInfo.InvariantCulture)));
        return Data(await SendAsync(request, ct).ConfigureAwait(false));
    }
}
