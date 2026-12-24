using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace SoulLink.Services;

// Windows delivers low-level hooks to the installing thread. This dispatcher
// owns no windows. Only hook management may wait for it, never the reverse.
internal static class DesktopInputThread
{
    private static readonly Lazy<Task<Dispatcher>> Pump = new(Start);

    private static Task<Dispatcher> Start()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception e) { ready.TrySetException(e); }
        }) { IsBackground = true, Name = "SoulLink local input" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    internal static bool Run(Func<bool> work)
    {
        try
        {
            var pump = Pump.Value;
            if (!pump.Wait(1500)) return false;
            var dispatcher = pump.Result;
            if (dispatcher.HasShutdownStarted) return false;
            if (dispatcher.CheckAccess()) return work();
            var job = dispatcher.InvokeAsync(work, DispatcherPriority.Send);
            // Cancel an unstarted installation on timeout. An operation already
            // executing owns the hook and must report its outcome to the caller.
            if (!job.Task.Wait(1500) && job.Abort()) return false;
            return job.Task.GetAwaiter().GetResult();
        }
        catch (Exception) { return false; }
    }

    internal static void Remove(Action release)
    {
        if (!Pump.IsValueCreated || !Pump.Value.IsCompletedSuccessfully) return;
        var dispatcher = Pump.Value.Result;
        if (dispatcher.CheckAccess()) release();
        else if (!dispatcher.HasShutdownStarted)
            dispatcher.BeginInvoke(DispatcherPriority.Send, release);
    }
}

// Publish the owner and its timestamp together. Only a responsive UI can
// renew a grant. The input and watchdog threads are strictly readers.
internal sealed class InputSnapshot<T> where T : class
{
    internal const int ExpiryMs = 350;
    private sealed record Sample(T Value, long At);
    private Sample? _current;

    internal void Publish(T? value) =>
        Volatile.Write(ref _current, value == null ? null : new Sample(value, Environment.TickCount64));

    internal T? Last => Volatile.Read(ref _current)?.Value;
    internal T? Read() => Read(out _, out _);
    internal T? Read(out T? observed) => Read(out observed, out _);
    internal T? Read(out T? observed, out long age)
    {
        var sample = Volatile.Read(ref _current);
        observed = sample?.Value;
        age = sample == null ? 0 : Environment.TickCount64 - sample.At;
        return age <= ExpiryMs ? observed : null;
    }

    // Called only after rechecking the focused surface on the UI thread.
    // Motion can help sustain a live grant but must never revive a stale one.
    internal bool Touch(T owner)
    {
        var sample = Volatile.Read(ref _current);
        if (sample == null || !ReferenceEquals(sample.Value, owner)) return false;
        long now = Environment.TickCount64;
        long age = now - sample.At;
        if (age > ExpiryMs) return false;
        if (age >= TickHub.InputRefreshMs)
            Volatile.Write(ref _current, new Sample(owner, now));
        return true;
    }
}
