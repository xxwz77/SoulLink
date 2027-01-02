using System;
using System.Threading;

namespace SoulLink.Services;

// One instance per verified stream. The receiver and WPF only publish counters.
// The existing connection lifecycle samples them without touching either queue.
internal sealed class NativeCpuTransportHealth(long started, TimeSpan pollTimeout, TimeSpan paintWarning)
{
    internal enum Notice { None, Sample, PaintDelayed, PaintResumed, PollStalled, SessionDisconnected }
    internal static bool MonitorsPolls(TimeSpan timeout) => timeout >= TimeSpan.FromSeconds(5);
    private readonly long _pollLimit = MonitorsPolls(pollTimeout) ? (long)pollTimeout.TotalMilliseconds : 0;
    private readonly long _paintLimit = paintWarning >= TimeSpan.FromSeconds(1) ? (long)paintWarning.TotalMilliseconds : 0;
    private long _lastPoll = started, _lastPdu = -1, _lastDecode = -1, _lastFrame = -1, _lastPaint = -1;
    private long _pdus, _surface, _posted, _painted;
    private int _drawing;

    // Surface revisions can jump; count actual stages instead of inferring FPS
    // from revision deltas. No pixel data or input contents are retained.
    private struct PendingFrame { internal long Revision, Start; }
    private readonly PendingFrame[] _pending = new PendingFrame[16];
    private readonly long _started = started;
    private long _frames, _posts, _writes, _commits, _timed, _queueUs, _late, _writeUs;

    internal void BeginPost(long revision, long timestamp)
    {
        if (revision <= 0) return;
        ref var sample = ref _pending[(int)(revision & 15)];
        Volatile.Write(ref sample.Revision, 0);
        Volatile.Write(ref sample.Start, timestamp);
        Volatile.Write(ref sample.Revision, revision);
        Interlocked.Increment(ref _frames);
    }

    internal void Blit(long microseconds)
    {
        Interlocked.Add(ref _writeUs, microseconds);
        Interlocked.Increment(ref _writes);
    }

    // Only accessed by the connection lifecycle, never on a WPF callback.
    private long _previousCheck = started, _previousSample = started, _previousPoll = started;
    private long _stoppedSince = started, _previousPaint, _waitingSince = -1;
    private bool _delayed, _disconnected;

    internal void SetDrawing(bool enabled) => Volatile.Write(ref _drawing, enabled ? 1 : 0);

    internal void Poll(long now, long acceptedPdus, long surface)
    {
        if (acceptedPdus > 0)
        {
            Volatile.Write(ref _pdus, acceptedPdus);
            Volatile.Write(ref _lastPdu, now);
        }
        if (surface > _surface)
        {
            Volatile.Write(ref _surface, surface);
            Volatile.Write(ref _lastDecode, now);
        }
        Volatile.Write(ref _lastPoll, now);
    }

    internal void Posted(long now, long revision)
    {
        Volatile.Write(ref _lastFrame, now);
        Volatile.Write(ref _posted, revision);
        Interlocked.Increment(ref _posts);
    }

    internal void Painted(long now, long revision) =>
        Painted(now, revision, System.Diagnostics.Stopwatch.GetTimestamp());

    internal void Painted(long now, long revision, long timestamp)
    {
        Volatile.Write(ref _lastPaint, now);
        Volatile.Write(ref _painted, revision);
        Interlocked.Increment(ref _commits);
        if (revision <= 0) return;
        ref var sample = ref _pending[(int)(revision & 15)];
        if (Volatile.Read(ref sample.Revision) != revision) return;
        long start = Volatile.Read(ref sample.Start);
        // If a newer frame took this slot, omit the sample. Never attribute
        // its timing to an older frame that the WPF thread just committed.
        if (Interlocked.CompareExchange(ref sample.Revision, 0, revision) != revision || timestamp < start) return;
        long us = System.Diagnostics.Stopwatch.GetElapsedTime(start, timestamp).Ticks / 10;
        Interlocked.Add(ref _queueUs, us);
        if (us >= 50_000) Interlocked.Increment(ref _late);
        Interlocked.Increment(ref _timed);
    }

    internal Notice Check(long now, bool confirmedDisconnected)
    {
        // A suspended PC or a delayed lifecycle tick cannot supply continuous
        // evidence of a stalled poll. Start a new observation window on resume.
        bool gap = now - _previousCheck > 3000;
        _previousCheck = now;
        if (!gap && confirmedDisconnected && _disconnected) return Notice.SessionDisconnected;
        _disconnected = confirmedDisconnected;
        long poll = Volatile.Read(ref _lastPoll);
        if (gap || poll != _previousPoll) _stoppedSince = now;
        _previousPoll = poll;
        if (_pollLimit > 0 && now - _stoppedSince >= _pollLimit && poll == Volatile.Read(ref _lastPoll))
            return Notice.PollStalled;

        long painted = Volatile.Read(ref _painted);
        bool pending = Volatile.Read(ref _drawing) != 0 && Volatile.Read(ref _posted) > painted;
        if (!pending || gap || painted != _previousPaint) _waitingSince = -1;
        _previousPaint = painted;
        if (pending && _waitingSince < 0) _waitingSince = now;
        bool delayed = _paintLimit > 0 && _waitingSince >= 0 && now - _waitingSince >= _paintLimit;
        if (_delayed != delayed)
        {
            _delayed = delayed;
            if (delayed) return Notice.PaintDelayed;
            if (!gap && Volatile.Read(ref _drawing) != 0) return Notice.PaintResumed;
        }
        if (!gap && now - _previousSample < 60_000) return Notice.None;
        _previousSample = now;
        return Notice.Sample;
    }

    internal string Describe(long now)
    {
        long Age(ref long field)
        {
            long value = Volatile.Read(ref field);
            return value < 0 ? -1 : Math.Max(0, now - value);
        }
        return $"poll_age_ms={Age(ref _lastPoll)} pdu_age_ms={Age(ref _lastPdu)} decode_age_ms={Age(ref _lastDecode)} " +
            $"submit_age_ms={Age(ref _lastFrame)} paint_age_ms={Age(ref _lastPaint)} pdus={Volatile.Read(ref _pdus)} " +
            $"surface={Volatile.Read(ref _surface)} submitted={Volatile.Read(ref _posted)} painted={Volatile.Read(ref _painted)} draw={Volatile.Read(ref _drawing)} " +
            $"elapsed_ms={Math.Max(0,now-_started)} frames={Volatile.Read(ref _frames)} posts={Volatile.Read(ref _posts)} " +
            $"commits={Volatile.Read(ref _commits)} paired={Volatile.Read(ref _timed)} post_to_commit_us_sum={Volatile.Read(ref _queueUs)} " +
            $"post_to_commit_ge50ms={Volatile.Read(ref _late)} writes={Volatile.Read(ref _writes)} write_us_sum={Volatile.Read(ref _writeUs)}";
    }
}
