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
    internal sealed record Options(bool Enabled, int Seconds, Dictionary<string, bool>? CloseGameByAccount = null)
    {
        internal bool IsValid => Seconds is >= 1 and <= 30;
    }

    private readonly string _path;
    private Options _current = new(true, 10);
    internal Options Current => Volatile.Read(ref _current);
    internal bool CloseGameBeforeLaunch(string accountId) => Current.CloseGameByAccount?.GetValueOrDefault(accountId) == true;

    internal void SaveCloseGame(string accountId, bool enabled)
    {
        var options = Current;
        var settings = options.CloseGameByAccount == null
            ? new Dictionary<string, bool>(StringComparer.Ordinal)
            : new Dictionary<string, bool>(options.CloseGameByAccount, StringComparer.Ordinal);
        if (enabled) settings[accountId] = true;
        else settings.Remove(accountId);
        Save(options with { CloseGameByAccount = settings });
    }

    internal CoopLaunchSettings(string dataDirectory)
    {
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

    internal bool IsCoolingDown => Remaining(settings.Current) > TimeSpan.Zero;

    internal async Task<IDisposable> WaitAsync(CancellationToken ct)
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
                return new DispatchTurn(_turn);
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

    private sealed class DispatchTurn(SemaphoreSlim turn) : IDisposable
    {
        private SemaphoreSlim? _turn = turn;
        public void Dispose() => Interlocked.Exchange(ref _turn, null)?.Release();
    }

    private sealed class NoDelay : IDisposable
    {
        internal static readonly NoDelay Instance = new();
        public void Dispose() { }
    }
}
