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
    private static readonly object Gate = new();
    private static readonly HashSet<Viewer> Viewers = new();
    private static readonly AutoResetEvent Changed = new(false);
    private static Thread? _worker;
    private static int _bitrate;
    private static bool _requestIdr;
    private static long _lastIdr;
    private static string _diagnosticStage = "";
    private static string _diagnosticCapture = "";
    private static int _diagnosticWidth;
    private static int _diagnosticHeight;
    private static long _diagnosticLastPacket;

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
        private ViewerFrameQueue<byte[]> _frames = new(6, false);
        private readonly SemaphoreSlim _ready = new(0, 1);
        private bool _closed;

        internal bool Offer(byte[] frame, bool keyFrame)
        {
            if (_frames.Offer(frame, keyFrame, out _, out bool requestIdr)) Signal();
            return requestIdr;
        }

        internal void Reset() => _frames = new(6, false);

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
                    byte[] frame = _frames.Dequeue();
                    if (_frames.Count > 0) Signal();
                    return frame;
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

    internal static Viewer? Subscribe(int bitrateKbps)
    {
        if (!SessionRecorder.RemoteControlEnabled || !ValidBitrate(bitrateKbps)) return null;
        lock (Gate)
        {
            if (Viewers.Count >= MaxViewers) return null;
            var viewer = new Viewer();
            if (_bitrate != bitrateKbps)
            {
                _bitrate = bitrateKbps;
                foreach (var existing in Viewers) existing.Reset();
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
            if (_bitrate != bitrateKbps)
            {
                _bitrate = bitrateKbps;
                foreach (var viewer in Viewers) viewer.Reset();
                _requestIdr = true;
                Changed.Set();
            }
            return true;
        }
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
        int captureFailures = 0;
        int encodedWidth = 0, encodedHeight = 0, encodedBitrate = 0;
        long started = Stopwatch.GetTimestamp();
        long nextFrame = started;
        bool tryNvenc = true;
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
                lock (Gate)
                {
                    if (Viewers.Count == 0)
                    {
                        stoppedWithoutViewers = true;
                        return;
                    }
                    bitrate = _bitrate;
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
                    Volatile.Write(ref _diagnosticStage, "waiting_capture");
                    if (++captureFailures == fps && capture is not BitBltCapture)
                    {
                        capture.Dispose();
                        capture = new BitBltCapture(reuseBgraBuffer: true);
                        Volatile.Write(ref _diagnosticCapture, CaptureLabel(capture));
                        captureFailures = 0;
                    }
                    continue;
                }
                captureFailures = 0;
                int evenWidth = width & ~1, evenHeight = height & ~1;

                bool forceIdr;
                lock (Gate)
                {
                    if (bitrate != _bitrate) continue;
                    forceIdr = _requestIdr;
                    _requestIdr = false;
                }

                bool rebuild = encoder == null || encodedWidth != evenWidth || encodedHeight != evenHeight ||
                    encodedBitrate != bitrate || (forceIdr && encoder is MfFrameEncoder);
                if (rebuild)
                {
                    Volatile.Write(ref _diagnosticStage, "waiting_encode");
                    Volatile.Write(ref _diagnosticWidth, evenWidth);
                    Volatile.Write(ref _diagnosticHeight, evenHeight);
                    encoder?.Dispose();
                    encoder = CreateEncoder(evenWidth, evenHeight, fps, bitrate, settings.Preset, settings.Vbv, ref tryNvenc);
                    encodedWidth = evenWidth;
                    encodedHeight = evenHeight;
                    encodedBitrate = bitrate;
                    RelayAgent.LogQuiet($"[cloud-video] {encoder.Name} {encodedWidth}x{encodedHeight} {fps}fps {bitrate}kbps");
                }
                else if (forceIdr) encoder!.RequestKeyFrame();

                nv12 = SessionRecorder.BgraToNv12(bgra, evenWidth, evenHeight, width * 4, nv12);
                byte[]? packet = encoder!.EncodeNv12(nv12, (long)Stopwatch.GetElapsedTime(started).TotalMicroseconds);
                if (packet is not { Length: > 0 }) continue;
                Volatile.Write(ref _diagnosticLastPacket, Environment.TickCount64);
                Volatile.Write(ref _diagnosticStage, "encoding");
                bool keyFrame = SessionRecorder.IsKeyFrame(packet);
                lock (Gate)
                {
                    if (bitrate != _bitrate) continue;
                    foreach (var viewer in Viewers)
                        if (viewer.Offer(packet, keyFrame)) RequestKeyFrameLocked();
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
        ref bool tryNvenc)
    {
        if (tryNvenc)
        {
            var nvenc = new NvencSdkEncoder();
            if (TryInitialize(nvenc, width, height, fps, bitrate, preset, vbv)) return nvenc;
            tryNvenc = false;
        }
        var mediaFoundation = new MfFrameEncoder();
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
