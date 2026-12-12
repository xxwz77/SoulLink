#if WGC
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Relay;

// A pump owns its queue until the final native call returns. The caller can time out
// but must never race that call by destroying its resources on another thread.
internal sealed class WgcPump(Action cleanup)
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly object _gate = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _closing;
    internal bool Finished => _finished.Task.IsCompleted;
    internal bool Closing => _closing;

    internal void Start()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "SoulLinkWgcCapture" };
        try { thread.Start(); }
        catch
        {
            _closing = true;
            _queue.Dispose();
            _finished.SetResult();
            throw;
        }
    }

    internal void Invoke(Action action, TimeSpan timeout)
    {
        var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_closing) throw new ObjectDisposedException(nameof(WgcPump));
            _queue.Add(() =>
            {
                try
                {
                    if (_closing) throw new ObjectDisposedException(nameof(WgcPump));
                    action();
                    done.SetResult(null);
                }
                catch (Exception error) { done.SetResult(error); }
            });
        }
        if (!done.Task.Wait(timeout))
        {
            Close(TimeSpan.Zero);
            throw new TimeoutException($"WGC 泵线程执行超时（{timeout.TotalSeconds}s）");
        }
        if (done.Task.Result is { } error) throw error;
    }

    internal bool Close(TimeSpan timeout)
    {
        lock (_gate)
        {
            if (!_closing)
            {
                _closing = true;
                _queue.CompleteAdding();
            }
        }
        return _finished.Task.Wait(timeout);
    }

    private void Run()
    {
        try
        {
            foreach (var action in _queue.GetConsumingEnumerable()) action();
            cleanup();
        }
        catch (Exception error) { RelayAgent.LogQuiet("[capture] WGC 清理失败：" + error.GetType().Name); }
        finally
        {
            lock (_gate) _queue.Dispose();
            _finished.SetResult();
        }
    }
}

// Snapshot the pool epoch before checking a frame out. A concurrent Recreate or
// shutdown invalidates both stashed frames and checkouts that are still in flight.
internal sealed class WgcFrameSlot<T> where T : class, IDisposable
{
    private readonly object _gate = new();
    private T? _frame;
    private object? _owner;
    private long _epoch, _sequence;
    internal long Sequence { get { lock (_gate) return _sequence; } }

    internal void Reset(object? owner)
    {
        T? old;
        lock (_gate)
        {
            _epoch++;
            _owner = owner;
            old = _frame;
            _frame = null;
        }
        old?.Dispose();
    }

    internal bool TryBegin(object owner, out long epoch)
    {
        lock (_gate)
        {
            epoch = _epoch;
            return ReferenceEquals(_owner, owner);
        }
    }

    internal bool Publish(long epoch, T frame)
    {
        bool accepted;
        T? old;
        lock (_gate)
        {
            accepted = _owner != null && epoch == _epoch;
            old = accepted ? _frame : frame;
            if (accepted)
            {
                _frame = frame;
                _sequence++;
            }
        }
        old?.Dispose();
        return accepted;
    }

    internal T? Take()
    {
        lock (_gate)
        {
            var frame = _frame;
            _frame = null;
            return frame;
        }
    }
}
#endif
