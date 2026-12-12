using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class MiyousheBatchService
{
    internal static event Action<string,string,string,string>? SignBatchRecorded;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly object ManualGate = new();
    private static readonly Dictionary<(string Account, string Region), ManualBatch> PendingManual = new();
    internal static Func<HttpClient, string, IMiyousheTaskClient>? ClientFactoryForTest;
    internal static Func<int, Task>? DelayForTest;
    internal static readonly List<int> BackoffCurveForTest = new();
    internal static readonly List<int> RequestIntervalsForTest = new();
    internal static Func<int, Task>? PacingForTest;
    internal static int Running => Gate.CurrentCount == 0 ? 1 : 0;

    internal sealed record ManualBatch(string Id, Task<IReadOnlyList<MiyousheTaskExecution>> Completion,
        CancellationToken Activity, MiyousheSignPreferences.Options Options);

    internal static ManualBatch? QueueManual(string account, string region, CancellationToken activity,
        MiyousheSignPreferences.Options options)
    {
        var key = (account.ToUpperInvariant(), region);
        lock (ManualGate)
        {
            if (PendingManual.TryGetValue(key, out var pending) && !pending.Activity.IsCancellationRequested)
                return pending.Options.SameSelection(options) ? pending : null;

            string id = Guid.NewGuid().ToString("N");
            var work = Task.Run(async () =>
            {
                try
                {
                    return await RunCoreAsync(account, scheduled: false, activity, region, id, waitForTurn: true, options)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (activity.IsCancellationRequested)
                {
                    return new[] { Terminal(id, account, region, "cancelled", "区服模块已停用，签到取消") };
                }
                catch (Exception)
                {
                    return new[] { Terminal(id, account, region, "failed", "无法保存本次签到记录") };
                }
                finally
                {
                    lock (ManualGate)
                        if (PendingManual.GetValueOrDefault(key)?.Id == id) PendingManual.Remove(key);
                }
            });
            return PendingManual[key] = new(id, work, activity, options);
        }
    }

    internal static Task<IReadOnlyList<MiyousheTaskExecution>> RunAsync(string account, bool scheduled,
        CancellationToken ct, string? targetRegion = null)
    {
        string region = targetRegion ?? MiyousheService.RegionFor(account);
        return RunCoreAsync(account, scheduled, ct, region, Guid.NewGuid().ToString("N"), waitForTurn: false);
    }

    private static async Task<IReadOnlyList<MiyousheTaskExecution>> RunCoreAsync(string account, bool scheduled,
        CancellationToken ct, string region, string batch, bool waitForTurn,
        MiyousheSignPreferences.Options? confirmed = null)
    {
        var settings = App.Config.Settings;
        var notify = SignBatchRecorded;
        long start = NowMs();
        var results = new List<MiyousheTaskExecution>();
        bool acquired = false;
        await MiyousheStore.Shared.SaveBatchAsync(new(batch, account, "running", start, 0), CancellationToken.None)
            .ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (scheduled && (!settings.MiyousheSignEnabled || !MiyousheSignPreferences.AccountEnabled(settings, account, region)))
            {
                results.Add(Terminal(batch, account, region, "skipped", "自动签到已停用"));
                return results;
            }

            acquired = await Gate.WaitAsync(waitForTurn ? Timeout.Infinite : 0, ct).ConfigureAwait(false);
            if (!acquired)
            {
                results.Add(Terminal(batch, account, region, "queued", "另一批次进行中"));
                return results;
            }

            if (waitForTurn && !AccountScope.Accounts().Any(item =>
                string.Equals(item.UserName, account, StringComparison.OrdinalIgnoreCase)))
            {
                results.Add(Terminal(batch, account, region, "cancelled", "账号已不在本机管理范围内"));
                return results;
            }
            var options = confirmed == null ? MiyousheSignPreferences.Read(settings, account, region) :
                await MiyousheSignPreferences.AccessAsync(account, region, null, ct).ConfigureAwait(false);
            if (confirmed != null && !confirmed.SameSelection(options))
            {
                results.Add(Terminal(batch, account, region, "cancelled", "排队期间登录、签到项目或讨论区已变化，请重新确认"));
                return results;
            }
            var credential = await MiyousheCredentialStore.LoadAsync(account, region, ct).ConfigureAwait(false);
            if (confirmed != null && confirmed.LoginRevision != (credential?.Revision ?? ""))
            {
                results.Add(Terminal(batch, account, region, "cancelled", "登录状态已变化，请重新确认"));
                return results;
            }
            if (credential == null)
            {
                results.Add(new(batch, account, region, "all", "", "needs_login", -10001, "请先登录对应区服", 0, 0, NowMs()));
                return results;
            }
            var login = await MiyousheService.LoginStatusAsync(account, ct, region, credential).ConfigureAwait(false);
            if (login.State == "needs_login")
            {
                results.Add(new(batch, account, region, "all", "", "needs_login", -10001, login.Detail, 0, 0, NowMs()));
                return results;
            }
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                { Timeout = TimeSpan.FromSeconds(20) };
            async Task<bool> StillConfirmedAsync(CancellationToken token)
            {
                if (confirmed == null) return false;
                try
                {
                    var current = await MiyousheSignPreferences.AccessAsync(account, region, null, token).ConfigureAwait(false);
                    return confirmed.SameSelection(current);
                }
                catch (ArgumentException) { return false; } // The account was removed while we waited.
            }
            var client = ClientFactoryForTest?.Invoke(http, region) ?? new MiyousheTaskClient(http, region, StillConfirmedAsync);
            await RunProjectsAsync(batch, account, region, settings, options, credential, client, scheduled, results, ct)
                .ConfigureAwait(false);
            if (results.Any(row => StopsBatch(row.State)))
                foreach (var item in options.Projects.Where(p => p.Enabled && (!scheduled || !p.Community)))
                    if (!results.Any(row => row.TaskId == item.Id))
                        results.Add(Skip(batch, account, region, item.Id, "本批已停止，未执行"));
            if (results.Count == 0)
                results.Add(Terminal(batch, account, region, "skipped", "此区服暂无可执行的签到项目"));
            return results;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            results.Add(Terminal(batch, account, region, "cancelled", "区服模块已停用，剩余签到取消"));
            throw;
        }
        catch (Exception)
        {
            results.Add(Terminal(batch, account, region, "failed", "签到执行失败，请稍后重试"));
            return results;
        }
        finally
        {
            try
            {
                string state = ct.IsCancellationRequested || results.Any(item => item.State == "cancelled") ? "cancelled"
                    : results.Any(item => item.State is "failed" or "risk" or "needs_login" or "queued") ? "failed"
                    : results.Any(item => item.State == "unverified") ? "unverified" : "completed";
                if (!await MiyousheStore.Shared.CompleteSignBatchAsync(new(batch, account, state, start, NowMs()), results)
                    .ConfigureAwait(false))
                    throw new IOException("无法保存本次签到记录");
                if (state == "failed" || (state == "completed" && results.Any(r => r.State is "success" or "already")))
                    notify?.Invoke(batch, account, region, results.Any(r => r.State == "needs_login")
                        ? "needs_login" : state == "failed" ? "failed" : results.Any(r => r.State == "success") ? "success" : "already");
            }
            finally { if (acquired) Gate.Release(); }
        }
    }

    private static async Task RunProjectsAsync(string batch, string account, string region, AppSettings settings,
        MiyousheSignPreferences.Options options, MiyousheCredential credential, IMiyousheTaskClient client, bool scheduled, List<MiyousheTaskExecution> results,
        CancellationToken ct)
    {
        string day = DateTime.Now.ToString("yyyy-MM-dd");
        var selected = options.EnabledIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var game in MiyousheSignPreferences.Projects(settings, account, region))
        {
            ct.ThrowIfCancellationRequested();
            string id = MiyousheSignPreferences.ProjectId(game);
            if (!selected.Contains(id))
            {
                results.Add(Skip(batch, account, region, id, "分项开关关闭"));
                continue;
            }
            if (scheduled && await MiyousheStore.Shared.HasTaskSuccessAsync(account, id, day, ct).ConfigureAwait(false))
            {
                results.Add(Skip(batch, account, region, id, "今日已完成"));
                continue;
            }
            if (id == MiyousheSignPreferences.DomesticGenshin)
            {
                var sign = await MiyousheService.SignForLoginAsync(account, region, credential.Revision, ct).ConfigureAwait(false);
                string state = sign.ok ? (sign.signed > 0 ? "success" : "already") : sign.state ?? "failed";
                results.Add(new(batch, account, region, id, "", state, 0, sign.error ?? "原神签到已处理", 0, 0, NowMs()));
                if (StopsBatch(state)) return;
                continue;
            }
            var result = await client.GameAsync(batch, account, credential, game, day, ct).ConfigureAwait(false);
            results.Add(result);
            if (StopsBatch(result.State)) return;
            if (PacingForTest != null) await PacingForTest(Math.Clamp(settings.MiyousheCommunityDelaySeconds, 8, 120)).ConfigureAwait(false);
            else await DelayAsync(0, ct).ConfigureAwait(false);
        }

        if (scheduled || region != "cn") return;
        if (options.Projects.Any(p => p is { Enabled: true, Community: true }) &&
            (await MiyousheCredentialStore.LoadAsync(account, region, ct).ConfigureAwait(false))?.Revision != credential.Revision)
        {
            results.Add(Terminal(batch, account, region, "cancelled", "登录状态已变化，酒馆任务已取消"));
            return;
        }
        foreach (var task in MiyousheCatalog.Community.Values.Where(task => task.Region == region))
        {
            ct.ThrowIfCancellationRequested();
            string id = task.Id + "@" + region;
            if (!selected.Contains(id))
            {
                results.Add(Skip(batch, account, region, id, "分项开关关闭"));
                continue;
            }
            var result = await client.CommunityAsync(batch, account, credential, task, [options.ForumId ?? "2"],
                Math.Clamp(settings.MiyousheCommunityMaxRetries, 0, 3),
                Math.Clamp(settings.MiyousheCommunityBackoffBaseSeconds, 5, 300),
                seconds => DelayAsync(seconds, ct), ct).ConfigureAwait(false);
            results.Add(result);
            if (StopsBatch(result.State)) return;
        }
    }

    private static bool StopsBatch(string state) => state is "needs_login" or "risk" or "cancelled";

    private static MiyousheTaskExecution Skip(string batch, string account, string region, string id, string detail)
        => new(batch, account, region, id, "", "skipped", 0, detail, 0, 0, NowMs());

    private static MiyousheTaskExecution Terminal(string batch, string account, string region, string state, string detail)
        => new(batch, account, region, "all", "", state, 0, detail, 0, 0, NowMs());

    private static async Task DelayAsync(int seconds, CancellationToken ct)
    {
        if (seconds > 0 && DelayForTest != null) BackoffCurveForTest.Add(seconds);
        if (DelayForTest != null) { await DelayForTest(seconds).ConfigureAwait(false); return; }
        await Task.Delay(TimeSpan.FromSeconds(seconds > 0 ? seconds :
            Math.Clamp(App.Config.Settings.MiyousheCommunityDelaySeconds, 8, 120)), ct).ConfigureAwait(false);
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
