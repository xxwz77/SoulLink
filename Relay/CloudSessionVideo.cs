using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Relay;

internal static class CloudSessionVideo
{
    internal const int MinBitrateKbps = 500;
    internal const int MaxBitrateKbps = 500_000;
    private const int MaxViewers = 4;
    private const long MaxQueueAgeMs = 250;
    private const long PressureQueueAgeMs = 150;
    private const long PressureGapMs = 700;
    private const long SustainedPressureMs = 750;
    private const long DecreaseIntervalMs = 1500;
    private const long IncreaseIntervalMs = 8000;
    private static readonly long KeepaliveInterval = Stopwatch.Frequency / 4;
    private static readonly object Gate = new();
    private static readonly HashSet<Viewer> Viewers = new();
    private static readonly AutoResetEvent Changed = new(false);
    private static Thread? _worker;
    private static int _bitrate;
    private static int _requestedBitrate;
    private static long _bitrateChangedAt;
    private static long _bitrateRevision;
    private static bool _requestIdr;
    private static long _lastIdr;
    private static string _diagnosticStage = "";
    private static string _diagnosticCapture = "";
    private static int _diagnosticWidth;
    private static int _diagnosticHeight;
    private static long _diagnosticLastPacket;
    private static string? _diagnosticEncoder;
    private static long? _firstFrameMs;
    private static long _captureMisses, _encoderWaits, _queueDrops;
    private static long? _queueAgeMs, _queuePeakMs;

    internal static StreamHealthSnapshot Health
    {
        get
        {
            lock (Gate)
                return new(Volatile.Read(ref _diagnosticEncoder), _firstFrameMs, Interlocked.Read(ref _captureMisses),
                    _encoderWaits, _queueDrops, _queueAgeMs, _queuePeakMs);
        }
    }

    internal static (string Stage, string Backend, int Width, int Height) Diagnostics
    {
        get
        {
            string stage = Volatile.Read(ref _diagnosticStage);
            if (stage == "encoding" && Environment.TickCount64 - Volatile.Read(ref _diagnosticLastPacket) > 3000)
                stage = "waiting_encode";
            return (stage, Volatile.Read(ref _diagnosticCapture),
                Volatile.Read(ref _diagnosticWidth), Volatile.Read(ref _diagnosticHeight));
        }
    }

    internal sealed class Viewer : IDisposable
    {
        private const int QueueCapacity = 6;
        private readonly record struct QueuedFrame(byte[] Data, long QueuedAt);

        private ViewerFrameQueue<QueuedFrame> _frames = new(QueueCapacity, false);
        private readonly SemaphoreSlim _ready = new(0, 1);
        private bool _closed;
        private bool _recoveringFromOverload;
        private long? _pressureSince, _lastPressure, _lastRead;

        internal bool Offer(byte[] frame, bool keyFrame, long queuedAt)
        {
            if (keyFrame) _recoveringFromOverload = false;
            else if (_frames.Count >= QueueCapacity) _recoveringFromOverload = true;
            if (_frames.Offer(new(frame, queuedAt), keyFrame, out int dropped, out bool requestIdr, queuedAt: queuedAt))
                Signal();
            else if (_recoveringFromOverload)
            {
                _queueDrops += dropped;
                MarkPressure(queuedAt);
            }
            return requestIdr;
        }

        private void MarkPressure(long now)
        {
            if (_lastPressure is not long previous || now - previous > PressureGapMs)
                _pressureSince = now;
            _lastPressure = now;
        }

        internal bool IsUnderPressure(long now) => _lastPressure is long last && now - last <= PressureGapMs &&
            _pressureSince is long start && last - start >= SustainedPressureMs;

        internal bool IsStable(long now) => _lastRead is long read && now - read <= 1000 &&
            (_lastPressure is not long last || now - last >= IncreaseIntervalMs);

        internal void ResetPressure() => _lastRead = _lastPressure = _pressureSince = null;

        internal void Reset()
        {
            _frames = new(QueueCapacity, false);
            _recoveringFromOverload = false;
        }

        internal void Close()
        {
            _closed = true;
            Reset();
            Signal();
        }

        private void Signal()
        {
            if (_ready.CurrentCount == 0) _ready.Release();
        }

        internal async Task<byte[]?> ReadAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                await _ready.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (Gate)
                {
                    if (_closed) return null;
                    if (_frames.Count == 0) continue;
                    long now = Environment.TickCount64;
                    int staleFrames = _frames.DropBacklogIfStale(now, MaxQueueAgeMs);
                    if (staleFrames != 0)
                    {
                        _queueDrops += staleFrames;
                        _recoveringFromOverload = true;
                        MarkPressure(now);
                        RequestKeyFrameLocked();
                        continue;
                    }
                    QueuedFrame frame = _frames.Dequeue();
                    long ageMs = now - frame.QueuedAt;
                    _queueAgeMs = ageMs;
                    if (_queuePeakMs == null || ageMs > _queuePeakMs.Value) _queuePeakMs = ageMs;
                    _lastRead = now;
                    if (ageMs >= PressureQueueAgeMs) MarkPressure(now);
                    if (_frames.Count > 0) Signal();
                    return frame.Data;
                }
            }
        }

        public void Dispose()
        {
            lock (Gate)
            {
                if (Viewers.Remove(this)) Close();
                Changed.Set();
            }
        }
    }

    private static bool ValidBitrate(int bitrate) => bitrate is >= MinBitrateKbps and <= MaxBitrateKbps;

    internal static void CloseViewers()
    {
        lock (Gate)
        {
            foreach (var viewer in Viewers) viewer.Close();
            Viewers.Clear();
            Changed.Set();
        }
    }

    internal static Viewer? Subscribe(int bitrateKbps)
    {
        if (!SessionRecorder.RemoteControlEnabled || !ValidBitrate(bitrateKbps)) return null;
        lock (Gate)
        {
            if (Viewers.Count >= MaxViewers) return null;
            var viewer = new Viewer();
            if (Viewers.Count == 0 || _requestedBitrate != bitrateKbps)
            {
                _requestedBitrate = bitrateKbps;
                ApplyBitrateLocked(bitrateKbps, Environment.TickCount64);
            }
            Viewers.Add(viewer);
            _requestIdr = true;
            if (_worker == null) StartWorkerLocked();
            Changed.Set();
            return viewer;
        }
    }

    internal static bool SetBitrate(int bitrateKbps)
    {
        if (!ValidBitrate(bitrateKbps)) return false;
        lock (Gate)
        {
            if (Viewers.Count == 0) return false;
            if (_requestedBitrate != bitrateKbps)
            {
                _requestedBitrate = bitrateKbps;
                ApplyBitrateLocked(bitrateKbps, Environment.TickCount64);
            }
            return true;
        }
    }

    private static void ApplyBitrateLocked(int bitrate, long now)
    {
        _bitrateChangedAt = now;
        if (_bitrate == bitrate) return;
        _bitrate = bitrate;
        _bitrateRevision++;
        foreach (var viewer in Viewers)
        {
            viewer.Reset();
            viewer.ResetPressure();
        }
        _requestIdr = true;
        Changed.Set();
    }

    private static void AdjustBitrateLocked(long now)
    {
        long sinceChange = now - _bitrateChangedAt;
        if (Viewers.Count == 0 || sinceChange < DecreaseIntervalMs) return;
        bool allUnderPressure = true;
        bool allStable = true;
        foreach (var viewer in Viewers)
        {
            allUnderPressure &= viewer.IsUnderPressure(now);
            allStable &= viewer.IsStable(now);
        }

        int target = _bitrate;
        if (allUnderPressure) target = Math.Max(MinBitrateKbps, _bitrate * 3 / 4);
        else if (allStable && sinceChange >= IncreaseIntervalMs)
            target = Math.Min(_requestedBitrate, _bitrate + Math.Max(100, _bitrate * 15 / 100));
        if (target == _bitrate) return;
        RelayAgent.LogQuiet($"[cloud-video] 自适应码率 {_bitrate} → {target} kbps（上限 {_requestedBitrate} kbps）");
        ApplyBitrateLocked(target, now);
    }

    internal static bool RequestKeyFrame()
    {
        lock (Gate)
        {
            if (Viewers.Count == 0) return false;
            RequestKeyFrameLocked();
            return true;
        }
    }

    private static void RequestKeyFrameLocked()
    {
        long now = Environment.TickCount64;
        if (now - _lastIdr < 250) return;
        _lastIdr = now;
        _requestIdr = true;
        Changed.Set();
    }

    private static void StartWorkerLocked()
    {
        Volatile.Write(ref _diagnosticEncoder, null);
        _firstFrameMs = _queueAgeMs = _queuePeakMs = null;
        Interlocked.Exchange(ref _captureMisses, 0);
        _encoderWaits = _queueDrops = 0;
        Volatile.Write(ref _diagnosticStage, "waiting_capture");
        Volatile.Write(ref _diagnosticCapture, "");
        Volatile.Write(ref _diagnosticWidth, 0);
        Volatile.Write(ref _diagnosticHeight, 0);
        _worker = new Thread(Encode) { IsBackground = true, Name = "SoulLink Cloud Video" };
        _worker.Start();
    }

    private static void Encode()
    {
        IScreenCapture? capture = null;
        IFrameH264Encoder? encoder = null;
        byte[]? nv12 = null;
        byte[]? previousBgra = null;
        int captureFailures = 0;
        int encodedWidth = 0, encodedHeight = 0;
        long encodedRevision = -1;
        long started = Stopwatch.GetTimestamp();
        long nextFrame = started;
        long nextKeepalive = started;
        bool tryNvenc = true;
        bool useMfSoftware = false;
        bool waitingForKeyFrame = true;
        bool waitingForEncoderOutput = false;
        bool stoppedWithoutViewers = false;
        try
        {
            capture = CreateCapture();
            Volatile.Write(ref _diagnosticCapture, CaptureLabel(capture));
            var settings = SessionRecorder.CloudEncodingDefaults;
            int fps = Math.Clamp(settings.Fps, 1, 30);
            while (SessionRecorder.RemoteControlEnabled)
            {
                int bitrate;
                long bitrateRevision;
                lock (Gate)
                {
                    if (Viewers.Count == 0)
                    {
                        stoppedWithoutViewers = true;
                        return;
                    }
                    AdjustBitrateLocked(Environment.TickCount64);
                    bitrate = _bitrate;
                    bitrateRevision = _bitrateRevision;
                }

                long now = Stopwatch.GetTimestamp();
                if (now < nextFrame)
                {
                    Changed.WaitOne((int)Math.Max(1, Stopwatch.GetElapsedTime(now, nextFrame).TotalMilliseconds));
                    continue;
                }
                nextFrame = now + Stopwatch.Frequency / fps;

                byte[]? bgra = capture.CaptureBgra(out int width, out int height);
                if (bgra == null || width < 2 || height < 2)
                {
                    Interlocked.Increment(ref _captureMisses);
                    Volatile.Write(ref _diagnosticStage, "waiting_capture");
                    if (++captureFailures == fps && capture is not BitBltCapture)
                    {
                        capture.Dispose();
                        capture = new BitBltCapture(reuseBgraBuffer: true);
                        Volatile.Write(ref _diagnosticCapture, CaptureLabel(capture));
                        captureFailures = 0;
                        previousBgra = null;
                    }
                    continue;
                }
                captureFailures = 0;
                int evenWidth = width & ~1, evenHeight = height & ~1;

                bool forceIdr;
                lock (Gate)
                {
                    if (bitrateRevision != _bitrateRevision) continue;
                    forceIdr = _requestIdr;
                    _requestIdr = false;
                }

                bool rebuild = encoder == null || encodedWidth != evenWidth || encodedHeight != evenHeight ||
                    encodedRevision != bitrateRevision || (forceIdr && encoder is MfFrameEncoder && !waitingForKeyFrame);
                bool staticFrame = previousBgra != null && bgra.AsSpan().SequenceEqual(previousBgra);
                if (staticFrame && !rebuild && !forceIdr && !waitingForKeyFrame && !waitingForEncoderOutput && now < nextKeepalive)
                    continue;

                if (!staticFrame)
                {
                    // Both capture backends can recycle their output array. Keep a separate
                    // baseline so new pixels in a reused buffer always reach the encoder.
                    if (previousBgra?.Length != bgra.Length) previousBgra = new byte[bgra.Length];
                    bgra.AsSpan().CopyTo(previousBgra);
                }
                if (rebuild)
                {
                    Volatile.Write(ref _diagnosticEncoder, null);
                    Volatile.Write(ref _diagnosticStage, "waiting_encode");
                    Volatile.Write(ref _diagnosticWidth, evenWidth);
                    Volatile.Write(ref _diagnosticHeight, evenHeight);
                    encoder?.Dispose();
                    encoder = CreateEncoder(evenWidth, evenHeight, fps, bitrate, settings.Preset, settings.Vbv,
                        ref tryNvenc, useMfSoftware);
                    Volatile.Write(ref _diagnosticEncoder, encoder.Name);
                    encodedWidth = evenWidth;
                    encodedHeight = evenHeight;
                    encodedRevision = bitrateRevision;
                    waitingForKeyFrame = true;
                    RelayAgent.LogQuiet($"[cloud-video] {encoder.Name} {encodedWidth}x{encodedHeight} {fps}fps {bitrate}kbps");
                }
                else if (forceIdr && encoder is not MfFrameEncoder) encoder!.RequestKeyFrame();

                nv12 = SessionRecorder.BgraToNv12(bgra, evenWidth, evenHeight, width * 4, nv12);
                byte[]? packet = encoder!.EncodeNv12(nv12, (long)Stopwatch.GetElapsedTime(started).TotalMicroseconds);
                waitingForEncoderOutput = packet is not { Length: > 0 };
                bool softwareStarted = !useMfSoftware && encoder is MfFrameEncoder { UsingSoftware: true };
                if (softwareStarted)
                {
                    useMfSoftware = true;
                    waitingForKeyFrame = true;
                    Volatile.Write(ref _diagnosticEncoder, encoder.Name);
                    Volatile.Write(ref _diagnosticStage, "waiting_encode");
                    if (!rebuild) RelayAgent.LogQuiet("[cloud-video] H.264 硬编无可用输出，已切到软件编码");
                }
                bool keyFrame = packet is { Length: > 0 } && SessionRecorder.IsKeyFrame(packet);
                lock (Gate)
                {
                    if (bitrateRevision != _bitrateRevision) continue;
                    if (rebuild || softwareStarted)
                        foreach (var viewer in Viewers) viewer.Reset();
                    if (packet is not { Length: > 0 })
                    {
                        // A new encoder may buffer input before its first IDR.
                        if (!waitingForKeyFrame) _encoderWaits++;
                        continue;
                    }
                    if (waitingForKeyFrame && !keyFrame) continue;
                    long publishedAt = Stopwatch.GetTimestamp();
                    long queuedAt = Environment.TickCount64;
                    nextKeepalive = publishedAt + KeepaliveInterval;
                    if (keyFrame)
                    {
                        _firstFrameMs ??= (long)Stopwatch.GetElapsedTime(started, publishedAt).TotalMilliseconds;
                        // 当前 IDR 会送到所有现有观众，合并此帧编码期间收到的关键帧请求。
                        waitingForKeyFrame = false;
                        _requestIdr = false;
                    }
                    Volatile.Write(ref _diagnosticLastPacket, Environment.TickCount64);
                    Volatile.Write(ref _diagnosticStage, "encoding");
                    foreach (var viewer in Viewers)
                        if (viewer.Offer(packet, keyFrame, queuedAt)) RequestKeyFrameLocked();
                }
            }
        }
        catch (Exception error)
        {
            Volatile.Write(ref _diagnosticStage, "encode_error");
            RelayAgent.LogQuiet("[cloud-video] " + error.GetType().Name + ": " + error.Message);
        }
        finally
        {
            try { encoder?.Dispose(); } catch { }
            try { capture?.Dispose(); } catch { }
            lock (Gate)
            {
                _worker = null;
                if (Volatile.Read(ref _diagnosticStage) != "encode_error")
                    Volatile.Write(ref _diagnosticStage, "");
                if (stoppedWithoutViewers && Viewers.Count > 0 && SessionRecorder.RemoteControlEnabled)
                    StartWorkerLocked();
                else
                {
                    foreach (var viewer in Viewers) viewer.Close();
                    Viewers.Clear();
                    _requestIdr = false;
                }
            }
        }
    }

    private static string CaptureLabel(IScreenCapture capture) => capture is BitBltCapture ? "BitBlt" : "WGC";

    private static IScreenCapture CreateCapture()
    {
#if WGC
        try { return new WgcCapture(); }
        catch (Exception error) { RelayAgent.LogQuiet("[cloud-video] WGC: " + error.Message); }
#endif
        return new BitBltCapture(reuseBgraBuffer: true);
    }

    private static IFrameH264Encoder CreateEncoder(int width, int height, int fps, int bitrate, int preset, int vbv,
        ref bool tryNvenc, bool useMfSoftware)
    {
        if (tryNvenc)
        {
            var nvenc = new NvencSdkEncoder();
            if (TryInitialize(nvenc, width, height, fps, bitrate, preset, vbv)) return nvenc;
            tryNvenc = false;
        }
        var mediaFoundation = new MfFrameEncoder(softwareOnly: useMfSoftware);
        if (TryInitialize(mediaFoundation, width, height, fps, bitrate, preset, vbv)) return mediaFoundation;
        throw new InvalidOperationException("云端直播编码器不可用。");
    }

    private static bool TryInitialize(IFrameH264Encoder encoder, int width, int height, int fps, int bitrate,
        int preset, int vbv)
    {
        try
        {
            if (encoder.TryInitialize(width, height, fps, bitrate, preset, vbv)) return true;
            RelayAgent.LogQuiet("[cloud-video] " + encoder.Name + ": " + encoder.LastError);
        }
        catch (Exception error) { RelayAgent.LogQuiet("[cloud-video] " + error.Message); }
        try { encoder.Dispose(); } catch { }
        return false;
    }
}
