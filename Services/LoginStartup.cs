using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// Only an explicitly marked Windows login may initiate unattended updates.
internal sealed class LoginStartup
{
    internal const string Login = "--autostart";
    internal const string Resume = "--autostart-resume";
    internal bool Waiting { get; private set; } = true;
    internal bool Resumed { get; }
    internal TimeSpan Timeout { get; }

    private LoginStartup(bool resumed, int seconds)
    {
        Resumed = resumed;
        Timeout = TimeSpan.FromSeconds(Math.Clamp(seconds, 3, 120));
    }

    internal static LoginStartup? Create(string[] args, bool enabled, int seconds)
    {
        if (!enabled) return null;
        bool resume = Array.Exists(args, x => string.Equals(x, Resume, StringComparison.OrdinalIgnoreCase));
        return resume || Array.Exists(args, x => string.Equals(x, Login, StringComparison.OrdinalIgnoreCase))
            ? new(resume, seconds) : null;
    }

    // Retry only transport failures. Authentication, invalid manifests, hashes, and local
    // installation failures must not be retried or routed through another update source.
    internal sealed class CandidateChangedException : Exception { }

    internal static bool Transient(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } code } => code is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests || (int)code is >= 500 and <= 599,
        HttpRequestException transport => transport.HttpRequestError is HttpRequestError.NameResolutionError
            or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded or HttpRequestError.Unknown,
        HttpIOException stream => stream.HttpRequestError is HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError,
        OperationCanceledException or TimeoutException or CandidateChangedException => true,
        _ => false
    };

    internal static bool RecheckCandidate(bool sameSource, bool sameChannel, bool stableUpgrade)
        => !sameSource || (!sameChannel && !stableUpgrade);

    private sealed class DownloadProgress(CancellationTokenSource deadline, TimeSpan timeout) : IProgress<double>
    {
        private double _highest;
        public void Report(double value)
        {
            // A retried download repeating the same prefix must not keep login waiting forever.
            if (!double.IsFinite(value) || value <= _highest || value > 1) return;
            _highest = value;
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
                var progress = new DownloadProgress(check, Timeout);
                int seconds = 1;
                while (true)
                {
                    check.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (await install(progress, check.Token).WaitAsync(check.Token)) return false;
                        break;
                    }
                    catch (Exception error) when (!check.IsCancellationRequested && Transient(error))
                    {
                        log("desktop-retry", error);
                        await Task.Delay(TimeSpan.FromSeconds(seconds), check.Token);
                        seconds = Math.Min(seconds * 2, 5);
                    }
                }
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
}

// One queue per app start, including old login tasks with no arguments.
// Native and legacy automatic submissions share it. Manual opens bypass it.
internal sealed class StartupRdpQueue(int spacingSeconds)
{
    // Only the DEV deployment launch skips automatic RDP. Keep the saved account selection intact.
    internal bool PausedForDevUpdate { get; private init; }

    internal static StartupRdpQueue ForLaunch(int spacingSeconds, bool devDeployment, string identity,
        string? executable, string[] args) => new(spacingSeconds)
    {
        PausedForDevUpdate = devDeployment &&
            string.Equals(identity, "SoulLink", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(executable, "SoulLink.exe", StringComparison.OrdinalIgnoreCase) &&
            !Array.Exists(args, arg => string.Equals(arg, LoginStartup.Login, StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(arg, LoginStartup.Resume, StringComparison.OrdinalIgnoreCase))
    };

    private readonly SemaphoreSlim _submit = new(1, 1);
    private readonly int _spacing = Math.Clamp(spacingSeconds, 0, 60) * 1000;
    private long? _last;

    internal async Task WaitForTurnAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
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
