using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace SoulLink.Services;

public static partial class TickHub
{
    private static VisualFrameSubscription[] _visualFrames = [];
    private static CancellationTokenSource? _visualPump;
    private static TimeSpan _visualInterval;

    // One on-demand cadence for decorative animation and viewport housekeeping.
    // A CompositionTarget.Rendering subscription would keep the compositor at
    // the display refresh rate even if callbacks skipped most of those frames.
    internal static IDisposable RegisterVisualFrames(int framesPerSecond, Action<TimeSpan> callback)
    {
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        dispatcher.VerifyAccess();
        var subscription = new VisualFrameSubscription(dispatcher, Math.Clamp(framesPerSecond, 1, 30), callback);
        _visualFrames = [.. _visualFrames, subscription];
        ScheduleVisualPump(dispatcher);
        return subscription;
    }

    private static void ScheduleVisualPump(Dispatcher dispatcher)
    {
        TimeSpan interval = TimeSpan.MaxValue;
        foreach (var subscription in _visualFrames)
            if (subscription.Interval < interval) interval = subscription.Interval;

        if (interval == _visualInterval) return;
        _visualInterval = interval;
        _visualPump?.Cancel();
        _visualPump?.Dispose();
        _visualPump = null;
        if (_visualFrames.Length == 0 || dispatcher.HasShutdownStarted) return;
        var pump = new CancellationTokenSource();
        _visualPump = pump;
        _ = PumpVisualFramesAsync(dispatcher, interval, pump.Token);
    }

    private static async Task PumpVisualFramesAsync(Dispatcher dispatcher, TimeSpan interval, CancellationToken token)
    {
        try
        {
            while (!dispatcher.HasShutdownStarted)
            {
                await Task.Delay(interval, token).ConfigureAwait(false);
                await dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    long now = Stopwatch.GetTimestamp();
                    foreach (var subscription in _visualFrames) subscription.Tick(now);
                }, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || dispatcher.HasShutdownStarted) { }
    }

    private sealed class VisualFrameSubscription(Dispatcher dispatcher, int framesPerSecond, Action<TimeSpan> callback)
        : IDisposable
    {
        internal TimeSpan Interval { get; } = TimeSpan.FromSeconds(1.0 / framesPerSecond);
        private long _previous = Stopwatch.GetTimestamp();
        private bool _disposed;

        internal void Tick(long now)
        {
            if (_disposed) return;
            var elapsed = Stopwatch.GetElapsedTime(_previous, now);
            if (elapsed < Interval - TimeSpan.FromMilliseconds(2)) return;
            _previous = now;
            try { callback(elapsed); }
            catch (Exception error) { App.AppendErrorLog("TickHub.VisualFrames", error); }
        }

        public void Dispose()
        {
            dispatcher.VerifyAccess();
            if (_disposed) return;
            _disposed = true;
            _visualFrames = Array.FindAll(_visualFrames, subscription => !ReferenceEquals(subscription, this));
            ScheduleVisualPump(dispatcher);
        }
    }
}
