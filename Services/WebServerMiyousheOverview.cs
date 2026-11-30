using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static async Task WriteMiyousheDiaryIncomeAsync(HttpListenerContext ctx, string account)
    {
        var configured = AccountScope.Accounts(App.Config).FirstOrDefault(item =>
            string.Equals(item.UserName, account, StringComparison.OrdinalIgnoreCase) && account.Length > 0);
        if (configured == null)
        {
            await WriteJson(ctx, new { ok = false, error = "请选择有效的账号" }).ConfigureAwait(false);
            return;
        }

        var store = MiyousheStore.Shared;
        var roles = await store.QueryRolesAsync(configured.UserName).ConfigureAwait(false);
        if (!store.IsHealthy)
        {
            await WriteJson(ctx, new { ok = false, error = "米游社札记数据读取失败" }).ConfigureAwait(false);
            return;
        }

        string? selected = ctx.Request.QueryString["gameUid"]?.Trim();
        if (!string.IsNullOrWhiteSpace(selected) && !roles.Any(role => role.GameUid == selected))
        {
            await WriteJson(ctx, new { ok = false, error = "该角色不属于当前账号" }).ConfigureAwait(false);
            return;
        }
        if (string.IsNullOrWhiteSpace(selected))
        {
            string defaultRole = MiyousheService.GetDefaultRole(configured.UserName);
            selected = roles.FirstOrDefault(role => role.GameUid == defaultRole)?.GameUid
                ?? roles.FirstOrDefault()?.GameUid ?? "";
        }

        var periods = await store.QueryDiaryIncomeAsync(configured.UserName, selected, DateTimeOffset.UtcNow)
            .ConfigureAwait(false);
        if (periods == null)
        {
            await WriteJson(ctx, new { ok = false, error = "米游社札记数据读取失败" }).ConfigureAwait(false);
            return;
        }
        await WriteJson(ctx, new
        {
            ok = true,
            gameUid = selected,
            periods = periods.Select(period => new { key = period.Key, period = period.Period, mora = period.Mora,
                primogems = period.Primogems })
        }).ConfigureAwait(false);
    }

    private static async Task WriteMiyousheMoraCompositionAsync(HttpListenerContext ctx)
    {
        string accountId = ctx.Request.QueryString["accountId"]?.Trim() ?? "";
        var account = AccountScope.Accounts(App.Config).FirstOrDefault(item => item.Id == accountId);
        if (account == null || string.IsNullOrWhiteSpace(account.UserName))
        {
            await WriteJson(ctx, new { ok = false, error = "请选择有效的账号" }).ConfigureAwait(false);
            return;
        }
        var key = AccountOverviewData.DiaryKey(account);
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
