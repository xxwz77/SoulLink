using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Plugins.CoopDogfood;

// Announce dispatch before waiting for an in-flight exit. Only the same local account is serialized.
internal sealed class StandbyInterlock
{
    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    internal Slot For(string account) => _slots.GetOrAdd(account, _ => new());

    internal sealed class Slot
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private int _dispatches;
        private long _generation;
        internal long Generation => Interlocked.Read(ref _generation);
        internal bool Idle(long generation) => Volatile.Read(ref _dispatches) == 0 && generation == Generation;

        internal async Task<IDisposable> DispatchAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _dispatches);
            Interlocked.Increment(ref _generation);
            try { await _gate.WaitAsync(ct).ConfigureAwait(false); }
            catch { Interlocked.Decrement(ref _dispatches); throw; }
            return new Release(() => { Interlocked.Decrement(ref _dispatches); _gate.Release(); });
        }

        internal IDisposable? TryClose(long generation)
        {
            if (!Idle(generation) || !_gate.Wait(0)) return null;
            if (Idle(generation)) return new Release(() => _gate.Release());
            _gate.Release();
            return null;
        }

        private sealed class Release(Action finish) : IDisposable
        {
            private Action? _finish = finish;
            public void Dispose() => Interlocked.Exchange(ref _finish, null)?.Invoke();
        }
    }
}
