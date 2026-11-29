using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.TaskEdit;

/// <summary>Shares one loopback Agent subscription and a bounded live playlist across viewers.</summary>
internal sealed class HlsStreamSession : IDisposable
{
    private const int ClockRate = 90_000;
    private const int TargetDuration = 3;
    private const int SegmentTarget = ClockRate * 7 / 4;
    // RFC 8216 permits a segment duration that rounds down to the target duration.
    private const int SegmentLimit = ClockRate * TargetDuration + ClockRate / 3;
    private const int PlaylistWindow = ClockRate * TargetDuration * 3;
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private const int MaxSegmentFrames = 512;
    private const int MaxSegmentPayloadBytes = 12 * 1024 * 1024;
    private const int MaxCachedBytes = 64 * 1024 * 1024;
    private const int MaxCachedSegments = 32;
    private const int MaxViewers = 128;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DemandWindow = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan AgentInfoTimeout = TimeSpan.FromSeconds(2);
    // The Agent can legitimately wait for its cold-start IDR for up to 25 seconds.
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(28);
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan PublicationTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IdrInterval = TimeSpan.FromMilliseconds(1750);
    private static readonly long SequenceEpoch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static readonly long SequenceClock = Stopwatch.GetTimestamp();
    private readonly object _gate = new();
    private readonly WebAgentConnection _agent;
    private readonly string _account;
    private readonly string _segmentPrefix = "segment-" + Guid.NewGuid().ToString("N") + "-";
    private readonly CancellationTokenSource _lifetime;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Segment> _segments = new();
    private readonly Dictionary<string, long> _viewers = new(StringComparer.Ordinal);
    private long _anonymousExpiresAt;
    private long _nextSequence = SequenceEpoch + (long)Stopwatch.GetElapsedTime(SequenceClock).TotalMilliseconds;
    private long _lastAccess = Stopwatch.GetTimestamp();
    private Task _cancelling = Task.CompletedTask;
    private bool _active = true;
    private int _cachedBytes;
    private long _discontinuities;
    private string _playlist;

    internal HlsStreamSession(int agentPort, string account, string agentToken, CancellationToken shutdown)
    {
        if (agentPort < 1 || agentPort > 65535) throw new ArgumentOutOfRangeException(nameof(agentPort));
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        _agent = new WebAgentConnection(agentPort, agentToken);
        _account = account;
        // A replacement uses the same playlist URL but starts a fresh transport timeline.
        _discontinuities = _nextSequence;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        _lifetime.CancelAfter(AgentInfoTimeout + HeaderTimeout + PublicationTimeout);
        _ = ProduceAsync(_lifetime.Token);
    }

    internal bool IsActive
    {
        get { lock (_gate) return _active && !_lifetime.IsCancellationRequested; }
    }

    internal string RegisterViewer()
    {
        lock (_gate)
        {
            if (!_active || _lifetime.IsCancellationRequested) return null;
            long now = Environment.TickCount64;
            RemoveExpiredViewers(now);
            if (_viewers.Count >= MaxViewers) return null;
            string id = Guid.NewGuid().ToString("N");
            _viewers.Add(id, ViewerExpiry(now));
            return id;
        }
    }

    internal void CloseViewer(string viewer)
    {
        lock (_gate)
        {
            if (!_active || !_viewers.Remove(viewer)) return;
            long now = Environment.TickCount64;
            RemoveExpiredViewers(now);
            if (_viewers.Count == 0 && _anonymousExpiresAt <= now)
                Dispose();
        }
    }

    private void RemoveExpiredViewers(long now)
    {
        foreach (var viewer in _viewers)
            if (viewer.Value <= now) _viewers.Remove(viewer.Key);
    }

    private long ViewerExpiry(long now) => now + (long)(_playlist == null
        ? (AgentInfoTimeout + HeaderTimeout + PublicationTimeout).TotalMilliseconds
        : IdleTimeout.TotalMilliseconds);

    internal async Task<string> GetPlaylistAsync(string viewer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!Touch(viewer)) return null;
            if (_playlist != null) return _playlist;
        }

        await _ready.Task.WaitAsync(ct).ConfigureAwait(false);
        lock (_gate) return Touch(viewer) ? _playlist : null;
    }

    internal byte[] GetSegment(string name, string viewer)
    {
        lock (_gate)
        {
            foreach (Segment segment in _segments)
            {
                if (string.Equals(name, segment.Name, StringComparison.Ordinal))
                    return Touch(viewer) ? segment.Bytes : null;
            }
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_active) return;
            EndSession();
            _cancelling = _lifetime.CancelAsync();
        }
    }

    // Call with _gate held so touches and shutdown cannot rearm a disposed timer.
    private bool Touch(string viewer)
    {
        if (!_active || _lifetime.IsCancellationRequested) return false;
        long now = Environment.TickCount64;
        if (viewer == null) _anonymousExpiresAt = ViewerExpiry(now);
        else
        {
            if (!_viewers.TryGetValue(viewer, out long expiresAt) || expiresAt <= now) return false;
            _viewers[viewer] = ViewerExpiry(now);
        }
        Volatile.Write(ref _lastAccess, Stopwatch.GetTimestamp());
        if (_playlist != null) _lifetime.CancelAfter(IdleTimeout);
        return true;
    }

    private void EndSession()
    {
        _active = false;
        _playlist = null;
        _segments.Clear();
        _viewers.Clear();
        _cachedBytes = 0;
        _ready.TrySetResult();
    }

    private async Task ProduceAsync(CancellationToken ct)
    {
        using var requests = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task idrRequest = Task.CompletedTask;
        try
        {
            using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readDeadline.CancelAfter(AgentInfoTimeout);
            if (!await _agent.MatchesAccountAsync(_account, requireFramedStream: true, readDeadline.Token)
                .ConfigureAwait(false)) return;
            readDeadline.CancelAfter(HeaderTimeout);
            using var request = _agent.CreateRequest(HttpMethod.Get, "stream?v=2");
            using var response = await WebAgentConnection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                readDeadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "video/h264", StringComparison.OrdinalIgnoreCase)) return;

            using var source = await response.Content.ReadAsStreamAsync(readDeadline.Token).ConfigureAwait(false);
            var sizeBuffer = new byte[4];
            var clock = new FrameClock();
            var annexB = new AnnexB();
            HlsTransportStream muxer = null;
            byte[] segmentSps = null, segmentPps = null;
            long segmentStart = 0, lastPts = 0;
            int segmentFrames = 0, segmentPayloadBytes = 0;
            bool discontinuity = true, published = false;
            long lastPublication = Stopwatch.GetTimestamp();
            long lastIdrRequest = lastPublication;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                TimeSpan remaining = PublicationTimeout - Stopwatch.GetElapsedTime(lastPublication);
                if (remaining <= TimeSpan.Zero) return;
                readDeadline.CancelAfter(remaining < FrameTimeout ? remaining : FrameTimeout);
                await source.ReadExactlyAsync(sizeBuffer, readDeadline.Token).ConfigureAwait(false);
                int size = BinaryPrimitives.ReadInt32BigEndian(sizeBuffer);
                if (size <= 0 || size > MaxFrameBytes) return;
                var bytes = GC.AllocateUninitializedArray<byte>(size);
                await source.ReadExactlyAsync(bytes, readDeadline.Token).ConfigureAwait(false);
                readDeadline.CancelAfter(Timeout.InfiniteTimeSpan);

                long now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(lastPublication, now) >= PublicationTimeout) return;
                FrameInfo frame = annexB.Inspect(bytes);
                if (frame.HasVideo)
                {
                    long pts = clock.GetPts(now);
                    bool canStart = frame.Idr && annexB.Sps != null && annexB.Pps != null;
                    bool changed = muxer != null &&
                        (segmentSps != annexB.Sps || segmentPps != annexB.Pps);
                    long elapsed = pts - segmentStart;
                    bool cut = canStart && elapsed >= SegmentTarget;
                    bool limit = elapsed > SegmentLimit || segmentFrames >= MaxSegmentFrames ||
                        segmentPayloadBytes + size > MaxSegmentPayloadBytes || changed;
                    if (muxer != null && (cut || limit))
                    {
                        bool adjacent = canStart && elapsed <= SegmentLimit;
                        long duration = adjacent
                            ? elapsed
                            : Math.Min(SegmentLimit, lastPts + clock.FrameStep - segmentStart);
                        Publish(muxer.Finish(), duration, discontinuity, now);
                        lastPublication = now;
                        published = true;
                        discontinuity = !adjacent || changed;
                        muxer = discontinuity ? null : new HlsTransportStream(muxer);
                        segmentFrames = 0;
                        segmentPayloadBytes = 0;
                    }

                    if (canStart && segmentFrames == 0)
                    {
                        muxer ??= new HlsTransportStream();
                        segmentStart = pts;
                        segmentSps = annexB.Sps;
                        segmentPps = annexB.Pps;
                        bytes = annexB.WithParameterSets(bytes, frame);
                    }
                    if (muxer != null)
                    {
                        muxer.WriteFrame(bytes, pts, frame.Idr);
                        segmentFrames++;
                        segmentPayloadBytes += bytes.Length;
                        lastPts = pts;
                    }
                }

                // The first Agent subscription already requests an IDR. Ask again once a
                // segment approaches its cut point, and only while playback requests are recent.
                if ((muxer == null || lastPts - segmentStart >= SegmentTarget) && idrRequest.IsCompleted &&
                    Stopwatch.GetElapsedTime(lastIdrRequest, now) >= IdrInterval &&
                    (!published || Stopwatch.GetElapsedTime(Volatile.Read(ref _lastAccess), now) < DemandWindow))
                {
                    lastIdrRequest = now;
                    idrRequest = RequestIdrAsync(requests.Token);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (HttpRequestException) { }
        catch (FormatException) { }
        catch (JsonException) { }
        finally
        {
            Task cancelling;
            lock (_gate)
            {
                EndSession();
                cancelling = _cancelling;
            }
            await requests.CancelAsync().ConfigureAwait(false);
            await idrRequest.ConfigureAwait(false);
            await cancelling.ConfigureAwait(false);
            _lifetime.Dispose();
        }
    }

    private async Task RequestIdrAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var request = _agent.CreateRequest(HttpMethod.Post, "api/idr");
            using var response = await WebAgentConnection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (HttpRequestException) { }
    }

    private void Publish(byte[] bytes, long duration, bool discontinuity, long now)
    {
        lock (_gate)
        {
            if (!_active || _lifetime.IsCancellationRequested) return;
            if (_playlist == null) _lifetime.CancelAfter(IdleTimeout);

            long sequence = _nextSequence++;
            string name = _segmentPrefix + sequence.ToString(CultureInfo.InvariantCulture) + ".ts";
            _segments.Add(new Segment(sequence, name, duration, bytes, now, discontinuity, _discontinuities));
            _cachedBytes += bytes.Length;
            if (discontinuity) _discontinuities++;
            while (_segments.Count > MaxCachedSegments || _cachedBytes > MaxCachedBytes ||
                Stopwatch.GetElapsedTime(_segments[0].PublishedAt, now) > CacheLifetime)
            {
                _cachedBytes -= _segments[0].Bytes.Length;
                _segments.RemoveAt(0);
            }

            long window = 0;
            int first = _segments.Count;
            while (first > 0 && window < PlaylistWindow)
            {
                window += _segments[--first].Duration;
            }

            var playlist = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-INDEPENDENT-SEGMENTS\n");
            playlist.Append("#EXT-X-TARGETDURATION:").Append(TargetDuration).Append('\n');
            playlist.Append("#EXT-X-MEDIA-SEQUENCE:").Append(_segments[first].Sequence).Append('\n');
            playlist.Append("#EXT-X-DISCONTINUITY-SEQUENCE:").Append(_segments[first].PriorDiscontinuities).Append('\n');
            for (int i = first; i < _segments.Count; i++)
            {
                Segment segment = _segments[i];
                if (segment.Discontinuity) playlist.Append("#EXT-X-DISCONTINUITY\n");
                playlist.Append("#EXTINF:").Append((segment.Duration / (double)ClockRate).ToString("0.00000", CultureInfo.InvariantCulture));
                playlist.Append(",\n").Append(segment.Name).Append('\n');
            }
            _playlist = playlist.ToString();
            _ready.TrySetResult();
        }
    }

    private sealed record Segment(long Sequence, string Name, long Duration, byte[] Bytes,
        long PublishedAt, bool Discontinuity, long PriorDiscontinuities);

    private sealed class FrameClock
    {
        private const int InitialPts = ClockRate / 10;
        private long _origin;
        private long _lastArrival;
        private long _lastPts = InitialPts;
        internal long FrameStep { get; private set; } = ClockRate / 30;

        internal long GetPts(long now)
        {
            if (_origin == 0)
            {
                _origin = now;
                _lastArrival = InitialPts;
                return _lastPts;
            }

            long arrival = InitialPts + (long)(Stopwatch.GetElapsedTime(_origin, now).TotalSeconds * ClockRate);
            long delta = arrival - _lastArrival;
            _lastArrival = arrival;
            if (delta >= ClockRate / 120 && delta <= ClockRate / 5)
                FrameStep += (delta - FrameStep) / 8;

            // The upstream supplies no timestamps. Spread queued frames using the recent cadence,
            // without letting a burst move the transport clock far ahead of the monotonic clock.
            long spaced = delta < FrameStep / 2 ? _lastPts + FrameStep : arrival;
            _lastPts = Math.Max(_lastPts + 1, Math.Min(spaced, arrival + ClockRate / 15));
            return _lastPts;
        }
    }

    private readonly record struct FrameInfo(bool HasVideo, bool Idr, bool HasParameterSets, int AudEnd);

    private sealed class AnnexB
    {
        private const int MaxParameterSetBytes = 16 * 1024;
        internal byte[] Sps { get; private set; }
        internal byte[] Pps { get; private set; }

        internal FrameInfo Inspect(ReadOnlySpan<byte> data)
        {
            bool hasVideo = false, idr = false, spsBeforeVideo = false, ppsAfterSps = false;
            int audEnd = 0;
            bool firstNal = true;
            FindStart(data, 0, out int payload);
            while (payload < data.Length)
            {
                int next = FindStart(data, payload + 1, out int nextPayload);
                int type = data[payload] & 31;
                if (type is >= 1 and <= 5)
                {
                    idr |= type == 5;
                    hasVideo = true;
                }
                else if (type == 7)
                {
                    Sps = ReadParameterSet(data[payload..next], Sps);
                    spsBeforeVideo |= !hasVideo && Sps != null;
                }
                else if (type == 8)
                {
                    Pps = ReadParameterSet(data[payload..next], Pps);
                    ppsAfterSps |= !hasVideo && spsBeforeVideo && Pps != null;
                }
                else if (type == 9 && firstNal) audEnd = next;
                firstNal = false;
                payload = nextPayload;
            }
            return new FrameInfo(hasVideo, idr, ppsAfterSps, audEnd);
        }

        internal byte[] WithParameterSets(byte[] bytes, FrameInfo frame)
        {
            if (frame.HasParameterSets) return bytes;
            byte[] result = GC.AllocateUninitializedArray<byte>(Sps.Length + Pps.Length + bytes.Length);
            bytes.AsSpan(0, frame.AudEnd).CopyTo(result);
            Sps.CopyTo(result, frame.AudEnd);
            Pps.CopyTo(result, frame.AudEnd + Sps.Length);
            bytes.AsSpan(frame.AudEnd).CopyTo(result.AsSpan(frame.AudEnd + Sps.Length + Pps.Length));
            return result;
        }

        private static byte[] ReadParameterSet(ReadOnlySpan<byte> nal, byte[] previous)
        {
            while (nal.Length > 1 && nal[^1] == 0) nal = nal[..^1];
            if (nal.Length <= 1 || nal.Length > MaxParameterSetBytes) return null;
            if (previous != null && nal.SequenceEqual(previous.AsSpan(4))) return previous;
            var result = new byte[nal.Length + 4];
            result[3] = 1;
            nal.CopyTo(result.AsSpan(4));
            return result;
        }

        private static int FindStart(ReadOnlySpan<byte> data, int offset, out int payload)
        {
            int prefix = data[offset..].IndexOf("\0\0\u0001"u8);
            if (prefix < 0) return payload = data.Length;
            prefix += offset;
            payload = prefix + 3;
            return prefix > offset && data[prefix - 1] == 0 ? prefix - 1 : prefix;
        }
    }
}
