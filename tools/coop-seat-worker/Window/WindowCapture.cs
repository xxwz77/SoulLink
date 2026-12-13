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

internal sealed class WindowCapture : IDisposable
{
    private readonly object _frameGate = new();
    private readonly object _copyGate = new();
    private readonly AutoResetEvent _frameReady = new(false);
    private readonly GraphicsCaptureItem _item;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDirect3DDevice? _winrtDevice;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private Direct3D11CaptureFrame? _latest;
    private long _received;
    private ID3D11Texture2D? _staging;
    private Mat? _current;
    private Rect _currentCrop;
    private Size _currentSize;
    private long _currentReceived;
    private bool _closed;
    private bool _disposed;

    public WindowCapture(nint window)
    {
        if (!GraphicsCaptureSession.IsSupported())
            throw new InvalidOperationException("当前 Windows 会话不支持游戏窗口捕获。");
        _item = GraphicsCaptureItem.TryCreateFromWindowId(new Windows.UI.WindowId((ulong)window))
            ?? throw new InvalidOperationException("无法建立原神窗口捕获。");
        try
        {
            var result = D3D11.D3D11CreateDevice(0, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0], out _device, out _, out _context);
            if (result.Failure)
                result = D3D11.D3D11CreateDevice(0, DriverType.Warp, DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_0], out _device, out _, out _context);
            result.CheckError();

            using var dxgi = _device!.QueryInterface<IDXGIDevice>();
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var winrt));
            try { _winrtDevice = ComWrappersSupport.CreateRcwForComObject<IDirect3DDevice>(winrt); }
            finally { Marshal.Release(winrt); }
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _item.Size);
            _session = _pool.CreateCaptureSession(_item);
            try { _session.IsCursorCaptureEnabled = false; } catch (COMException) { }
            _item.Closed += OnClosed;
            _pool.FrameArrived += OnFrame;
            _session.StartCapture();
        }
        catch
        {
            Dispose();
            throw;
        }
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
                var next = sender.TryGetNextFrame();
                if (next is null) return;
                _latest?.Dispose();
                _latest = next;
                _received = Stopwatch.GetTimestamp();
                _frameReady.Set();
            }
            catch (COMException)
            {
                _closed = true;
                _frameReady.Set();
            }
        }
    }

    public Mat Capture(Func<int, int, Rect> cropForFrame, CancellationToken ct)
    {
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
                    if (_closed) throw new InvalidOperationException("原神捕获窗口已关闭或捕获会话已失效。");
                    frame = _latest;
                    received = _received;
                    _latest = null;
                }

                using (frame)
                {
                    if (frame is not null && Stopwatch.GetElapsedTime(received) < TimeSpan.FromMilliseconds(500))
                    {
                        var size = frame.ContentSize;
                        var crop = cropForFrame(size.Width, size.Height);
                        var next = ReadFrame(frame, crop);
                        _current?.Dispose();
                        _current = next;
                        _currentCrop = crop;
                        _currentSize = new Size(size.Width, size.Height);
                        _currentReceived = Stopwatch.GetTimestamp();
                        return _current.Clone();
                    }
                }

                // Capture callbacks and sequential consumers can share a very recent window image.
                if (_current is not null && Stopwatch.GetElapsedTime(_currentReceived) < TimeSpan.FromMilliseconds(70)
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
            throw new InvalidOperationException("原神窗口尺寸在截图时发生了变化。");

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
            _item.Closed -= OnClosed;
            if (_pool is not null) _pool.FrameArrived -= OnFrame;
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
