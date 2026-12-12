using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using SoulLink.Models;

namespace SoulLink.Services;

public static class AutomationRunner
{
    private static readonly ConcurrentDictionary<string, byte> Running = new(StringComparer.Ordinal);

    public static Task RunAsync(AppConfig config, AutomationProfile profile, TextBlock? status = null)
        => RunAsync(config, profile, null, status, ScheduleRunnerHost.ShutdownCts.Token);

    internal static (Account Account, ActionItem Action)[] ResolveSteps(AppConfig config, AutomationProfile profile)
    {
        var accountIds = (profile.AccountIds ?? []).ToHashSet(StringComparer.Ordinal);
        var actionIds = (profile.ActionIds ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var accounts = config.Accounts.Where(account => account != null && accountIds.Contains(account.Id))
            .GroupBy(account => account.Id, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .Select(group => group.Single()).Where(account => AccountScope.IsAllowed(account, config))
            .OrderBy(account => account.SortOrder);
        return (from account in accounts
                from id in actionIds
                let action = FlowActionBinding.ResolveAction(id, account, config, out _)
                where action != null
                select (account, action!)).ToArray();
    }

    internal static Task RunScheduledAsync(AppConfig config, AutomationProfile profile, DateTime now, DateTime startedAt,
        CancellationToken ct)
    {
        if (!profile.Enabled || !TimeSpan.TryParseExact(profile.DailyTime, @"hh\:mm", CultureInfo.InvariantCulture, out var time)
            || now.Hour != time.Hours || now.Minute != time.Minutes)
            return Task.CompletedTask;
        var due = now.Date.Add(time);
        if (due < startedAt && startedAt - due < TimeSpan.FromMinutes(1)) return Task.CompletedTask;
        string occurrence = now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return profile.LastScheduledOccurrence == occurrence ||
            profile.LastRun?.StartsWith(occurrence, StringComparison.Ordinal) == true
            ? Task.CompletedTask : RunAsync(config, profile, occurrence, null, ct);
    }

    private static async Task RunAsync(AppConfig config, AutomationProfile profile, string? occurrence,
        TextBlock? status, CancellationToken ct)
    {
        if (!config.AutomationProfiles.Contains(profile) || !Running.TryAdd(profile.Id, 0))
        {
            if (status != null) status.Text = "配置组已删除或正在执行。";
            return;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var steps = ResolveSteps(config, profile);

            if (occurrence != null)
            {
                if (!profile.Enabled || profile.LastScheduledOccurrence == occurrence) return;
                string? previous = profile.LastScheduledOccurrence;
                profile.LastScheduledOccurrence = occurrence;
                try { await ConfigStore.SaveConfirmedAsync(config); }
                catch
                {
                    profile.LastScheduledOccurrence = previous;
                    throw;
                }
            }

            int success = 0;
            foreach (var (account, action) in steps)
            {
                ct.ThrowIfCancellationRequested();
                string selectedAccountId = account.Id;
                string selectedActionId = action.Id;
                bool StillSelected() => !ct.IsCancellationRequested && config.AutomationProfiles.Contains(profile)
                    && (occurrence == null || profile.Enabled)
                    && profile.AccountIds?.Contains(selectedAccountId) == true && profile.ActionIds?.Contains(selectedActionId) == true
                    && config.Accounts.Count(candidate => candidate?.Id == selectedAccountId) == 1
                    && config.Accounts.Contains(account) && AccountScope.IsAllowed(account, config)
                    && ReferenceEquals(FlowActionBinding.ResolveAction(selectedActionId, account, config, out _), action);
                if (!StillSelected()) continue;

                var result = await Task.Run(() => ActionService.ExecuteAutomationActionAsync(action, config, ct,
                    bringToForeground: occurrence == null, authorize: StillSelected), ct);
                if (result.Ok) success++;
                LogBus.Write(result.Ok ? LogLevel.Ok : LogLevel.Error, "自动化 · " + action.Name, result.Message);
                if (status != null) status.Text = action.Name + "：" + (result.Ok ? "成功" : "失败") + " · " + result.Message;
            }

            ct.ThrowIfCancellationRequested();
            if (!config.AutomationProfiles.Contains(profile)) return;
            profile.RunCount = profile.RecordedRunCount + 1;
            profile.LastRun = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            ConfigStore.Save(config);
            if (status != null) status.Text = "流程完成：" + success + "/" + steps.Length + " 成功。";
        }
        finally { Running.TryRemove(profile.Id, out _); }
    }
}

public sealed class AutomationScheduler : IDisposable
{
    private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ScheduleRunnerHost.ShutdownCts.Token);
    private readonly DateTime _startedAt = DateTime.Now;
    private readonly IDisposable _tick;
    private bool _disposed;

    public AutomationScheduler() => _tick = TickHub.Register("LegacyAutomationScheduler", 20, Tick);

    private void Tick()
    {
        if (_disposed || _lifetime.IsCancellationRequested) return;
        var config = App.Config;
        var now = DateTime.Now;
        var ct = _lifetime.Token;
        foreach (var profile in config.AutomationProfiles.ToArray())
            _ = RunScheduledAsync(config, profile, now, _startedAt, ct);
    }

    private static async Task RunScheduledAsync(AppConfig config, AutomationProfile profile, DateTime now, DateTime startedAt,
        CancellationToken ct)
    {
        try { await AutomationRunner.RunScheduledAsync(config, profile, now, startedAt, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { LogBus.Error("定时自动化失败", ex.Message); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tick.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
