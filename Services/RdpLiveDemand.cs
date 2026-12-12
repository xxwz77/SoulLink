using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class RdpLiveDemand
{
    private static readonly ConcurrentDictionary<(string AccountId, int SessionId), int> Viewers = new();
    private static readonly ConditionalWeakTable<RelayClient, Lazy<CaptureProbe>> CaptureProbes = new();

    internal static IDisposable Begin(string accountId, int sessionId)
    {
        var key = (accountId, sessionId);
        Viewers.AddOrUpdate(key, 1, static (_, count) => count + 1);
        return new Lease(key);
    }

    internal static bool HasViewers(string accountId, int sessionId) =>
        Viewers.TryGetValue((accountId, sessionId), out int count) && count > 0;

    internal static Task<(bool Watching, bool Recording)?> ReadCaptureAsync(RelayClient relay, int sessionId)
    {
        if (relay.SessionId != sessionId || !relay.IsConnected) return CaptureProbe.Unknown;
        return CaptureProbes.GetValue(relay, static relay => new(() => CreateCaptureProbe(relay))).Value.ReadAsync();
    }

    private static CaptureProbe CreateCaptureProbe(RelayClient relay)
    {
        CaptureIdentity? Identify() => relay.IsConnected && !relay.RetiringForEngineUpdate &&
            ReferenceEquals(RelayClient.FindBySession(relay.SessionId), relay)
            ? new(relay.AgentPid, relay.DeliverySessionLogon, relay.AccountId) : null;

        async Task<(bool Watching, bool Recording)?> ReadAsync()
        {
            var reply = await relay.RecordStatusAsync().ConfigureAwait(false);
            return reply is { Ok: true } && reply.SessionId == relay.SessionId ? ParseCapture(reply.Message) : null;
        }

        var probe = new CaptureProbe(TimeProvider.System, Identify, ReadAsync);
        // The relay owns the handler and the weak table does not extend either lifetime.
        relay.StateChanged += (_, _) => probe.Invalidate();
        return probe;
    }

    internal static (bool Watching, bool Recording)? ParseCapture(string status)
    {
        bool? watching = null;
        bool recording = false;
        var text = status.AsSpan();
        foreach (Range fieldRange in text.Split('|'))
        {
            var field = text[fieldRange];
            if (field.StartsWith("viewers=", StringComparison.Ordinal) &&
                int.TryParse(field["viewers=".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int count))
                watching = count > 0;
            else if (field.SequenceEqual("recording=1"))
                recording = true;
        }
        return watching is bool live ? (live, recording) : null;
    }

    internal readonly record struct CaptureIdentity(int ProcessId, long LogonTime, string? AccountId);

    internal sealed class CaptureProbe(TimeProvider clock, Func<CaptureIdentity?> identify,
        Func<Task<(bool Watching, bool Recording)?>> readAsync)
    {
        // Below a single tab's one-second refresh. Only nearby tabs share a completed sample.
        internal static readonly TimeSpan SampleLifetime = TimeSpan.FromMilliseconds(300);
        internal static readonly Task<(bool Watching, bool Recording)?> Unknown = Task.FromResult<(bool, bool)?>(null);
        private readonly object _gate = new();
        private CaptureIdentity? _identity;
        private TaskCompletionSource<(bool Watching, bool Recording)?>? _request;
        private long _sampleAt;

        internal Task<(bool Watching, bool Recording)?> ReadAsync()
        {
            TaskCompletionSource<(bool Watching, bool Recording)?> pending;
            CaptureIdentity identity;
            lock (_gate)
            {
                var current = identify();
                if (_identity != current)
                {
                    _identity = current;
                    _request = null;
                }
                if (current is not { } connected) return Unknown;
                identity = connected;
                if (_request is { } request && (!request.Task.IsCompleted || clock.GetElapsedTime(_sampleAt) < SampleLifetime))
                    return request.Task;
                pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _request = pending;
            }
            _ = CompleteAsync(identity, pending);
            return pending.Task;
        }

        internal void Invalidate()
        {
            lock (_gate)
            {
                _identity = null;
                _request = null;
            }
        }

        private async Task CompleteAsync(CaptureIdentity identity, TaskCompletionSource<(bool, bool)?> pending)
        {
            try
            {
                var sample = await readAsync().ConfigureAwait(false);
                lock (_gate)
                {
                    if (!ReferenceEquals(_request, pending) || identify() != identity) sample = null;
                    if (ReferenceEquals(_request, pending))
                    {
                        if (sample == null) _request = null;
                        else _sampleAt = clock.GetTimestamp();
                    }
                    pending.TrySetResult(sample);
                }
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_request, pending)) _request = null;
                    pending.TrySetException(error);
                }
            }
        }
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
