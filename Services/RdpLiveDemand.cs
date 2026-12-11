using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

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

    internal static async Task<(bool Watching, bool Recording)?> ReadCaptureAsync(RelayClient relay, int sessionId)
    {
        var reply = await relay.RecordStatusAsync().ConfigureAwait(false);
        if (reply is not { Ok: true } || reply.SessionId != sessionId) return null;
        return ParseCapture(reply.Message);
    }

    internal static (bool Watching, bool Recording)? ParseCapture(string status)
    {
        bool? watching = null;
        bool recording = false;
        foreach (string field in status.Split('|'))
        {
            if (field.StartsWith("viewers=", StringComparison.Ordinal) &&
                int.TryParse(field.AsSpan("viewers=".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int count))
                watching = count > 0;
            else if (field == "recording=1")
                recording = true;
        }
        return watching is bool live ? (live, recording) : null;
    }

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
