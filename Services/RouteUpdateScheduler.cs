using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

public static class RouteUpdateSchedulerHost
{
    private static RouteUpdateScheduler? _instance;
    private static readonly Lock Sync = new();

    public static void StartOnce()
    {
        lock (Sync) _instance ??= new RouteUpdateScheduler();
    }

    public static void Shutdown() => _ = ShutdownAsync();

    internal static Task ShutdownAsync()
    {
        lock (Sync)
        {
            var instance = _instance;
            _instance = null;
            return instance?.StopAsync() ?? Task.CompletedTask;
        }
    }

    internal static bool TrySuspendForUpdate()
    {
        lock (Sync) return _instance?.TrySuspendForUpdate() == true;
    }

    internal static void ResumeAfterFailedUpdate()
    {
        lock (Sync) _instance?.ResumeAfterFailedUpdate();
    }

    public static void Wake()
    {
        lock (Sync) _instance?.Start();
    }
}

/// <summary>按统一节拍读取路线更新计划，复用手动更新入口。</summary>
public sealed class RouteUpdateScheduler : IDisposable
{
    public const int TickSeconds = 5;

    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private IDisposable? _tickSub;
    private Task? _activity;
    private bool _stopping;
    private bool _suspended;
    private bool _reportedFailure;

    public RouteUpdateScheduler() => Start();

    public void Start()
    {
        lock (_sync)
        {
            if (!_stopping)
                _tickSub ??= TickHub.RegisterBackground("RouteUpdateScheduler", TickSeconds, Tick);
        }
    }

    public void Stop() => _ = StopAsync();

    public void Dispose() => _ = StopAsync();

    internal bool TrySuspendForUpdate()
    {
        lock (_sync)
        {
            if (_stopping || _activity is { IsCompleted: false }) return false;
            _suspended = true;
            return true;
        }
    }

    internal void ResumeAfterFailedUpdate()
    {
        lock (_sync) _suspended = false;
    }

    internal async Task StopAsync()
    {
        Task? activity;
        lock (_sync)
        {
            if (_stopping) return;
            _stopping = true;
            _tickSub?.Dispose();
            _tickSub = null;
            activity = _activity;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (activity != null) await activity.ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private void Tick()
    {
        TaskCompletionSource completion;
        CancellationToken cancellationToken;
        lock (_sync)
        {
            if (_stopping || _suspended || _activity is { IsCompleted: false }) return;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _activity = completion.Task;
            cancellationToken = _lifetime.Token;
        }
        _ = RunTickAsync(completion, cancellationToken);
    }

    private async Task RunTickAsync(TaskCompletionSource completion, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cfg = App.Config;
            var settings = cfg?.Settings?.RouteUpdate;
            if (settings?.Schedule is not { Enabled: true, Paused: false } spec) return;
            var targets = settings.ActiveTargets();
            bool runFull = targets.Any(path => !RouteRepository.ManagesTarget(path));
            bool runSelected = RouteRepository.HasScheduledTargets(targets);
            if (!runFull && !runSelected) return;

            var now = DateTime.Now;
            if (spec.Kind == ScheduleKind.Interval)
            {
                // 间隔计划用上次执行时间判断到期。NextRun 在到期后会直接计算一个将来的时间。
                int interval = Math.Max(1, spec.IntervalSeconds) + Math.Max(0, spec.PostRunDelaySeconds);
                if (spec.LastRunAt == null)
                {
                    spec.LastRunAt = now;
                    try { ConfigStore.Save(cfg!); } catch { }
                    LogBus.Info("路线更新定时已启动",
                        "每 " + Math.Max(1, spec.IntervalSeconds / 3600) + " 小时，首次 "
                        + now.AddSeconds(interval).ToString("MM-dd HH:mm") + " 执行");
                    return;
                }
                if (now < spec.LastRunAt.Value.AddSeconds(interval)) return;
            }
            else
            {
                var next = ScheduleCalculator.NextRun(spec, now);
                if (next == null || now < next.Value.AddSeconds(-2)) return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            DateTime? following = null;
            try
            {
                following = ScheduleCalculator.MarkRunCompleted(spec, now);
                settings.LastRunAt = now;
                ConfigStore.Save(cfg!);
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("RouteUpdateScheduler.MarkRun", ex);
            }

            LogBus.Info("定时触发「路线更新」",
                "计划：" + spec.Display
                + (following != null ? "　下次：" + following.Value.ToString("MM-dd HH:mm:ss") : ""));

            try
            {
                var messages = new System.Collections.Generic.List<string>();
                bool ok = true;
                if (runFull)
                {
                    var full = await RouteUpdater.RunScheduledAsync(settings, line => LogBus.Info("路线更新", line),
                        cancellationToken).ConfigureAwait(false);
                    messages.Add(full.Message);
                    ok = full.Ok;
                }
                if (runSelected)
                {
                    var selected = await RouteRepository.RunScheduledAsync(targets, cancellationToken).ConfigureAwait(false);
                    messages.Add($"已更新订阅路线 {selected.Updated} 条，失败 {selected.Failed} 条。");
                    ok &= selected.Failed == 0;
                }
                cancellationToken.ThrowIfCancellationRequested();
                settings.LastResult = string.Join(" ", messages);
                LogBus.Write(ok ? LogLevel.Ok : LogLevel.Error,
                    "定时「路线更新」" + (ok ? "成功" : "失败"), settings.LastResult);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                settings.LastResult = "定时路线更新已停止。";
                LogBus.Info(settings.LastResult);
            }
            catch (Exception ex)
            {
                settings.LastResult = "异常：" + ex.Message;
                LogBus.Error("定时「路线更新」异常：" + ex.Message);
            }
            finally
            {
                try { ConfigStore.Save(cfg!); } catch { }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_reportedFailure)
            {
                _reportedFailure = true;
                App.AppendErrorLog("RouteUpdateScheduler.Tick", ex);
            }
        }
        finally { completion.TrySetResult(); }
    }
}
