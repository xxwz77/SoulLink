using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopLaunchSettings
{
    internal const int MaxIdleCloseMinutes = 1440;

    internal sealed record Recovery(bool RestartOnMenuTimeout, bool RetryStartup);
    internal sealed record Options(bool Enabled, int Seconds, Dictionary<string, bool>? CloseGameByAccount = null,
        Dictionary<string, int>? IdleCloseMinutesByAccount = null,
        Dictionary<string, CoopMainRoleWindow>? RoleWindowByBinding = null,
        Dictionary<string, bool>? IndependentGuests = null,
        Dictionary<string, Recovery?>? RecoveryByAccount = null,
        Dictionary<string, bool>? StandbyRestartByAccount = null)
    {
        internal bool IsValid => Seconds is >= 1 and <= 30;
    }

    private readonly string _path;
    internal CoopLaunchQueue Queue { get; }
    internal StandbyInterlock Standby { get; } = new();
    private Options _current = new(true, 10);
    internal Options Current => Volatile.Read(ref _current);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Guid Ride, string Message)> _progress = new();
    internal void Report(string accountId, Guid ride, string message) => _progress[accountId] = (ride, message);
    internal string? Progress(string accountId, Guid ride) =>
        _progress.TryGetValue(accountId, out var last) && last.Ride == ride ? last.Message : null;

    internal bool CloseGameBeforeLaunch(string accountId) => Current.CloseGameByAccount?.GetValueOrDefault(accountId) == true;
    // A main account's existing departure preference only applies when hosting.
    internal bool RestartGuest(string id, bool standby) => standby
        ? Current.StandbyRestartByAccount?.GetValueOrDefault(id) == true : CloseGameBeforeLaunch(id);

    internal void SaveGuestRestart(string id, bool standby, bool restart)
    {
        if (!standby)
        {
            SaveDeparture(id, restart, null);
            return;
        }
        var options = Current;
        var settings = new Dictionary<string, bool>(options.StandbyRestartByAccount ?? [], StringComparer.Ordinal);
        if (restart) settings[id] = true;
        else settings.Remove(id);
        Save(options with { StandbyRestartByAccount = settings });
    }
    internal bool IndependentGuest(string id) => Current.IndependentGuests?.GetValueOrDefault(id) == true;
    internal void SaveIndependentGuest(string id, bool enabled)
    {
        var options = Current;
        var guests = new Dictionary<string, bool>(options.IndependentGuests ?? [], StringComparer.Ordinal);
        if (enabled) guests[id] = true;
        else guests.Remove(id);
        Save(options with { IndependentGuests = guests });
    }
    internal int IdleCloseMinutes(string accountId) => Current.IdleCloseMinutesByAccount?.GetValueOrDefault(accountId)
        is > 0 and <= MaxIdleCloseMinutes and int minutes ? minutes : 0;
    internal bool HasIdleCloseSettings => Current.IdleCloseMinutesByAccount is { Count: > 0 };

    internal CoopMainRoleWindow? RoleWindow(CoopMainOnlineKey key, string accountId) =>
        Current.RoleWindowByBinding?.GetValueOrDefault(RoleWindowKey(key, accountId)) is { IsValid: true } window ? window : null;

    internal void SaveRoleWindow(CoopMainOnlineKey key, string accountId, CoopMainRoleWindow? window)
    {
        if (window is { IsValid: false }) throw new ArgumentException("两个时间必须不同。", nameof(window));
        var options = Current;
        var windows = options.RoleWindowByBinding == null
            ? new Dictionary<string, CoopMainRoleWindow>(StringComparer.Ordinal)
            : new Dictionary<string, CoopMainRoleWindow>(options.RoleWindowByBinding, StringComparer.Ordinal);
        string binding = RoleWindowKey(key, accountId);
        if (window == null) windows.Remove(binding);
        else
        {
            var prior = windows.GetValueOrDefault(binding);
            windows[binding] = prior is { Generation: var generation } && generation != Guid.Empty &&
                prior.Start == window.Start && prior.Switch == window.Switch
                ? prior : window with { Generation = Guid.NewGuid() };
        }
        Save(options with { RoleWindowByBinding = windows });
    }

    internal static string RoleWindowKey(CoopMainOnlineKey key, string accountId) => key.FlowId + "/" + accountId;

    internal void SaveIdleClose(string accountId, int minutes)
    {
        if (minutes is < 0 or > MaxIdleCloseMinutes) throw new ArgumentOutOfRangeException(nameof(minutes));
        var options = Current;
        var settings = options.IdleCloseMinutesByAccount == null
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : new Dictionary<string, int>(options.IdleCloseMinutesByAccount, StringComparer.Ordinal);
        if (minutes > 0) settings[accountId] = minutes;
        else settings.Remove(accountId);
        Save(options with { IdleCloseMinutesByAccount = settings });
    }

    private static readonly Recovery DefaultRecovery = new(false, false);

    internal Recovery? RecoveryFor(string id)
    {
        var options = Current;
        if (options.CloseGameByAccount?.GetValueOrDefault(id) == true) return null;
        // An explicit null preserves "保持当前状态". Missing entries include pre-1.0.55 profiles.
        return options.RecoveryByAccount?.TryGetValue(id, out var policy) == true ? policy : DefaultRecovery;
    }

    internal void SaveDeparture(string accountId, bool enabled, Recovery? recovery)
    {
        var options = Current;
        var settings = options.CloseGameByAccount == null
            ? new Dictionary<string, bool>(StringComparer.Ordinal)
            : new Dictionary<string, bool>(options.CloseGameByAccount, StringComparer.Ordinal);
        if (enabled) settings[accountId] = true;
        else settings.Remove(accountId);
        var policies = new Dictionary<string, Recovery?>(options.RecoveryByAccount ?? [], StringComparer.Ordinal);
        if (enabled) policies.Remove(accountId);
        else policies[accountId] = recovery;
        Save(options with { CloseGameByAccount = settings, RecoveryByAccount = policies });
    }

    internal CoopLaunchSettings(string dataDirectory)
    {
        Queue = new(this);
        _path = Path.Combine(dataDirectory, "coop-wait-room", "launch-settings.json");
        try
        {
            using var file = File.OpenRead(_path);
            if (JsonSerializer.Deserialize<Options>(file) is { IsValid: true } saved)
                _current = saved;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ApplicationLog.Write("app", $"feature=coop_depart phase=read_launch_settings error={ex.GetType().Name}");
        }
    }

    internal void Save(Options options)
    {
        if (!options.IsValid) throw new ArgumentOutOfRangeException(nameof(options));
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, options);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            Volatile.Write(ref _current, options);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

internal sealed class CoopLaunchQueue(CoopLaunchSettings settings, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private long _lastDispatch = long.MinValue;

    internal bool IsCoolingDown => _turn.CurrentCount == 0 || Remaining(settings.Current) > TimeSpan.Zero;

    internal Task<IDisposable> WaitAsync(CancellationToken ct) => WaitAsync(ct, false);
    internal Task<IDisposable> WaitForGameAsync(CancellationToken ct) => WaitAsync(ct, true);

    private async Task<IDisposable> WaitAsync(CancellationToken ct, bool game)
    {
        ct.ThrowIfCancellationRequested();
        if (!settings.Current.Enabled) return NoDelay.Instance;

        await _turn.WaitAsync(ct).ConfigureAwait(false);
        bool waiting = true;
        try
        {
            while (settings.Current is { Enabled: true } current)
            {
                var remaining = Remaining(current);
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, _time, ct).ConfigureAwait(false);
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                Volatile.Write(ref _lastDispatch, _time.GetTimestamp());
                waiting = false;
                return new DispatchTurn(this, game);
            }

            return NoDelay.Instance;
        }
        finally { if (waiting) _turn.Release(); }
    }

    private TimeSpan Remaining(CoopLaunchSettings.Options options)
    {
        long previous = Volatile.Read(ref _lastDispatch);
        return !options.Enabled || previous == long.MinValue ? TimeSpan.Zero
            : TimeSpan.FromSeconds(options.Seconds) - _time.GetElapsedTime(previous);
    }

    private sealed class DispatchTurn(CoopLaunchQueue queue, bool game) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            if (game) Volatile.Write(ref queue._lastDispatch, queue._time.GetTimestamp());
            queue._turn.Release();
        }
    }

    private sealed class NoDelay : IDisposable
    {
        internal static readonly NoDelay Instance = new();
        public void Dispose() { }
    }
}
