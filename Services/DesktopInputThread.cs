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

// Only the UI publishes. Readers never ask WPF for properties or wait on its
// dispatcher. Three missed refreshes invalidate the grant, including held capture.
internal sealed class InputSnapshot<T> where T : class
{
    internal const int RefreshHz = 10;
    internal const int ExpiryMs = 350;
    private T? _current;
    private long _updated;
    internal void Publish(T? value)
    {
        Volatile.Write(ref _current, value);
        Volatile.Write(ref _updated, Environment.TickCount64);
    }

    internal T? Read() => Read(out _);

    // On expiry revoke only the value that was examined, never a new owner
    // published by the UI in the meantime.
    internal T? Read(out T? observed)
    {
        observed = Volatile.Read(ref _current);
        long updated = Volatile.Read(ref _updated);
        return Environment.TickCount64 - updated <= ExpiryMs &&
            ReferenceEquals(observed, Volatile.Read(ref _current)) ? observed : null;
    }

    internal T? Last => Volatile.Read(ref _current);
}
