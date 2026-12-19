using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenCvSharp;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace SoulLink.CoopSeat;

internal sealed class WindowGeometryFailure(string detail) : InvalidOperationException(detail);

internal sealed class WindowCaptureFailure : InvalidOperationException
{
    public WindowCaptureFailure(string stage, Exception? cause = null, bool retryable = true) : base(stage, cause)
    {
        if (cause is not null) HResult = cause.HResult;
        Retryable = retryable;
    }

    public bool Retryable { get; }
    public string Detail => InnerException == null
        ? $"{Message} · Windows {Environment.OSVersion.Version.Build}"
        : $"{Message} · 0x{HResult:X8} · Windows {Environment.OSVersion.Version.Build}";
}

internal sealed class WindowCapture : IDisposable
{
    private readonly object _frameGate = new();
    private readonly object _copyGate = new();
    private readonly AutoResetEvent _frameReady = new(false);
    private readonly GraphicsCaptureItem? _item;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDirect3DDevice? _winrtDevice;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private Direct3D11CaptureFrame? _latest;
    private long _received;
    private long? _lastSourceTicks;
    private ID3D11Texture2D? _staging;
    private Mat? _current;
    private Rect _currentCrop;
    private Size _currentSize;
    private long _currentReceived;
    private bool _closed;
    private WindowCaptureFailure? _frameFailure;
    private bool _watchingClosure;
    private bool _watchingFrames;
    private bool _disposed;

    public WindowCapture(nint window)
#if CAPTURE_TEST
        : this(window, false) { }

    internal WindowCapture(nint window, bool software)
#endif
    {
        var stage = "检查 Windows 窗口采集支持";
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
                throw new WindowCaptureFailure("原神窗口采集需要 Windows 10 1903 或更新版本", retryable: false);
            if (!GraphicsCaptureSession.IsSupported())
                throw new WindowCaptureFailure("当前 Windows 会话不支持游戏窗口采集", retryable: false);
            stage = "创建目标窗口采集对象（HWND）";
            var item = _item = CreateForWindow(window);

            stage = "初始化 D3D11 采集设备";
            var driver = DriverType.Hardware;
#if CAPTURE_TEST
            if (software) driver = DriverType.Warp;
#endif
            var result = D3D11.D3D11CreateDevice(0, driver, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0], out _device, out _, out _context);
            if (result.Failure)
                result = D3D11.D3D11CreateDevice(0, DriverType.Warp, DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_0], out _device, out _, out _context);
            result.CheckError();

            stage = "创建 WinRT 采集设备";
            using var dxgi = _device!.QueryInterface<IDXGIDevice>();
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var winrt));
            try { _winrtDevice = ComWrappersSupport.CreateRcwForComObject<IDirect3DDevice>(winrt); }
            finally { Marshal.Release(winrt); }
            stage = "创建窗口采集帧池";
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
            stage = "创建窗口采集会话";
            _session = _pool.CreateCaptureSession(item);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            {
                try { _session.IsCursorCaptureEnabled = false; }
                catch (Exception error) when (IsInteropFailure(error)) { }
            }
            stage = "订阅窗口采集事件";
            item.Closed += OnClosed;
            _watchingClosure = true;
            _pool.FrameArrived += OnFrame;
            _watchingFrames = true;
            stage = "启动窗口采集会话";
            _session.StartCapture();
        }
        catch (Exception error)
        {
            Dispose();
            if (error is not WindowCaptureFailure && IsInteropFailure(error))
                throw new WindowCaptureFailure(stage, error);
            throw;
        }
    }

    private static bool IsInteropFailure(Exception error) =>
        error is COMException or InvalidCastException or SharpGen.Runtime.SharpGenException
            or InvalidOperationException or NotImplementedException;

    private static unsafe GraphicsCaptureItem CreateForWindow(nint window)
    {
        // The desktop HWND interop factory is available on Windows 10 1903.
        // Slot 3 is CreateForWindow, immediately after IUnknown.
        var iidInterop = new Guid("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
        using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem", iidInterop);
        var native = factory.ThisPtr;
        var create = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)native)[3];
        var iidItem = new Guid("79c3f95b-31f7-4ec2-a464-632ef5d30760");
        nint item = 0;
        Marshal.ThrowExceptionForHR(create(native, window, &iidItem, &item));
        if (item == 0) throw new InvalidOperationException("采集接口未返回目标窗口对象。");
        try { return ComWrappersSupport.CreateRcwForComObject<GraphicsCaptureItem>(item); }
        finally { Marshal.Release(item); }
    }

    private void OnClosed(GraphicsCaptureItem sender, object args)
    {
        lock (_frameGate)
        {
            if (_disposed) return;
            _closed = true;
            _frameReady.Set();
        }
    }

    private void OnFrame(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_frameGate)
        {
            if (_disposed || _closed) return;
            try
            {
                // Discard superseded images without doing GPU readback on the capture thread.
                while (sender.TryGetNextFrame() is { } next)
                {
                    // Callback arrival time alone cannot distinguish an older
                    // surface from a fresh sample during a camera turn.
                    long ticks;
                    try { ticks = next.SystemRelativeTime.Ticks; }
                    catch { next.Dispose(); throw; }
                    if (ticks > 0 && _lastSourceTicks is long prior && ticks <= prior)
                    {
                        next.Dispose();
                        continue;
                    }
                    if (ticks > 0) _lastSourceTicks = ticks;
                    _latest?.Dispose();
                    _latest = next;
                    _received = Stopwatch.GetTimestamp();
                    _frameReady.Set();
                }
            }
            catch (Exception error) when (IsInteropFailure(error))
            {
                _frameFailure = new WindowCaptureFailure("接收窗口采集帧", error);
                _closed = true;
                _frameReady.Set();
            }
        }
    }

    public Mat Capture(Func<int, int, Rect> cropForFrame, CancellationToken ct, bool fresh)
        => Capture(cropForFrame, ct, fresh, out _);

    internal Mat Capture(Func<int, int, Rect> cropForFrame, CancellationToken ct, bool fresh, out long receivedAt)
    {
        receivedAt = 0;
        lock (_copyGate)
        {
            var started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3))
            {
                ct.ThrowIfCancellationRequested();
                Direct3D11CaptureFrame? frame;
                long received;
                lock (_frameGate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_frameFailure is not null) throw _frameFailure;
                    if (_closed) throw new WindowCaptureFailure("原神捕获窗口已关闭或捕获会话已失效。");
                    frame = _latest;
                    received = _received;
                    _latest = null;
                }

                using (frame)
                {
                    if (frame is not null && Stopwatch.GetElapsedTime(received) < TimeSpan.FromMilliseconds(500))
                    {
                        // Carry the timestamp of this particular WGC callback through
                        // GPU readback and recognition, even if another frame arrives.
                        receivedAt = Environment.TickCount64 - (long)Stopwatch.GetElapsedTime(received).TotalMilliseconds;
                        var size = frame.ContentSize;
                        var crop = cropForFrame(size.Width, size.Height);
                        Mat next;
                        try { next = ReadFrame(frame, crop); }
                        catch (Exception error) when (IsInteropFailure(error))
                        {
                            throw new WindowCaptureFailure("读取窗口采集帧", error);
                        }
                        _current?.Dispose();
                        if (fresh)
                        {
                            _current = null;
                            return next; // sole owner, no full-frame cache or copy during movement
                        }
                        _current = next;
                        _currentCrop = crop;
                        _currentSize = new Size(size.Width, size.Height);
                        _currentReceived = Stopwatch.GetTimestamp();
                        return _current.Clone();
                    }
                }

                // Capture callbacks and sequential consumers can share a very recent window image.
                if (!fresh && _current is not null && Stopwatch.GetElapsedTime(_currentReceived) < TimeSpan.FromMilliseconds(70)
                    && cropForFrame(_currentSize.Width, _currentSize.Height) == _currentCrop)
                    return _current.Clone();
                _frameReady.WaitOne(25);
            }
            throw new TimeoutException("未收到新鲜的原神窗口帧。");
        }
    }

    private Mat ReadFrame(Direct3D11CaptureFrame frame, Rect crop)
    {
        using var source = GetTexture(frame.Surface);
        var desc = source.Description;
        if (crop.Right > desc.Width || crop.Bottom > desc.Height)
            throw new WindowGeometryFailure("原神窗口尺寸在截图时发生了变化。");

        if (_staging is null || _staging.Description.Width != desc.Width || _staging.Description.Height != desc.Height)
        {
            _staging?.Dispose();
            _staging = null;
            desc.Usage = ResourceUsage.Staging;
            desc.BindFlags = BindFlags.None;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            desc.MiscFlags = ResourceOptionFlags.None;
            _staging = _device!.CreateTexture2D(desc);
        }

        var context = _context!;
        context.CopyResource(_staging, source);
        context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped).CheckError();
        try
        {
            using var bgra = Mat.FromPixelData(crop.Height, crop.Width, MatType.CV_8UC4,
                mapped.DataPointer + checked(crop.Y * (int)mapped.RowPitch + crop.X * 4), mapped.RowPitch);
            var result = new Mat();
            try
            {
                if (crop.Width == GameWindow.Width && crop.Height == GameWindow.Height)
                    Cv2.CvtColor(bgra, result, ColorConversionCodes.BGRA2BGR);
                else
                {
                    using var bgr = new Mat();
                    Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
                    Cv2.Resize(bgr, result, new Size(GameWindow.Width, GameWindow.Height),
                        interpolation: crop.Width > GameWindow.Width ? InterpolationFlags.Area : InterpolationFlags.Linear);
                }
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
        finally { context.Unmap(_staging, 0); }
    }

    private static unsafe ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var native = ((IWinRTObject)surface).NativeObject.ThisPtr;
        var iidAccess = new Guid("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(native, in iidAccess, out var access));
        try
        {
            // IDirect3DDxgiInterfaceAccess.GetInterface is the first method after IUnknown.
            var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)access)[3];
            var iidTexture = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            nint texture = 0;
            Marshal.ThrowExceptionForHR(getInterface(access, &iidTexture, &texture));
            return new ID3D11Texture2D(texture);
        }
        finally { Marshal.Release(access); }
    }

    public void Dispose()
    {
        lock (_copyGate)
        {
            lock (_frameGate)
            {
                if (_disposed) return;
                _disposed = true;
                _latest?.Dispose();
            }
            if (_watchingClosure) _item!.Closed -= OnClosed;
            if (_watchingFrames) _pool!.FrameArrived -= OnFrame;
            _session?.Dispose();
            _pool?.Dispose();
            _current?.Dispose();
            _staging?.Dispose();
            _winrtDevice?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
            _frameReady.Dispose();
        }
    }

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
