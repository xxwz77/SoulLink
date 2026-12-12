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
        var subscription = new VisualFrameSubscription(dispatcher, Math.Clamp(framesPerSecond, 1, 60), callback);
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
            // Schedule against an absolute deadline. Waiting a full interval
            // after dispatch adds UI work and timer rounding to every frame.
            long next = Stopwatch.GetTimestamp();
            long period = (long)Math.Round(Stopwatch.Frequency * interval.TotalSeconds);
            var priority = interval <= TimeSpan.FromSeconds(1d / 30)
                ? DispatcherPriority.Render : DispatcherPriority.Background;
            while (!dispatcher.HasShutdownStarted)
            {
                long now = Stopwatch.GetTimestamp();
                next += period;
                if (next <= now) next = now + period;
                int wait = Math.Max(1, (int)Stopwatch.GetElapsedTime(now, next).TotalMilliseconds);
                await Task.Delay(wait, token).ConfigureAwait(false);
                await dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    long timestamp = Stopwatch.GetTimestamp();
                    foreach (var subscription in _visualFrames) subscription.Tick(timestamp);
                }, priority, token).Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || dispatcher.HasShutdownStarted) { }
    }

    private sealed class VisualFrameSubscription(Dispatcher dispatcher, int framesPerSecond, Action<TimeSpan> callback)
        : IDisposable
    {
        internal TimeSpan Interval { get; } = TimeSpan.FromSeconds(1.0 / framesPerSecond);
        private long _previous = Stopwatch.GetTimestamp();
        private TimeSpan _remainder;
        private bool _disposed;

        internal void Tick(long now)
        {
            if (_disposed) return;
            var elapsed = Stopwatch.GetElapsedTime(_previous, now);
            var due = elapsed + _remainder;
            if (due < Interval - TimeSpan.FromMilliseconds(2)) return;
            // Preserve fractional progress at mixed rates. Never replay
            // missed frames or emit a burst after a blocked UI thread.
            _remainder = due >= Interval * 2 ? TimeSpan.Zero : due - Interval;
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
