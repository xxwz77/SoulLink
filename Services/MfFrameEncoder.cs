using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SoulLink.Relay;
using Vortice.MediaFoundation;
using SharpGen.Runtime;

namespace SoulLink.Services
{
    /// <summary>
    /// 逐帧 H.264 编码器（Annex-B NAL 流），供 /stream 直播用。
    ///
    /// ★ 与 MfH264Encoder（SinkWriter → MP4 文件，给录像保存用）**分工不同**：
    ///   本类用 IMFTransform 直接逐帧出 NAL，不写容器，能低延迟推流。
    ///
    /// ★ 为什么用 Vortice.MediaFoundation 而不是手写 IMFTransform vtable：
    ///   Mp4Writer 手写 MF COM 接口翻车三轮（槽位错位 → AccessViolation），
    ///   Vortice 提供完整 IMFTransform/IMFSample/IMFMediaType 绑定，实测逐帧 NAL 跑通。
    ///
    /// 输入为 NV12。每次调用最多返回一个 Annex-B 访问单元，首个 IDR 带 SPS/PPS。
    /// </summary>
    public sealed class MfFrameEncoder : IDisposable, IFrameH264Encoder
    {
        private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_NV12 = new("3231564e-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
        private static readonly Guid MFT_FRIENDLY_NAME = new("314ffbae-5b41-4c95-9c19-4e7d586face3");

        private static bool _mfStarted;
        private static readonly object MfGate = new();

        private IMFTransform? _transform;
        private int _width, _height, _fps;
        private long _frameDuration;
        private long _frameIndex;
        private int _outBufferSize;
        private IMFSample? _outputSample;
        private Vortice.MediaFoundation.IMFMediaBuffer? _outputBuffer;
        private bool _initialized, _disposed;
        private const int E_UNEXPECTED = unchecked((int)0x8000FFFF);
        private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
        private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
        private const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B4);
        private const int MF_E_NO_MORE_TYPES = unchecked((int)0xC00D36B9);

        private bool _hardware;
        private bool _hardwareInputAccepted;
        private long _hardwareNoOutput;
        private readonly bool _softwareOnly;
        private MftEventCallback? _eventCallback;
        private long _hardwareNoOutputSince;
        private long _lastInputTime = -1;
        private long? _lastOutputTime;
        private double _lastOutputAgeMs;
        private string _transformName = "";
        private readonly Queue<SubmittedFrame> _submitted = new();
        private readonly record struct SubmittedFrame(long Time, long TimestampUs, long At);
        private const int MaxPendingFrames = 4;
        private const int StaleOutputMilliseconds = 250;
        private const int HardwareStallMilliseconds = 1200;
        private const int MaxFramesBeforeRequestedIdr = 3;
        private bool _waitingForInitialIdr;
        private long _keyFrameRequestedAt;
        private int _outputsBeforeRequestedKeyFrame, _outputsWithoutRequestedKeyFrame;
        private bool _transformAllocatesOutput;
        private byte[]? _sequenceParameters, _pictureParameters;

        private sealed class MftEventCallback : CallbackBase, IMFAsyncCallback
        {
            private readonly IMFMediaEventGenerator _generator;
            private readonly object _gate = new();
            private readonly AutoResetEvent _ready = new(false);
            private readonly ManualResetEvent _outputReady = new(false);
            private readonly WaitHandle[] _waits = new WaitHandle[2];
            private int _input, _output, _error;
            private bool _stopped;

            internal MftEventCallback(IMFMediaEventGenerator generator) => _generator = generator;
            internal void Start() => _generator.BeginGetEvent(this, null!);

            public Result GetParameters(out AsyncCallbackFlags flags, out int queue)
            {
                flags = default;
                queue = 0;
                return new Result(unchecked((int)0x80004001)); // E_NOTIMPL requests MF's default work queue.
            }

            public Result Invoke(IMFAsyncResult asyncResult)
            {
                lock (_gate)
                {
                    if (_stopped) return Result.Ok;
                    try
                    {
                        using var ev = _generator.EndGetEvent(asyncResult);
                        if (ev.Status.Failure) _error = ev.Status.Code;
                        else if (ev.EventType == MediaEventTypes.TransformNeedInput) _input++;
                        else if (ev.EventType == MediaEventTypes.TransformHaveOutput) _output++;
                        // Only one event subscription is outstanding. Continue receiving while capture is idle.
                        if (_error == 0) _generator.BeginGetEvent(this, null!);
                    }
                    catch (Exception ex) { _error = Marshal.GetHRForException(ex); }
                    finally
                    {
                        _ready.Set();
                        if (_output > 0 || _error < 0) _outputReady.Set();
                    }
                    return Result.Ok;
                }
            }

            internal bool TakeInput()
            {
                lock (_gate) return Take(ref _input);
            }
            internal bool TakeOutput()
            {
                lock (_gate)
                {
                    if (!Take(ref _output)) return false;
                    if (_output == 0) _outputReady.Reset();
                    return true;
                }
            }

            private bool Take(ref int count)
            {
                if (_error < 0) Marshal.ThrowExceptionForHR(_error);
                if (count <= 0) return false;
                count--;
                return true;
            }

            internal bool Wait(TimeSpan duration, WaitHandle? lifecycle) => duration > TimeSpan.Zero &&
                (lifecycle == null ? _ready.WaitOne(duration) : WaitFor(lifecycle, _ready, (int)Math.Ceiling(duration.TotalMilliseconds)) == 1);

            internal bool WaitForOutputOrChange(WaitHandle lifecycle, int timeoutMs)
                => WaitFor(lifecycle, _outputReady, timeoutMs) != WaitHandle.WaitTimeout;

            private int WaitFor(WaitHandle lifecycle, WaitHandle signal, int timeoutMs)
            {
                _waits[0] = lifecycle;  // Shutdown, keyframe requests and input have priority.
                _waits[1] = signal;
                return WaitHandle.WaitAny(_waits, timeoutMs);
            }

            internal void Stop()
            {
                lock (_gate) _stopped = true;
            }

            internal void Close()
            {
                Stop();
                _generator.Dispose();
                _ready.Dispose();
                _outputReady.Dispose();
                Dispose();
            }
        }

        public string Name => _hardware ? "MF-Frame-H264-HW" : "MF-Frame-H264-SW";
        internal bool UsingSoftware => _initialized && !_hardware;
        internal bool HasPendingOutput => _eventCallback != null && _submitted.Count != 0;
        internal bool LastInputWasAccepted { get; private set; }
        internal long LastOutputTimestampUs { get; private set; }
        internal string BackendName => _transformName;
        internal bool KeyFrameRequestPending => _keyFrameRequestedAt != 0;
        internal bool KeyFrameRequestExpired => KeyFrameRequestPending &&
            (_outputsWithoutRequestedKeyFrame >= MaxFramesBeforeRequestedIdr ||
             Stopwatch.GetElapsedTime(_keyFrameRequestedAt).TotalMilliseconds >= Math.Clamp(4000d / _fps, 250, 1500));

        internal bool WaitForOutputOrChange(WaitHandle lifecycle, int timeoutMs)
            => HasPendingOutput && _eventCallback is { } callback
                ? callback.WaitForOutputOrChange(lifecycle, timeoutMs)
                : lifecycle.WaitOne(timeoutMs);

        internal byte[]? TryTakeReadyOutput()
        {
            if (!HasPendingOutput || _eventCallback is not { } callback) return null;
            try
            {
                while (callback.TakeOutput())
                {
                    var packet = PrepareOutput(ReadAsynchronousOutput());
                    if (packet == null) continue;
                    _hardwareNoOutput = 0;
                    return packet;
                }
                return null;
            }
            catch (Exception ex) when (_hardware)
            {
                if (FallbackToSoftware(ex)) return null;
                throw new InvalidOperationException("硬编失败且软编重建失败：" + LastError, ex);
            }
        }

        public MfFrameEncoder(bool softwareOnly = false) => _softwareOnly = softwareOnly;

        public void RequestKeyFrame() => TryRequestKeyFrame();

        // Call on the encoding thread before ProcessInput. SetValue applies to the next accepted sample.
        internal bool TryRequestKeyFrame()
        {
            if (!_initialized || _transform == null) return false;
            if (KeyFrameRequestPending) return !KeyFrameRequestExpired;
            try
            {
                using var codecApi = _transform.QueryInterface<CodecApi>();
                if (CodecApi.TrySet(codecApi, CodecApi.AVEncVideoForceKeyFrame, 1, "ForceKeyFrame", LogCodecApi) < 0)
                    return false;
            }
            catch (SharpGenException) { return false; }
            _outputsBeforeRequestedKeyFrame = _submitted.Count;
            _outputsWithoutRequestedKeyFrame = 0;
            _keyFrameRequestedAt = Stopwatch.GetTimestamp();
            return true;
        }
        public int ConfiguredBitrateKbps { get; private set; }
        public int NegotiatedBitrateKbps { get; private set; }
        public string HardwareStatus => _hardware
            ? $"{_transformName} input={_hardwareInputAccepted} noOutput={_hardwareNoOutput} pending={_submitted.Count} pts={_lastOutputTime} ageMs={_lastOutputAgeMs:F1}"
            : "software";

        /// <summary>最近一次初始化/编码失败原因；供 HTTP 500 和 Agent 日志诊断。</summary>
        public string LastError { get; private set; } = "";

        /// <summary>ICodecAPI SetValue 失败静默降级日志（进 temp 文件，不刷 UI）。</summary>
        private static void LogCodecApi(string msg)
        {
            try { AsyncLog.Append(Path.Combine(Path.GetTempPath(), "soullink-mf-encoder.log"), DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg + Environment.NewLine); }
            catch { }
        }

        private static void EnsureStarted()
        {
            lock (MfGate)
            {
                if (_mfStarted) return;
                MediaFactory.MFStartup(false);
                _mfStarted = true;
            }
        }

        private static ulong Pack(uint hi, uint lo) => ((ulong)hi << 32) | lo;

        public bool TryInitialize(int width, int height, int fps, int bitrateKbps, int preset, int vbvPercent)
            => TryInitializeCore(width, height, fps, bitrateKbps, allowHardware: !_softwareOnly);

        private bool TryInitializeCore(int width, int height, int fps, int bitrateKbps, bool allowHardware)
        {
            if (_initialized) return true;
            LastError = "";
            _width = width & ~1;
            _height = height & ~1;
            if (_width <= 0 || _height <= 0) { LastError = "帧尺寸无效"; return false; }
            _fps = Math.Max(1, fps);
            _frameDuration = 10_000_000L / _fps;
            ConfiguredBitrateKbps = Math.Clamp(bitrateKbps, 500, int.MaxValue / 1000);

            try
            {
                EnsureStarted();
                if (allowHardware)
                {
                    try { if (TryInitializeCandidates(hardware: true)) return true; }
                    catch (SharpGenException ex) { LastError = ex.Message; }
                    if (LastError.Length == 0) LastError = "系统没有兼容的硬件 H.264 MFT";
                }
                string hardwareError = LastError;
                if (!TryInitializeCandidates(hardware: false))
                {
                    if (LastError.Length == 0) LastError = "系统没有可用的 H.264 MFT";
                    return false;
                }
                if (hardwareError.Length != 0) LastError = "硬编初始化失败，已降级软编：" + hardwareError;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + "：" + ex.Message;
                LogCodecApi("初始化失败：" + ex);
                ReleaseTransform();
                return false;
            }
        }

        private bool TryInitializeCandidates(bool hardware)
        {
            var input = new RegisterTypeInfo { GuidMajorType = MFMediaType_Video, GuidSubtype = MFVideoFormat_NV12 };
            var output = new RegisterTypeInfo { GuidMajorType = MFMediaType_Video, GuidSubtype = MFVideoFormat_H264 };
            using var candidates = MediaFactory.MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, hardware ? 4u : 3u, input, output);
            foreach (var candidate in candidates)
            {
                using (candidate)
                {
                    try
                    {
                        _transformName = "";
                        try { _transformName = candidate.GetString(MFT_FRIENDLY_NAME); }
                        catch (SharpGenException) { }
                        _transform = candidate.ActivateObject<IMFTransform>();
                        _hardware = hardware;
                        ConfigureTransform(_transform);
                        _initialized = true;
                        LastError = "";
                        return true;
                    }
                    catch (Exception ex)
                    {
                        LastError = _transformName + " " + ex.GetType().Name + "：" + ex.Message;
                        LogCodecApi("候选编码器不可用：" + LastError);
                        ReleaseTransform();
                    }
                }
            }
            return false;
        }

        private void ConfigureTransform(IMFTransform transform)
        {
            bool asynchronous = _hardware;
            // Hardware MFTs are asynchronous. A software MFT may also advertise the async attribute.
            // Some synchronous encoders do not expose a global attribute store.
            try
            {
                using var attributes = transform.Attributes;
                asynchronous |= attributes.GetUInt32(TransformAttributeKeys.TransformAsync, out var asyncFlag).Success && asyncFlag != 0;
                if (asynchronous) attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, true);
            }
            catch (SharpGenException) when (!asynchronous) { }

            uint bitrate = (uint)(ConfiguredBitrateKbps * 1000);
            try
            {
                using var codecApi = transform.QueryInterface<CodecApi>();
                if (CodecApi.TrySetBoolean(codecApi, CodecApi.AVLowLatencyMode, true, "AVLowLatencyMode") < 0)
                    CodecApi.TrySet(codecApi, CodecApi.AVLowLatencyMode, 1, "AVLowLatencyMode", LogCodecApi);
                CodecApi.TrySet(codecApi, CodecApi.AVEncMPVDefaultBPictureCount, 0, "DefaultBPictureCount", LogCodecApi);
                CodecApi.TrySet(codecApi, CodecApi.AVEncCommonRateControlMode, 0, "RateControlMode=CBR", LogCodecApi);
                CodecApi.TrySet(codecApi, CodecApi.AVEncCommonMeanBitRate, bitrate, "MeanBitRate", LogCodecApi);
            }
            catch (SharpGenException) { /* A driver may not expose ICodecAPI. */ }

            using var outMediaType = CreateVideoType(MFVideoFormat_H264);
            outMediaType.Set(MF_MT_AVG_BITRATE, bitrate);
            outMediaType.Set(MediaTypeAttributeKeys.MaxKeyframeSpacing, 60);
            transform.SetOutputType(0, outMediaType, 0);
            NegotiatedBitrateKbps = 0;
            try
            {
                using var currentType = transform.GetOutputCurrentType(0);
                NegotiatedBitrateKbps = (int)(currentType.GetUInt32(MF_MT_AVG_BITRATE) / 1000);
            }
            catch (SharpGenException ex) { LogCodecApi("码率读回失败：" + ex.Message); }

            using var inMediaType = CreateVideoType(MFVideoFormat_NV12);
            transform.SetInputType(0, inMediaType, 0);
            _waitingForInitialIdr = true;
            _sequenceParameters = _pictureParameters = null;
            if (asynchronous)
            {
                _eventCallback = new MftEventCallback(transform.QueryInterface<IMFMediaEventGenerator>());
                _eventCallback.Start();
            }
            transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
            ConfigureOutputBuffer();
        }

        private IMFMediaType CreateVideoType(Guid format)
        {
            var type = MediaFactory.MFCreateMediaType();
            try
            {
                type.Set(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                type.Set(MF_MT_SUBTYPE, format);
                type.Set(MF_MT_INTERLACE_MODE, 2u);
                type.Set(MF_MT_FRAME_SIZE, Pack((uint)_width, (uint)_height));
                type.Set(MF_MT_FRAME_RATE, Pack((uint)_fps, 1));
                type.Set(MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
                return type;
            }
            catch { type.Dispose(); throw; }
        }
        /// <summary>
        /// 编码一帧 NV12，返回一个 Annex-B 访问单元。驱动尚未输出时返回 null。
        /// </summary>
        public byte[]? EncodeNv12(byte[] nv12, long timestampUs) => EncodeNv12(nv12, timestampUs, null);

        internal byte[]? EncodeNv12(byte[] nv12, long timestampUs, WaitHandle? lifecycle)
        {
            LastInputWasAccepted = false;
            if (!_initialized || _disposed || _transform == null) return null;
            if (nv12 == null || nv12.Length == 0) return null;

            try
            {
                byte[]? nal = PrepareOutput(_eventCallback is { } callback
                    ? EncodeAsynchronous(nv12, timestampUs, callback, lifecycle) : EncodeSoftware(nv12, timestampUs));
                if (!_hardware) return nal;
                if (nal != null)
                {
                    _hardwareNoOutput = 0;
                    return nal;
                }
                if (_hardwareNoOutput++ == 0) _hardwareNoOutputSince = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(_hardwareNoOutputSince).TotalMilliseconds < HardwareStallMilliseconds) return null;
                throw new InvalidOperationException("硬编持续无输出");
            }
            catch (Exception ex) when (_hardware)
            {
                if (FallbackToSoftware(ex)) return PrepareOutput(_eventCallback is { } callback
                    ? EncodeAsynchronous(nv12, timestampUs, callback, lifecycle) : EncodeSoftware(nv12, timestampUs));
                throw new InvalidOperationException("硬编失败且软编重建失败：" + LastError, ex);
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + "：" + ex.Message;
                AsyncLog.Append(Path.Combine(Path.GetTempPath(), "soullink-mf-encoder.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  Encode 失败: " + ex + Environment.NewLine);
                throw;
            }
        }

        private byte[]? PrepareOutput(byte[]? packet)
        {
            if (packet == null) return null;
            bool afterRequestedInput = KeyFrameRequestPending && _outputsBeforeRequestedKeyFrame == 0;
            if (!afterRequestedInput && _outputsBeforeRequestedKeyFrame > 0) _outputsBeforeRequestedKeyFrame--;
            var (containsSps, containsPps, containsIdr) = CacheParameterSets(packet);
            if (!containsIdr)
            {
                if (afterRequestedInput) _outputsWithoutRequestedKeyFrame++;
                return _waitingForInitialIdr ? null : packet;
            }
            if ((_sequenceParameters == null && !containsSps) || (_pictureParameters == null && !containsPps))
            {
                try
                {
                    using var outputType = _transform?.GetOutputCurrentType(0);
                    if (outputType != null && outputType.GetBlobSize(MediaTypeAttributeKeys.MpegSequenceHeader) is > 0 and <= 128 * 1024)
                        CacheParameterSets(outputType.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader));
                }
                catch (SharpGenException) { }  // 部分驱动只在码流中携带参数集。
            }
            if ((!containsSps && _sequenceParameters == null) || (!containsPps && _pictureParameters == null))
            {
                if (afterRequestedInput) _outputsWithoutRequestedKeyFrame++;
                return null;
            }
            _waitingForInitialIdr = false;
            if (afterRequestedInput) _keyFrameRequestedAt = 0;
            if (containsSps && containsPps) return packet;

            using var output = new MemoryStream();
            if (_sequenceParameters is { } sps)
            {
                output.Write([0, 0, 0, 1]);
                output.Write(sps);
            }
            if (_pictureParameters is { } pps)
            {
                output.Write([0, 0, 0, 1]);
                output.Write(pps);
            }
            output.Write(packet);
            return output.ToArray();
        }

        private (bool Sps, bool Pps, bool Idr) CacheParameterSets(byte[] packet)
        {
            bool containsSps = false, containsPps = false, containsIdr = false;
            foreach (var (offset, length) in SessionRecorder.Nals(packet))
            {
                if (length <= 0) continue;
                int type = packet[offset] & 0x1f;
                if (type == 7)
                {
                    containsSps = true;
                    if (length <= 64 * 1024) _sequenceParameters = packet.AsSpan(offset, length).ToArray();
                }
                else if (type == 8)
                {
                    containsPps = true;
                    if (length <= 64 * 1024) _pictureParameters = packet.AsSpan(offset, length).ToArray();
                }
                else if (type == 5) containsIdr = true;
            }

            return (containsSps, containsPps, containsIdr);
        }

        private byte[]? EncodeSoftware(byte[] nv12, long timestampUs)
        {
            using var input = CreateInputSample(nv12, _frameIndex * _frameDuration);
            _transform!.ProcessInput(0, input, 0);
            LastInputWasAccepted = true;
            _frameIndex++;
            byte[]? packet = ReadOutput(out int status, out _);
            if (status < 0 && status != MF_E_TRANSFORM_NEED_MORE_INPUT)
                Marshal.ThrowExceptionForHR(status);
            if (packet != null) LastOutputTimestampUs = timestampUs;
            return packet;
        }

        private IMFSample CreateInputSample(byte[] nv12, long sampleTime)
        {
            var sample = MediaFactory.MFCreateSample();
            try
            {
                using var buffer = MediaFactory.MFCreateMemoryBuffer(nv12.Length);
                buffer.Lock(out IntPtr data, out _, out _);
                try { Marshal.Copy(nv12, 0, data, nv12.Length); }
                finally { buffer.Unlock(); }
                buffer.CurrentLength = nv12.Length;
                sample.AddBuffer(buffer);
                sample.SampleTime = sampleTime;
                sample.SampleDuration = _frameDuration;
                return sample;
            }
            catch { sample.Dispose(); throw; }
        }

        private byte[]? EncodeAsynchronous(byte[] nv12, long timestampUs, MftEventCallback events, WaitHandle? lifecycle)
        {
            long started = Stopwatch.GetTimestamp();
            var budget = TimeSpan.FromMilliseconds(Math.Clamp(1000d / _fps, 4, 34));
            byte[]? packet = null;
            bool triedInput = false;

            while (true)
            {
                if (packet == null && events.TakeOutput())
                    packet = ReadAsynchronousOutput();

                if (!triedInput && _submitted.Count < MaxPendingFrames && events.TakeInput())
                {
                    triedInput = true;
                    long sampleTime = Math.Max(Math.Clamp(timestampUs, 0, long.MaxValue / 10 - 10_000_000) * 10,
                        _lastInputTime + 1);
                    using var input = CreateInputSample(nv12, sampleTime);
                    long at = Stopwatch.GetTimestamp();
                    try
                    {
                        _transform!.ProcessInput(0, input, 0);
                        LastInputWasAccepted = true;
                        _lastInputTime = sampleTime;
                        _submitted.Enqueue(new SubmittedFrame(sampleTime, timestampUs, at));
                        _hardwareInputAccepted = true;
                    }
                    catch (Exception ex) when (Marshal.GetHRForException(ex) == MF_E_NOTACCEPTING)
                    {
                        _hardwareInputAccepted = false;
                    }
                }

                // A ready packet leaves immediately. Otherwise wait for a driver event under one
                // per-frame budget, including the output produced by the input submitted above.
                if ((packet != null && triedInput) || !events.Wait(budget - Stopwatch.GetElapsedTime(started), lifecycle))
                    return packet;
            }
        }

        private byte[]? ReadAsynchronousOutput()
        {
            byte[]? packet = ReadOutput(out int status, out long? sampleTime);
            if (status < 0 && status is not (E_UNEXPECTED or MF_E_TRANSFORM_NEED_MORE_INPUT or MF_E_NO_MORE_TYPES))
                Marshal.ThrowExceptionForHR(status);
            if (packet == null) return null;
            if (!SessionRecorder.Nals(packet).Any(nal => nal.Length > 0 && (packet[nal.Offset] & 0x1f) is >= 1 and <= 5))
            {
                if (_waitingForInitialIdr || KeyFrameRequestPending) CacheParameterSets(packet);
                return null;
            }

            if (!_submitted.TryDequeue(out var submitted)) return null;
            double age = Stopwatch.GetElapsedTime(submitted.At).TotalMilliseconds;
            _lastOutputTime = sampleTime ?? submitted.Time;
            _lastOutputAgeMs = age;
            LastOutputTimestampUs = submitted.TimestampUs;
            if (_hardware && (age > Math.Max(StaleOutputMilliseconds, 4_000d / _fps)
                || (sampleTime is { } time && time != submitted.Time && _submitted.Any(frame => frame.Time == time))))
                throw new InvalidOperationException("硬件 H.264 输出过期或发生帧重排");
            return packet;
        }

        private void ReleaseTransform()
        {
            var callback = _eventCallback;
            _eventCallback = null;
            callback?.Stop();
            try { _transform?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
            if (callback != null && _transform is { } transform)
            {
                try
                {
                    using var shutdown = transform.QueryInterface<IMFShutdown>();
                    shutdown.Shutdown();
                }
                catch { }
            }
            try { _transform?.Dispose(); } catch { }
            try { callback?.Close(); } catch { }
            try { _outputSample?.RemoveAllBuffers(); } catch { }
            try { _outputSample?.Dispose(); } catch { }
            try { _outputBuffer?.Dispose(); } catch { }
            _transform = null;
            _outputSample = null;
            _outputBuffer = null;
            _submitted.Clear();
            _keyFrameRequestedAt = 0;
            _outputsBeforeRequestedKeyFrame = _outputsWithoutRequestedKeyFrame = 0;
            _lastInputTime = -1;
            _lastOutputTime = null;
            _frameIndex = 0;
            _initialized = false;
            _hardware = false;
            _hardwareInputAccepted = false;
        }

        private bool FallbackToSoftware(Exception failure)
        {
            if (!_hardware) return false;
            string reason = "硬编已降级软编：" + _transformName + " " + failure.Message;
            LogCodecApi(reason);
            ReleaseTransform();
            _hardwareNoOutput = 0;
            bool ready = TryInitializeCore(_width, _height, _fps, ConfiguredBitrateKbps, allowHardware: false);
            LastError = ready ? reason : reason + "；" + LastError;
            return ready;
        }
        private byte[]? ReadOutput(out int status, out long? sampleTime)
        {
            var packet = ReadOutputSample(out status, out sampleTime);
            if (status != MF_E_TRANSFORM_STREAM_CHANGE) return packet;

            using var outputType = _transform!.GetOutputAvailableType(0, 0);
            if (outputType.GetGUID(MF_MT_SUBTYPE) != MFVideoFormat_H264 ||
                (outputType.GetUInt64(MF_MT_FRAME_SIZE, out ulong size).Success && size != Pack((uint)_width, (uint)_height)))
                return null;
            _transform.SetOutputType(0, outputType, 0);
            _waitingForInitialIdr = true;
            _sequenceParameters = _pictureParameters = null;
            ConfigureOutputBuffer();
            return ReadOutputSample(out status, out sampleTime);
        }

        private void ConfigureOutputBuffer()
        {
            var info = _transform!.GetOutputStreamInfo(0);
            _outputSample?.Dispose();
            _outputBuffer?.Dispose();
            _outputSample = null;
            _outputBuffer = null;
            _transformAllocatesOutput = (info.Flags & (int)OutputStreamInfoFlags.OutputStreamProvidesSamples) != 0;
            if (_transformAllocatesOutput) return;
            // 给关键帧留出空间，部分 MFT 报告的缓冲区建议值偏小。
            _outBufferSize = Math.Max(info.Size, _width * _height * 2);
            _outputSample = MediaFactory.MFCreateSample();
            _outputBuffer = MediaFactory.MFCreateMemoryBuffer(_outBufferSize);
        }

        private byte[]? ReadOutputSample(out int status, out long? sampleTime)
        {
            sampleTime = null;
            if (!_transformAllocatesOutput)
            {
                if (_outputSample == null || _outputBuffer == null)
                    throw new InvalidOperationException("输出缓冲未初始化");
                _outputSample.RemoveAllBuffers();
                _outputBuffer.CurrentLength = 0;
                _outputSample.AddBuffer(_outputBuffer);
            }
            var output = new OutputDataBuffer { StreamID = 0, Sample = _outputSample };
            try
            {
                var result = _transform!.ProcessOutput(ProcessOutputFlags.None, 1, ref output, out _);
                status = result.Code;
                if (!result.Success || output.Sample is not { } sample) return null;
                if (_eventCallback != null)
                {
                    try { sampleTime = sample.SampleTime; }
                    catch (SharpGenException) { }
                }
                return ExtractNals(sample);
            }
            finally
            {
                if (!ReferenceEquals(output.Sample, _outputSample)) output.Sample?.Dispose();
                output.Sample = null;
                output.Events?.Dispose();
            }
        }

        private static byte[]? ExtractNals(IMFSample sample)
        {
            using var buf = sample.ConvertToContiguousBuffer();
            if (buf == null) return null;
            int len = buf.CurrentLength;
            if (len <= 0) return null;
            var bytes = new byte[len];
            bool locked = false;
            try
            {
                buf.Lock(out IntPtr pData, out _, out _);
                locked = true;
                Marshal.Copy(pData, bytes, 0, len);
            }
            finally { if (locked) buf.Unlock(); }
            return NormalizeAnnexB(bytes);
        }

        /// <summary>
        /// 把 MF 的**长度前缀 NAL** 转成 Annex-B（00 00 00 01 起始码）。
        ///
        /// ★ 注意：本机软件 H.264 MFT 实测**直接输出 Annex-B**（首字节 00 00 00 01），
        ///   所以 /stream 生产路径**不调用此方法**，直接写原始 NAL。
        ///   此方法保留给「某些 MFT 输出长度前缀」的兼容场景（需按实际输出格式判断）。
        /// </summary>
        internal static byte[]? NormalizeAnnexB(byte[] sample)
        {
            if (sample.Length >= 4 && sample[0] == 0 && sample[1] == 0
                && sample[2] == 0 && sample[3] == 1)
                return sample;
            var converted = ToAnnexB(sample);
            if (converted.Length != 0) return converted;
            return sample.Length >= 4 && sample[0] == 0 && sample[1] == 0 && sample[2] == 1 ? sample : null;
        }

        public static byte[] ToAnnexB(byte[] lengthPrefixed)
        {
            using var ms = new MemoryStream(lengthPrefixed.Length + 32);
            int i = 0;
            var startCode = new byte[] { 0, 0, 0, 1 };
            while (i + 4 <= lengthPrefixed.Length)
            {
                int len = (lengthPrefixed[i] << 24) | (lengthPrefixed[i + 1] << 16) | (lengthPrefixed[i + 2] << 8) | lengthPrefixed[i + 3];
                i += 4;
                if (len <= 0 || len > lengthPrefixed.Length - i || (lengthPrefixed[i] & 0x80) != 0
                    || (lengthPrefixed[i] & 0x1f) is 0 or > 23)
                    return Array.Empty<byte>();
                ms.Write(startCode, 0, 4);
                ms.Write(lengthPrefixed, i, len);
                i += len;
            }
            return i == lengthPrefixed.Length ? ms.ToArray() : Array.Empty<byte>();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseTransform();
        }
    }
}
