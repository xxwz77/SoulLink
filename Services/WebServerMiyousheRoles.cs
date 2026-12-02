using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static async Task HandleMiyousheRolesAsync(HttpListenerContext ctx, string account, string region,
        CancellationToken ct, string? setToUid = null)
    {
        var (roles, reason) = await MiyousheService.GetRolesForUiAsync(account, ct, region).ConfigureAwait(false);
        if (!MiyousheStore.Shared.IsHealthy)
        {
            await WriteJson(ctx, new { ok = false, account, region, error = "角色读取失败" }, 503).ConfigureAwait(false);
            return;
        }

        if (setToUid != null)
        {
            if (setToUid.Length > 0 && !roles.Any(role => string.Equals(role.GameUid, setToUid, StringComparison.Ordinal)))
            {
                await WriteJson(ctx, new { ok = false, account, region, error = "该角色不属于所选账号和区服" }, 403)
                    .ConfigureAwait(false);
                return;
            }
            ct.ThrowIfCancellationRequested();
            if (!MiyousheService.SaveDefaultRole(account, setToUid, region, requireSelectedRegion: false))
            {
                await WriteJson(ctx, new { ok = false, account, region, error = "默认角色保存失败" }, 503)
                    .ConfigureAwait(false);
                return;
            }
        }

        string selected = MiyousheService.GetDefaultRole(account, region);
        if (!roles.Any(role => role.GameUid == selected)) selected = "";
        var items = roles.Select(role => new
        {
            gameUid = role.GameUid,
            nickname = role.Nickname,
            level = role.Level,
            region = role.Region,
            display = string.IsNullOrWhiteSpace(role.Nickname) ? role.GameUid : role.Nickname,
            isDefault = role.GameUid == selected
        }).ToArray();
        await WriteJson(ctx, new
        {
            ok = true,
            account,
            region,
            count = items.Length,
            hasDefault = selected.Length > 0,
            defaultRole = selected,
            roles = items,
            reason = roles.Count > 0 && selected.Length == 0 ? "请设置默认角色" : reason
        }).ConfigureAwait(false);
    }
}
