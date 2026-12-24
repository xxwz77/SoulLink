using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace SoulLink.Services;

public static partial class TickHub
{
    // One on-demand pulse per UI dispatcher. Input ownership must not depend on
    // which animations happen to be visible or how busy the input queue is.
    [ThreadStatic] private static InputRefresh[]? _inputRefreshes;
    [ThreadStatic] private static CancellationTokenSource? _inputPump;
    internal const int InputRefreshMs = 100;

    internal static IDisposable RegisterInputRefresh(Dispatcher dispatcher, Action refresh)
    {
        dispatcher.VerifyAccess();
        var item = new InputRefresh(dispatcher, refresh);
        _inputRefreshes = [.. _inputRefreshes ?? [], item];
        if (_inputPump == null)
        {
            _inputPump = new CancellationTokenSource();
            _ = PumpInputAsync(dispatcher, _inputPump.Token);
        }
        return item;
    }

    private static async Task PumpInputAsync(Dispatcher dispatcher, CancellationToken stop)
    {
        try
        {
            while (!dispatcher.HasShutdownStarted)
            {
                await Task.Delay(InputRefreshMs, stop).ConfigureAwait(false);
                // Post one small foreground check above Input. Wait for it to
                // complete: no backlog or renewal on behalf of a blocked UI.
                await dispatcher.InvokeAsync(() =>
                {
                    if (stop.IsCancellationRequested) return;
                    foreach (var item in _inputRefreshes ?? []) item.Refresh();
                }, DispatcherPriority.Render, stop).Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested || dispatcher.HasShutdownStarted) { }
    }

    private sealed class InputRefresh(Dispatcher dispatcher, Action action) : IDisposable
    {
        private bool _removed;

        internal void Refresh()
        {
            if (_removed) return;
            try { action(); }
            catch (Exception error) { App.AppendErrorLog("TickHub.Input", error); }
        }

        public void Dispose()
        {
            dispatcher.VerifyAccess();
            if (_removed) return;
            _removed = true;
            _inputRefreshes = Array.FindAll(_inputRefreshes!, sub => sub != this);
            if (_inputRefreshes.Length > 0) return;
            var pump = _inputPump;
            _inputPump = null;
            pump?.Cancel();
            pump?.Dispose();
        }
    }
}
