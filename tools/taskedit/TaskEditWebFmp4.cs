using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.TaskEdit;

internal sealed partial class TaskEditServer
{
    private static async Task RelayWebFmp4Async(HttpListenerContext ctx, Stream source, WebAgentConnection agent,
        CancellationTokenSource deadline)
    {
        using var frames = new AgentAccessUnits(source);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        AccessUnit first;
        try { first = await frames.ReadAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            await WriteWebInputErrorAsync(ctx, 503, "等待可解码的 H.264 关键帧超时", "keyframe_unavailable").ConfigureAwait(false);
            return;
        }
        if (first == null)
        {
            await WriteWebInputErrorAsync(ctx, 503, "直播未收到可用的 H.264 关键帧", "keyframe_unavailable").ConfigureAwait(false);
            return;
        }

        var response = PrepareWebVideoResponse(ctx, "video/mp4");
        response.Headers["X-SoulLink-Codec"] = frames.Avc.Codec;
        using var requests = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        Task idrRequest = Task.CompletedTask;
        Task<AccessUnit> nextRead = null;
        try
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            using var abortOnTimeout = deadline.Token.Register(static state => AbortWebStream((HttpListenerResponse)state), response);
            using var output = response.OutputStream;
            await output.WriteAsync(FragmentedMp4.Initialization(frames.Avc), deadline.Token).ConfigureAwait(false);
            await output.FlushAsync(deadline.Token).ConfigureAwait(false);

            var fragment = new PendingFragment(output);
            AccessUnit pending = first;
            // v2 carries whole pictures without timestamps. Use arrival deltas while pictures are flowing.
            // A first picture or a quiet desktop must not wait for an unrelated future change to become visible.
            var clock = new H264ArrivalClock(0);
            long pendingPts = clock.GetPts(first.ReceivedAt);
            long lastIdrActivity = first.ReceivedAt;
            long lastArrival = first.ReceivedAt;
            bool sendImmediately = true;
            while (true)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                if (sendImmediately)
                {
                    fragment.Add(pending, (uint)clock.FrameStep);
                    await fragment.FlushAsync(deadline.Token).ConfigureAwait(false);
                    pending = null;
                }

                nextRead = frames.ReadAsync(requests.Token);
                if (pending != null && !nextRead.IsCompleted)
                {
                    var remaining = PendingFragment.MaxHold - Stopwatch.GetElapsedTime(fragment.FirstArrival ?? pending.ReceivedAt);
                    if (remaining > TimeSpan.Zero)
                    {
                        try { await nextRead.WaitAsync(remaining, deadline.Token).ConfigureAwait(false); }
                        catch (TimeoutException) { } // A timed-out upstream read itself is observed by the await below.
                    }
                    if (!nextRead.IsCompleted)
                    {
                        fragment.Add(pending, (uint)clock.FrameStep);
                        await fragment.FlushAsync(deadline.Token).ConfigureAwait(false);
                        pending = null;
                    }
                }
                AccessUnit next = await nextRead.ConfigureAwait(false);
                nextRead = null;
                if (next == null) break;
                long nextPts = clock.GetPts(next.ReceivedAt);
                if (pending != null)
                {
                    fragment.Add(pending, (uint)Math.Min(nextPts - pendingPts, FragmentedMp4.Timescale));
                    if (fragment.ShouldFlush(next)) await fragment.FlushAsync(deadline.Token).ConfigureAwait(false);
                }
                sendImmediately = next.Key || Stopwatch.GetElapsedTime(lastArrival, next.ReceivedAt) >= PendingFragment.MaxHold;
                lastArrival = next.ReceivedAt;
                pending = next;
                pendingPts = nextPts;

                // Give MSE regular random-access points even with an encoder configured for an infinite GOP.
                if (next.Key) lastIdrActivity = next.ReceivedAt;
                else if (idrRequest.IsCompleted && Stopwatch.GetElapsedTime(lastIdrActivity, next.ReceivedAt) >= TimeSpan.FromSeconds(2))
                {
                    lastIdrActivity = next.ReceivedAt;
                    idrRequest = agent.RequestIdrAsync(requests.Token);
                }
            }

            // Clean EOF and SPS/PPS replacement both finish the previous configuration and close this HTTP stream.
            if (pending != null) fragment.Add(pending, (uint)clock.FrameStep);
            if (fragment.FirstArrival.HasValue) await fragment.FlushAsync(deadline.Token).ConfigureAwait(false);
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpListenerException or
            OperationCanceledException or ObjectDisposedException)
        {
            AbortWebStream(response);
        }
        finally
        {
            await requests.CancelAsync().ConfigureAwait(false);
            if (nextRead != null)
            {
                // The pending read owns the pooled frame buffer until it completes.
                try { await nextRead.ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException) { }
            }
            await idrRequest.ConfigureAwait(false);
        }
    }

    private sealed record AccessUnit(byte[] Data, bool Key, long ReceivedAt);

    private sealed class AgentAccessUnits(Stream source) : IDisposable
    {
        private readonly byte[] _prefix = new byte[4];
        private byte[] _buffer;
        internal readonly AvcAccessUnit Avc = new();

        internal async Task<AccessUnit> ReadAsync(CancellationToken ct)
        {
            while (true)
            {
                int count = await source.ReadAtLeastAsync(_prefix, _prefix.Length, false, ct).ConfigureAwait(false);
                if (count == 0) return null;
                int length = BinaryPrimitives.ReadInt32BigEndian(_prefix);
                if (count != _prefix.Length || length is <= 0 or > AvcAccessUnit.MaxBytes)
                    throw new InvalidDataException("Invalid Agent frame size.");
                if (_buffer == null || _buffer.Length < length)
                {
                    Dispose();
                    _buffer = ArrayPool<byte>.Shared.Rent(length);
                }
                await source.ReadExactlyAsync(_buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                long arrival = Stopwatch.GetTimestamp();
                byte[] sample = Avc.Convert(_buffer.AsSpan(0, length), out bool key);
                if (sample != null) return new AccessUnit(sample, key, arrival);
                if (Avc.ConfigurationChanged) return null;
            }
        }

        public void Dispose()
        {
            if (_buffer == null) return;
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = null;
        }
    }

    private sealed class PendingFragment(Stream output)
    {
        internal static readonly TimeSpan MaxHold = TimeSpan.FromMilliseconds(40);
        private const int MaxSamples = 64;
        private readonly List<FragmentedMp4.Sample> _samples = new();
        internal long? FirstArrival { get; private set; }
        private int _bytes;
        private uint _duration, _sequence = 1;
        private ulong _decodeTime;

        internal void Add(AccessUnit sample, uint duration)
        {
            FirstArrival ??= sample.ReceivedAt;
            _samples.Add(new FragmentedMp4.Sample(sample.Data, duration, sample.Key));
            _bytes += sample.Data.Length;
            _duration += duration;
        }

        internal bool ShouldFlush(AccessUnit next) => next.Key || Stopwatch.GetElapsedTime(FirstArrival.Value, next.ReceivedAt) >= MaxHold ||
            _bytes + next.Data.Length > AvcAccessUnit.MaxBytes || _samples.Count >= MaxSamples;

        internal async Task FlushAsync(CancellationToken ct)
        {
            byte[] header = FragmentedMp4.FragmentHeader(_sequence++, _decodeTime, _samples, _bytes);
            await output.WriteAsync(header, ct).ConfigureAwait(false);
            foreach (var sample in _samples) await output.WriteAsync(sample.Data, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
            _decodeTime += _duration;
            _samples.Clear();
            FirstArrival = null;
            _duration = 0;
            _bytes = 0;
        }
    }
}
