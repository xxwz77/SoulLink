using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// One login pass, shared by native and legacy automatic RDP submissions. Manual
// connections and delivery to sessions that are already online never wait here.
internal sealed class LoginStartup
{
    internal const string Login = "--autostart";
    internal const string Resume = "--autostart-resume";
    private readonly SemaphoreSlim _submit = new(1, 1);
    private readonly int _spacing;
    private long? _last;
    internal bool Waiting { get; private set; } = true;
    internal bool Resumed { get; }
    internal TimeSpan Timeout { get; }

    private LoginStartup(bool resumed, int seconds, int spacing)
    {
        Resumed = resumed;
        Timeout = TimeSpan.FromSeconds(Math.Clamp(seconds, 3, 120));
        _spacing = Math.Clamp(spacing, 0, 60) * 1000;
    }

    internal static LoginStartup? Create(string[] args, bool enabled, int seconds, int spacing)
    {
        if (!enabled) return null;
        bool resume = Array.Exists(args, x => string.Equals(x, Resume, StringComparison.OrdinalIgnoreCase));
        return resume || Array.Exists(args, x => string.Equals(x, Login, StringComparison.OrdinalIgnoreCase))
            ? new(resume, seconds, spacing) : null;
    }

    // Return false when the installer owns the restart or the application is exiting.
    private sealed class DownloadProgress(CancellationTokenSource deadline, TimeSpan timeout) : IProgress<double>
    {
        public void Report(double value)
        {
            try { deadline.CancelAfter(timeout); }
            catch (ObjectDisposedException) { } // Late callback after cancellation.
        }
    }

    internal async Task<bool> PrepareAsync(Func<IProgress<double>, CancellationToken, Task<bool>> install,
        Func<CancellationToken, Task> modules, Action<string, Exception> log, CancellationToken exit)
    {
        if (!Resumed && !exit.IsCancellationRequested)
        {
            using var check = CancellationTokenSource.CreateLinkedTokenSource(exit);
            check.CancelAfter(Timeout);
            try
            {
                if (await install(new DownloadProgress(check, Timeout), check.Token).WaitAsync(check.Token)) return false;
            }
            catch (Exception ex) { log("desktop", ex); }
        }
        if (exit.IsCancellationRequested) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(exit);
        budget.CancelAfter(Timeout);
        try { await modules(budget.Token).WaitAsync(budget.Token); }
        catch (Exception ex) { log("modules", ex); }
        if (exit.IsCancellationRequested) return false;
        Waiting = false;
        return true;
    }

    internal async Task WaitForTurnAsync(CancellationToken ct)
    {
        if (_spacing == 0) return;
        await _submit.WaitAsync(ct);
        try
        {
            if (_last is long last)
            {
                long remaining = _spacing - (Environment.TickCount64 - last);
                if (remaining > 0) await Task.Delay((int)remaining, ct);
            }
            ct.ThrowIfCancellationRequested();
            _last = Environment.TickCount64;
        }
        finally { _submit.Release(); }
    }
}
