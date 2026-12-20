using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Plugins.OfficialData;

public sealed class OfficialDataPlugin : IOfficialDataModule
{
#if MIYOUSHE
    public string Id => MiyousheModules.DomesticId;
    private const string Region = "cn";
#else
    public string Id => MiyousheModules.OverseasId;
    private const string Region = "os";
#endif

    private readonly object _gate = new();
    private readonly Dictionary<string, SignAttempt> _signAttempts =
        new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _activity;
    private IDisposable? _tick;
    private Task _periodicWork = Task.CompletedTask;

    private sealed record SignAttempt(DateOnly Day, bool Done, int Count, DateTimeOffset RetryAt);

    public CancellationToken ActivityToken
    {
        get { lock (_gate) return _activity?.Token ?? new CancellationToken(canceled: true); }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_activity != null) return;
            _activity = new CancellationTokenSource();
            _tick = TickHub.RegisterBackground(Id + ".Daily", 60, Schedule);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? activity;
        Task work;
        lock (_gate)
        {
            activity = _activity;
            _activity = null;
            _tick?.Dispose();
            _tick = null;
            work = _periodicWork;
        }
        if (activity == null) return;
        using (activity)
        {
            await activity.CancelAsync().ConfigureAwait(false);
            await work.ConfigureAwait(false);
        }
    }

    public FrameworkElement CreateLobbyView() => new OfficialDataView(Region, ActivityToken);

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is OfficialDataView page) page.SetActive(active);
    }

    private void Schedule()
    {
        lock (_gate)
        {
            if (_activity != null && _periodicWork.IsCompleted)
                _periodicWork = TickAsync(_activity.Token);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        try
        {
            await MiyousheHost.ScheduledWork.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var config = App.Config;
                var settings = config.Settings;
                if (!settings.MiyousheSignEnabled && !settings.MiyousheLedgerEnabled) return;

                var accounts = AccountScope.Accounts(config).Select(account => account.UserName)
                    .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (string account in accounts)
                {
                    ct.ThrowIfCancellationRequested();
                    if (settings.MiyousheSignEnabled && DateTime.Now.TimeOfDay >= MiyousheSignPreferences.TimeOfDay(settings))
                        await SignIfDueAsync(settings, account, ct).ConfigureAwait(false);
                    if (settings.MiyousheLedgerEnabled)
                        await PullIfDueAsync(settings, account, ct).ConfigureAwait(false);
                }
            }
            finally { MiyousheHost.ScheduledWork.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            ApplicationLog.Write(Id, $"operation=schedule result=failed reason={error.GetType().Name}");
            LogBus.Warn(Id + " 定时任务读取失败，稍后重试");
        }
    }

    private async Task SignIfDueAsync(AppSettings settings, string account, CancellationToken ct)
    {
        if (MiyousheService.Running != 0 || MiyousheBatchService.Running != 0 ||
            !MiyousheSignPreferences.AccountEnabled(settings, account, Region) ||
            !MiyousheSignPreferences.Projects(settings, account, Region).Any(game =>
                MiyousheSignPreferences.ProjectEnabled(settings, account, MiyousheSignPreferences.ProjectId(game))))
            return;

        var day = DateOnly.FromDateTime(DateTime.Today);
        var previous = _signAttempts.GetValueOrDefault(account);
        if (previous?.Day != day) previous = null;
        if (previous is { Done: true } or { Count: >= 5 } || previous?.RetryAt > DateTimeOffset.UtcNow) return;
        if (await MiyousheCredentialStore.LoadAsync(account, Region, ct).ConfigureAwait(false) == null) return;

        var results = await MiyousheBatchService.RunAsync(account, scheduled: true, ct, Region).ConfigureAwait(false);
        bool done = !results.Any(result => result.State is "failed" or "risk" or "needs_login" or "queued");
        ApplicationLog.Write(Id, $"operation=sign automatic=true items={results.Count} retry={!done} attempt={(previous?.Count ?? 0) + 1}");
        _signAttempts[account] = new(day, done, (previous?.Count ?? 0) + 1,
            DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(settings.MiyousheRetryMinutes, 1, 1440)));
        await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(2, 6)), ct).ConfigureAwait(false);
    }

    private async Task PullIfDueAsync(AppSettings settings, string account, CancellationToken ct)
    {
        if (MiyousheService.Running != 0) return;
        string uid = MiyousheService.GetDefaultRole(account, Region);
        if (string.IsNullOrEmpty(uid)) return;

        var interval = TimeSpan.FromHours(MiyousheHost.LedgerIntervalHours(settings.MiyousheLedgerIntervalMinutes));
        long? last = await MiyousheHost.LastLedgerAttemptTickAsync(account, uid, ct).ConfigureAwait(false);
        long due = Environment.TickCount64;
        if (last is long tick && due - tick < interval.TotalMilliseconds) return;
        if (await MiyousheCredentialStore.LoadAsync(account, Region, ct).ConfigureAwait(false) == null) return;

        var result = await MiyousheService.RunForAccountAsync(account, false, true, ct, expectedLedgerUid: uid,
            region: Region).ConfigureAwait(false);
        ApplicationLog.Write(Id, $"operation=ledger automatic=true success={result.ok} deferred={result.state is "queued" or "changed"}");
        if (result.state is not ("queued" or "changed")) MiyousheHost.NoteLedgerAttempt(account, uid, due);
        await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(2, 6)), ct).ConfigureAwait(false);
    }
}
