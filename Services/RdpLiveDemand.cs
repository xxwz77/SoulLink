using System;
using System.Collections.Concurrent;
using System.Threading;

namespace SoulLink.Services;

internal static class RdpLiveDemand
{
    private static readonly ConcurrentDictionary<(string AccountId, int SessionId), int> Viewers = new();

    internal static IDisposable Begin(string accountId, int sessionId)
    {
        var key = (accountId, sessionId);
        Viewers.AddOrUpdate(key, 1, static (_, count) => count + 1);
        return new Lease(key);
    }

    internal static bool HasViewers(string accountId, int sessionId) =>
        Viewers.TryGetValue((accountId, sessionId), out int count) && count > 0;

    private sealed class Lease((string AccountId, int SessionId) key) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            while (Viewers.TryGetValue(key, out int count))
            {
                if (count == 1)
                {
                    if (Viewers.TryRemove(new(key, count))) return;
                }
                else if (Viewers.TryUpdate(key, count - 1, count)) return;
            }
        }
    }
}
