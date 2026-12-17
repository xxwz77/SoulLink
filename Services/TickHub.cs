using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Threading;

namespace SoulLink.Services
{
    /// <summary>共用一个线程池时钟。界面忙时合并刷新，后台订阅继续调度。</summary>
    public static partial class TickHub
    {
        private sealed class Sub(string name, int every, Action callback, bool background) : IDisposable
        {
            public readonly bool Background = background;
            public long Next = Ticks + every;
            public bool Due;
            public bool Removed;
            private int _running;

            public void Schedule(long now)
            {
                // 跳过休眠或线程池拥塞期间错过的周期，恢复时只执行一次。
                long period = every;
                Next += ((now - Next) / period + 1) * period;
                if (!Background) { Due = true; return; }
                if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
                if (!ThreadPool.UnsafeQueueUserWorkItem(static sub => sub.Invoke(), this, preferLocal: false))
                    Volatile.Write(ref _running, 0);
            }

            public void Invoke()
            {
                try
                {
                    if (!Volatile.Read(ref Removed)) callback();
                }
                catch (Exception ex)
                {
                    try { App.AppendErrorLog("TickHub: 订阅者异常 " + name, ex); }
                    catch { }
                }
                finally { Volatile.Write(ref _running, 0); }
            }

            public void Dispose()
            {
                lock (Gate)
                {
                    if (Removed) return;
                    Volatile.Write(ref Removed, true);
                    Subs.Remove(this);
                    if (Subs.Count == 0) StopClock();
                }
            }
        }

        private static readonly Lock Gate = new();
        private static readonly List<Sub> Subs = new();
        private static Timer? _timer;
        private static Dispatcher? _dispatcher;
        private static object? _generation;
        private static bool _uiQueued;
        private static long _ticks;
        private static long _origin;

        public static long Ticks => Interlocked.Read(ref _ticks);
        public static int SubscriberCount { get { lock (Gate) return Subs.Count; } }

        /// <summary>在应用的 Dispatcher 执行。仅用于需要界面线程的工作。</summary>
        public static IDisposable Register(string name, int everySeconds, Action callback) =>
            Subscribe(name, everySeconds, callback, false);

        /// <summary>计时和回调均在线程池执行。同一订阅不重入，不依赖界面消息循环。</summary>
        public static IDisposable RegisterBackground(string name, int everySeconds, Action callback) =>
            Subscribe(name, everySeconds, callback, true);

        private static IDisposable Subscribe(string name, int everySeconds, Action callback, bool background)
        {
            ArgumentNullException.ThrowIfNull(callback);
            lock (Gate)
            {
                var sub = new Sub(name, Math.Max(1, everySeconds), callback, background);
                if (!background) _dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (_timer == null)
                {
                    // Do not retain the first subscriber's ExecutionContext across module updates.
                    _generation = new object();
                    _origin = Environment.TickCount64 - _ticks * 1000;
                    using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                    _timer = new Timer(Pulse, _generation, 1000, 1000);
                }
                Subs.Add(sub);
                return sub;
            }
        }

        private static void Pulse(object? generation) =>
            Advance(generation, (Environment.TickCount64 - Volatile.Read(ref _origin) + 500) / 1000);

        private static void Advance(object? generation, long now)
        {
            Dispatcher? dispatcher;
            lock (Gate)
            {
                if (generation != _generation || _timer == null) return;
                if (now <= _ticks) return;
                Interlocked.Exchange(ref _ticks, now);
                bool uiDue = false;
                foreach (var sub in Subs)
                {
                    if (now >= sub.Next) sub.Schedule(now);
                    uiDue |= sub.Due;
                }
                dispatcher = _dispatcher;
                if (!uiDue || _uiQueued || dispatcher == null || dispatcher.HasShutdownStarted) return;
                _uiQueued = true;
            }
            try { dispatcher.InvokeAsync(() => Pump(generation), DispatcherPriority.Background); }
            catch (InvalidOperationException) when (dispatcher.HasShutdownStarted)
            {
                lock (Gate) if (generation == _generation) _uiQueued = false;
            }
        }

        private static void Pump(object? generation)
        {
            Sub[] ready;
            lock (Gate)
            {
                if (generation != _generation) return;
                ready = Subs.FindAll(static sub => sub.Due).ToArray();
                foreach (var sub in ready) sub.Due = false;
            }
            try
            {
                foreach (var sub in ready) sub.Invoke();
            }
            finally
            {
                lock (Gate) if (generation == _generation) _uiQueued = false;
            }
        }

        private static void StopClock()
        {
            _timer?.Dispose();
            _timer = null;
            _dispatcher = null;
            _generation = null;
            _uiQueued = false;
        }

        public static void Stop()
        {
            lock (Gate)
            {
                StopClock();
                foreach (var sub in Subs) Volatile.Write(ref sub.Removed, true);
                Subs.Clear();
            }
        }
    }
}
