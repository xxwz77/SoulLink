using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopReleaseSchedule : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly CoopPresenceAccess _access;
    private readonly CoopManualHostTasks _manualHostTasks;
    private readonly CoopAlternateIdleClose _idleClose;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly FileSystemWatcher _journal;
    private readonly IDisposable _tick;
    private Task _work = Task.CompletedTask;
    private Task _manualWork = Task.CompletedTask;
    private Task _idleWork = Task.CompletedTask;
    private DateTimeOffset? _checkAt;
    private DateTimeOffset _manualCheckAt;
    private DateTimeOffset _idleCheckAt;
    private int _changed = 1;
    private int _manualChanged = 1;
    private bool _suspended;
    private bool _stopping;

    internal CoopReleaseSchedule(CoopPresenceAccess access, CoopManualHostTasks manualHostTasks, CoopLaunchSettings launchSettings,
        CoopRoomSettingsApi api, string dataDirectory)
    {
        _access = access;
        _manualHostTasks = manualHostTasks;
        _idleClose = new(launchSettings, api);
        _journal = new FileSystemWatcher(Path.Combine(dataDirectory, "coop-wait-room"), "journal.sqlite")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };
        _journal.Changed += (_, _) => Signal();
        _journal.Created += (_, _) => Signal();
        _journal.Renamed += (_, _) => Signal();
        _journal.Error += (_, _) => Signal();
        _journal.EnableRaisingEvents = true;
        _tick = TickHub.RegisterBackground("联机狗粮释放与后续任务", 1, Check);
    }

    private void Signal()
    {
        Interlocked.Exchange(ref _changed, 1);
        Interlocked.Exchange(ref _manualChanged, 1);
    }

    private void Check()
    {
        lock (_gate)
        {
            if (_stopping || _suspended) return;
            var now = DateTimeOffset.UtcNow;
            var token = _lifetime.Token;
            if (_work.IsCompleted &&
                (Interlocked.Exchange(ref _changed, 0) != 0 || _checkAt is { } scheduled && scheduled <= now))
                _work = Task.Run(() => CheckAsync(token));
            if (_manualWork.IsCompleted && (Interlocked.Exchange(ref _manualChanged, 0) != 0 || _manualCheckAt <= now))
            {
                _manualCheckAt = now.AddSeconds(15);
                _manualWork = Task.Run(() => CheckManualAsync(token));
            }
            if (_idleWork.IsCompleted && _idleCheckAt <= now && _idleClose.Needed)
            {
                _idleCheckAt = now.AddSeconds(5);
                _idleWork = Task.Run(() => CheckIdleAsync(token));
            }
        }
    }

    private async Task CheckIdleAsync(CancellationToken ct)
    {
        try { await _idleClose.CheckAsync(_access, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException or HttpRequestException or OperationCanceledException)
        {
            ApplicationLog.Write("app", $"feature=coop_alternate_idle_close phase=check error={ex.GetType().Name}");
        }
    }

    private async Task CheckManualAsync(CancellationToken ct)
    {
        try { await _manualHostTasks.CheckAsync(_access, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        {
            ApplicationLog.Write("app", $"feature=coop_manual_host_task phase=check error={ex.GetType().Name}");
        }
    }

    private DateTimeOffset? NextRelease()
    {
        DateTimeOffset? earliest = null;
        foreach (var seat in _access.AuthorizedSeats())
        {
            if (seat.Selection.Role != LocalRole.Alternate ||
                _access.ReadRoleStatus(seat.Selection) is not
                    { Ride: { } ride, Release: { Closed: false } release } ||
                release.AttemptId != ride.Ride) continue;
            if (earliest == null || release.DueAt < earliest.Value) earliest = release.DueAt;
        }
        return earliest;
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            var due = NextRelease();
            if (due is { } scheduled && scheduled <= DateTimeOffset.UtcNow)
            {
                ct.ThrowIfCancellationRequested();
                await _access.MaintainPresenceAsync(ct).ConfigureAwait(false);
                due = NextRelease();
            }
            var now = DateTimeOffset.UtcNow;
            lock (_gate) _checkAt = due <= now ? now.AddSeconds(3) : due;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            HttpRequestException or JsonException)
        {
            ApplicationLog.Write("app", $"feature=coop_release_schedule error={ex.GetType().Name}");
            lock (_gate) _checkAt = DateTimeOffset.UtcNow.AddSeconds(3);
        }
    }

    internal bool TrySuspend()
    {
        lock (_gate)
        {
            if (_stopping || !_work.IsCompleted || !_manualWork.IsCompleted || !_idleWork.IsCompleted) return false;
            _suspended = true;
            return true;
        }
    }

    internal void Resume()
    {
        lock (_gate)
        {
            _suspended = false;
            Signal();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task work;
        lock (_gate)
        {
            _stopping = true;
            work = Task.WhenAll(_work, _manualWork, _idleWork);
        }
        _tick.Dispose();
        _journal.Dispose();
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { await work.ConfigureAwait(false); }
        finally { _lifetime.Dispose(); }
    }
}
