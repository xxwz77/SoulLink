using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static async Task<string?> SelectMiyousheHistoryRoleAsync(string account, string region,
        string? requestedUid, CancellationToken ct)
    {
        var (roles, _) = await MiyousheService.GetRolesForUiAsync(account, ct, region).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(requestedUid))
            return roles.Any(role => role.GameUid == requestedUid) ? requestedUid : null;

        string selected = MiyousheService.GetDefaultRole(account, region);
        return roles.FirstOrDefault(role => role.GameUid == selected)?.GameUid ?? roles.FirstOrDefault()?.GameUid ?? "";
    }

    private static async Task WriteMiyousheMonthlyHistoryAsync(HttpListenerContext ctx, string account,
        string region, CancellationToken ct)
    {
        var store = MiyousheStore.Shared;
        string? uid = await SelectMiyousheHistoryRoleAsync(account, region, ctx.Request.QueryString["uid"]?.Trim(), ct)
            .ConfigureAwait(false);
        if (uid == null || !store.IsHealthy)
        {
            await WriteMiyousheHistoryErrorAsync(ctx, store.IsHealthy).ConfigureAwait(false);
            return;
        }

        var months = uid.Length == 0 ? [] : await store.QueryMonthlyHistoryAsync(account, uid, ct).ConfigureAwait(false);
        if (months == null)
        {
            await WriteMiyousheHistoryErrorAsync(ctx, false).ConfigureAwait(false);
            return;
        }
        await WriteJson(ctx, new
        {
            ok = true,
            region,
            gameUid = uid,
            months = months.Select(month => new { month = month.Month, primogems = month.Primogems, mora = month.Mora })
        }).ConfigureAwait(false);
    }

    private static async Task WriteMiyousheDiaryIncomeAsync(HttpListenerContext ctx, string account,
        string region, CancellationToken ct)
    {
        var store = MiyousheStore.Shared;
        string? uid = await SelectMiyousheHistoryRoleAsync(account, region, ctx.Request.QueryString["gameUid"]?.Trim(), ct)
            .ConfigureAwait(false);
        if (uid == null || !store.IsHealthy)
        {
            await WriteMiyousheHistoryErrorAsync(ctx, store.IsHealthy).ConfigureAwait(false);
            return;
        }

        var periods = await store.QueryDiaryIncomeAsync(account, uid, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        if (periods == null)
        {
            await WriteMiyousheHistoryErrorAsync(ctx, false).ConfigureAwait(false);
            return;
        }
        await WriteJson(ctx, new
        {
            ok = true,
            region,
            gameUid = uid,
            periods = periods.Select(period => new { key = period.Key, period = period.Period, mora = period.Mora,
                primogems = period.Primogems })
        }).ConfigureAwait(false);
    }

    private static Task WriteMiyousheHistoryErrorAsync(HttpListenerContext ctx, bool hasStore)
        => hasStore ? WriteJson(ctx, new { ok = false, error = "该角色不属于所选账号和区服" }, 403)
            : WriteJson(ctx, new { ok = false, error = "米游社札记数据读取失败" }, 503);

    private static async Task WriteMiyousheMoraCompositionAsync(HttpListenerContext ctx, string? region)
    {
        string accountId = ctx.Request.QueryString["accountId"]?.Trim() ?? "";
        var account = AccountScope.Accounts(App.Config).FirstOrDefault(item => item.Id == accountId);
        if (account == null || string.IsNullOrWhiteSpace(account.UserName))
        {
            await WriteJson(ctx, new { ok = false, error = "请选择有效的账号" }).ConfigureAwait(false);
            return;
        }
        var key = (account.UserName, MiyousheService.GetDefaultRole(account.UserName, region));
        var day = DogfoodRecordReader.CurrentBusinessDay();
        var compositions = await DailyMoraLedger.QueryDiaryCompositionsAsync([key], day).ConfigureAwait(false);
        if (compositions == null)
        {
            await WriteJson(ctx, new { ok = false, error = "本地摩拉数据读取失败" }).ConfigureAwait(false);
            return;
        }

        var composition = compositions.GetValueOrDefault(key);
        bool hasData = composition is not null && (composition.Total != null || composition.Entries.Count > 0);
        var (parts, notes) = hasData ? MoraCompositionPresentation.Breakdown(composition!)
            : (Array.Empty<MoraCompositionPresentation.Part>(), Array.Empty<string>());
        var entries = hasData ? MoraCompositionPresentation.Sources(composition!) : Array.Empty<MoraCompositionPresentation.Entry>();
        await WriteJson(ctx, new
        {
            ok = true,
            accountName = account.Caption,
            businessDay = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            total = composition?.Total?.Amount,
            partial = composition?.Total?.IsPartial == true,
            recordCount = composition?.Entries.Count ?? 0,
            parts = parts.Select(part => new { label = part.Label, summary = part.Summary, share = part.Share,
                tierDetails = part.TierDetails }),
            notes,
            entries = entries.Select(entry => new { time = entry.Time, source = entry.Source, amount = entry.Amount })
        }).ConfigureAwait(false);
    }
}
