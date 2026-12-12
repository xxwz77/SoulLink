using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class WebServer
{
    private sealed record BgiRunOverview(IReadOnlyList<RunRecord>? Runs, string[] PickedNames,
        bool PicksAvailable, string? SignInText);

    private static async Task<BgiRunOverview> ReadBgiRunOverviewAsync(string recordAccount, string user, DateTime day)
    {
        try
        {
            var runs = RunRecordStore.QueryCalendarRunsAsync(recordAccount, day);
            var picks = RunRecordStore.QueryPickedItemsAsync([recordAccount], day);
            var signIn = ReadBgiOverviewSignInTextAsync(user);
            await Task.WhenAll(runs, picks, signIn).ConfigureAwait(false);
            var names = (await picks.ConfigureAwait(false))?.GetValueOrDefault(recordAccount);
            return new(await runs.ConfigureAwait(false), names?.Keys.Order(StringComparer.Ordinal).ToArray() ?? [],
                names != null, await signIn.ConfigureAwait(false));
        }
        catch (Exception error)
        {
            App.AppendErrorLog("WebBgiOverview", error);
            return new(null, [], false, null);
        }
    }

    private static async Task<string?> ReadBgiOverviewSignInTextAsync(string user)
    {
        bool domestic = MiyousheModules.IsEnabled("cn");
        bool overseas = MiyousheModules.IsEnabled("os");
        if (!domestic && !overseas) return "模块未启用";
        try
        {
            var states = await MiyousheStore.Shared.ReadOverviewSignInsAsync([user], DateTime.Today, domestic, overseas,
                CancellationToken.None).ConfigureAwait(false);
            return states?.GetValueOrDefault(user) switch
            {
                null => "暂无记录",
                { Roles: 0 } => "未取得角色",
                { Roles: var roles, Signed: var signed } when roles == signed => "已签到",
                { Signed: > 0 } state => $"{state.Signed}/{state.Roles} 已签到",
                { Failed: true } => "签到异常",
                _ => "待签到",
            };
        }
        catch (Exception error)
        {
            App.AppendErrorLog("WebBgiOverviewSignIn", error);
            return null;
        }
    }

    private static object WebBgiRunRow(RunRecord run, string user, bool hidePairedRunning,
        IReadOnlyDictionary<string, int>? errors) => new
    {
        runId = run.RunId,
        account = user,
        group = run.GroupName,
        startAt = Iso(run.StartAtMs),
        startAtMs = run.StartAtMs,
        endAt = run.EndAtMs is { } end ? Iso(end) : null,
        endAtMs = run.EndAtMs,
        durSec = run.DurMs / 1000.0,
        state = hidePairedRunning && run.State == "Running" ? "Unknown" : run.State,
        scriptCount = run.ScriptCount,
        exp = run.Exp,
        artifactExp = run.ArtifactExp,
        mora = run.Mora,
        picks = run.Picks,
        errorCount = errors?.GetValueOrDefault(run.RunId),
        startDay = run.StartDay,
        endDay = run.EndDay,
        crossDay = run.IsCrossDay,
        backfilled = run.IsBackfilled,
        detail = run.Detail,
        srcFile = Path.GetFileName(run.SrcFileStart),
    };
}
