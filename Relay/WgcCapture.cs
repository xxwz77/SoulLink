using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace SoulLink.Relay
{
#if WGC
    /// <summary>
    /// Windows.Graphics.Capture（WGC）抓屏后端。
    ///
    /// ★ 只在版本化 TFM（net11.0-windows10.0.26100.0，csproj 定义 WGC 符号）下有实现；
    ///   无版本 TFM 下本文件被 #if WGC 排除（不碰 WinRT，给 tools 引用用）。
    ///
    /// ★ 设计（2026-11-23 黑闪根治，对齐 BGI GraphicsCaptureV2.cs 检出模型）：
    ///   · A（stash 帧对象而非纹理裸指针）：WGC 帧池 buffer 的检出语义挂在帧对象上，
    ///     帧对象存活期=检出期，DWM 不会复写该 buffer；消费侧检出期内 CopyResource 到
    ///     私有 _gpuTexture 后立即 Dispose 检入，读回只面向私有纹理。
    ///   · B（Recreate 状态机 + 帧池代数 + IsIconic + 泵线程）：ContentSize 变化检测，
    ///     WinRT 对象线程亲和（Win10 跨线程 Recreate 抛 RPC_E_WRONG_THREAD）统一路由泵线程。
    ///   · E（黑帧过滤降级为 warmup 门）：仅会话首 30 帧丢弃全黑过渡帧，稳态放行真实暗内容。
    ///   · 帧池容量 2 + 到达即取（TryGetNextFrame）。
    ///   · CreateForWindow 优先，CreateForMonitor 降级；运行时失败也降级。
    ///   · 生命周期：引用计数 = 观众数 + (录制?1:0)，归零后 30 秒宽限再停。
    /// </summary>
    internal sealed class WgcCapture(bool reuseUnchangedBgra = false, bool capturePrimaryDisplay = false) : IScreenCapture, IDisposable
    {
        public string Name => "WGC";

        // ── 生命周期 ───────────────────────────────────────────────────────
        private readonly object _lifeGate = new();
        private int _refCount;
        private CancellationTokenSource? _graceCts;
        private volatile bool _running;
        public bool IsActive => _running;
        internal SharedVideoFrame.Target ShareTarget
        {
            get
            {
                if (capturePrimaryDisplay)
                {
                    var monitor = MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY);
                    return monitor != IntPtr.Zero && (!_running || _monitor == monitor)
                        ? new(SharedVideoFrame.Source.WgcMonitor, monitor) : default;
                }
                return _running && _hWnd != IntPtr.Zero ? new(SharedVideoFrame.Source.WgcWindow, _hWnd) : default;
            }
        }
        private volatile bool _disposed;
        // 编码线程只比较已拷入私有纹理的帧。FrameArrived 可在取到共享句柄后立即发布下一帧。
        public long FrameSequence => Volatile.Read(ref _textureRevision);
        private long _lastBlackFrameLog;

        /// <summary>
        /// ★ P1-A2：抓屏区域左上角在虚拟桌面的物理像素坐标（网页 0~1 坐标反算基准）。
        /// 窗口捕获取窗口 rect（实时，窗口拖动后立即正确）；monitor 捕获取主显示器 rcMonitor。
        /// </summary>
        private bool TryGetCaptureOrigin(out int x, out int y)
        {
            x = y = 0;
            if (_hWnd != IntPtr.Zero)
            {
                if (!GetWindowRect(_hWnd, out RECT r)) return false;
                x = r.Left; y = r.Top;
                return true;
            }
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            var monitor = _monitor != IntPtr.Zero ? _monitor : MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY);
            if (!GetMonitorInfo(monitor, ref info)) return false;
            x = info.rcMonitor.Left; y = info.rcMonitor.Top;
            return true;
        }

        /// <summary>★ P1-A2：抓屏区域左上角的虚拟桌面物理 X。</summary>
        public int CaptureOriginX { get { TryGetCaptureOrigin(out int x, out _); return x; } }

        /// <summary>★ P1-A2：抓屏区域左上角的虚拟桌面物理 Y。</summary>
        public int CaptureOriginY { get { TryGetCaptureOrigin(out _, out int y); return y; } }

        /// <summary>★ P0-H：WGC 设备所在 GPU 的 VendorId（0=未建立）。供编码器路由与零拷贝门控。</summary>
        public uint CaptureAdapterVendorId { get { lock (_captureGate) return _captureAdapterVendorId; } }

        /// <summary>★ P0-H：WGC 设备所在 GPU 名称（日志用）。</summary>
        public string CaptureAdapterName { get { lock (_captureGate) return _captureAdapterName; } }
        private uint _captureAdapterVendorId;
        private string _captureAdapterName = "";

        private ID3D11Device? _device;
        private ID3D11DeviceContext? _context;
        private Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice? _winrtDevice;
        private Windows.Graphics.Capture.Direct3D11CaptureFramePool? _pool;
        private Windows.Graphics.Capture.GraphicsCaptureSession? _session;
        private Windows.Graphics.Capture.GraphicsCaptureItem? _captureItem;

        // ★ A：stash 帧对象（而非纹理裸指针）——WGC 帧池 buffer 的检出语义挂在帧对象上，
        //   帧对象存活期内 buffer 不被 DWM 复写。stash 帧对象 = 持有检出期。
        private readonly WgcFrameSlot<Windows.Graphics.Capture.Direct3D11CaptureFrame> _frames = new();
        private Windows.Foundation.TypedEventHandler<Windows.Graphics.Capture.Direct3D11CaptureFramePool, object>? _frameHandler;

        // ★ A：私有 GPU 纹理（尺寸=池尺寸）。消费侧检出期内 CopyResource 写入，读回只面向它。
        private ID3D11Texture2D? _gpuTexture;
        private int _gpuWidth, _gpuHeight;
        private long _gpuFrameTs;           // _gpuTexture 内容对应的帧时间戳（0=无有效帧）
        private long _textureRevision;
        private long _readbackRevision;
        private byte[]? _readbackPixels;
        private readonly Readback _readback = new();

        // ★ B：帧池真实尺寸（item.Size，非 ContentSize）
        private Windows.Graphics.SizeInt32 _poolSize;
        private IntPtr _hWnd;               // 捕获目标窗口句柄（monitor 降级时为 0，跳过 IsIconic 保护）
        private IntPtr _monitor;

        // 消费侧串行化（单飞闸门）：CaptureBgra/CaptureJpeg 与 Stop 销毁 _gpuTexture 互斥
        private readonly object _captureGate = new();

        // ★ B：WGC 泵线程（WinRT 对象线程亲和：Win10 上跨线程 Recreate 抛 RPC_E_WRONG_THREAD）
        private WgcPump? _pump;
        private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(2);

        // ★ E：warmup 门诊断计数
        private long _droppedBlackFrames;

        /// <summary>引用计数 +1（观众连接/录制开始）。</summary>
        public void AddRef()
        {
            lock (_lifeGate)
            {
                if (_disposed) return;
                _refCount++;
                _graceCts?.Cancel();
                _graceCts = null;
                Start();
            }
        }

        public void Release()
        {
            lock (_lifeGate)
            {
                if (_disposed || _refCount == 0 || --_refCount != 0) return;
                _graceCts = new CancellationTokenSource();
                _ = StopAfterGraceAsync(_graceCts);
            }
        }

        private async Task StopAfterGraceAsync(CancellationTokenSource grace)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), grace.Token).ConfigureAwait(false);
                lock (_lifeGate)
                {
                    if (_refCount != 0 || _graceCts != grace) return;
                    _graceCts = null;
                    Stop();
                }
            }
            catch (OperationCanceledException) { }
            finally { grace.Dispose(); }
        }

        // Called under _lifeGate. A timed out native call may still own this instance.
        private void Start()
        {
            if (_disposed || _running || _pump is { Finished: false }) return;
            var pump = new WgcPump(StopOnPumpThread);
            _pump = pump;
            try
            {
                pump.Start();
                pump.Invoke(() => StartOnPumpThread(pump), DispatchTimeout);
                _running = true;
            }
            catch (Exception error)
            {
                pump.Close(TimeSpan.Zero);
                RelayAgent.LogQuiet("[capture] WGC 启动失败：" + error.GetType().Name);
            }
        }

        private void StartOnPumpThread(WgcPump pump)
        {
            if (!CreateDevice())
                throw new InvalidOperationException("D3D11 设备失败");

            // ★ P0-H：记录 WGC 设备所在 GPU（供编码器路由与零拷贝门控）
            try
            {
                using var dxgi = _device!.QueryInterface<IDXGIDevice>();
                using var adapter = dxgi.GetAdapter();
                using var a1 = adapter.QueryInterface<IDXGIAdapter1>();
                var d1 = a1.Description1;
                _captureAdapterVendorId = d1.VendorId;
                _captureAdapterName = d1.Description.Trim();
            }
            catch { }

            // 原生 ID3D11Device → WinRT IDirect3DDevice
            using var dxgiDevice = _device!.QueryInterface<IDXGIDevice>();
            int hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out IntPtr winrtPtr);
            if (hr < 0) throw new InvalidOperationException("CreateDirect3D11DeviceFromDXGIDevice 失败 0x" + hr.ToString("X8"));
            try { _winrtDevice = WinRT.ComWrappersSupport.CreateRcwForComObject<Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice>(winrtPtr); }
            finally { Marshal.Release(winrtPtr); }

            var item = CreateCaptureItem(out var window, out var monitor)
                ?? throw new InvalidOperationException("无捕获目标");
            _captureItem = item;
            _hWnd = window;
            _monitor = monitor;

            // 帧池必须与捕获目标的实际尺寸一致；前台窗口小于整屏时用整屏会产生空帧/黑帧。
            int w = item.Size.Width, h = item.Size.Height;
            if (w <= 0 || h <= 0) throw new InvalidOperationException("捕获目标尺寸无效");
            _poolSize = new Windows.Graphics.SizeInt32 { Width = w, Height = h };

            _pool = Windows.Graphics.Capture.Direct3D11CaptureFramePool.CreateFreeThreaded(
                _winrtDevice,
                Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                _poolSize);

            _session = _pool.CreateCaptureSession(item);

            // 版本检测后应用属性
            TrySetIsBorderRequired(_session, false);
            // ★ P0（2026-11-24，AUDIT-20261124-03 §4.1 C1）：光标由系统合成进视频帧
            //   （Sunshine display_wgc.cpp 同款默认行为）；网页端已删虚拟蓝球，依赖帧内光标。
            //   远端应用全屏隐藏光标（游戏视频）时帧内光标自动消失，是正确行为而非回退。
            if (TrySetCursorCaptureEnabled(_session, true))
                RelayAgent.LogQuiet("[capture] WGC 光标合成（IsCursorCaptureEnabled=true）已生效");
            TrySetMinUpdateInterval(_session, TimeSpan.Zero);

            if (pump.Closing) return;
            _frames.Reset(pump);
            _frameHandler = (sender, _) => OnFrameArrived(pump, sender);
            _pool.FrameArrived += _frameHandler;

            _session.StartCapture();
            RelayAgent.LogQuiet("[capture] WGC 建立成功：" + w + "x" + h);
        }

        /// <summary>
        /// ★ A：FrameArrived 回调（帧池内部工作线程）——只做帧对象检出/检入（WinRT 轻量操作），
        /// 不触碰 D3D11 设备上下文。stash 帧对象（非纹理裸指针），被替换的旧帧立即 Dispose 检入。
        /// </summary>
        private void OnFrameArrived(WgcPump pump, Windows.Graphics.Capture.Direct3D11CaptureFramePool sender)
        {
            try
            {
                while (!pump.Closing && _frames.TryBegin(pump, out var epoch))
                {
                    var frame = sender.TryGetNextFrame();
                    if (frame == null || !_frames.Publish(epoch, frame)) return;
                }
            }
            catch { }
        }

        private void Stop()
        {
            _running = false;
            if (_pump?.Close(DispatchTimeout) == false)
                RelayAgent.LogQuiet("[capture] WGC 停止超时，泵线程返回后将继续释放资源");
        }

        private void StopOnPumpThread()
        {
            lock (_captureGate)
            {
                try { _frames.Reset(null); } catch { }
                try { if (_pool != null && _frameHandler != null) _pool.FrameArrived -= _frameHandler; } catch { }
                _frameHandler = null;
                try { _session?.Dispose(); } catch { }
                _session = null;
                try { _pool?.Dispose(); } catch { }
                _pool = null;
                ResetTextures();
                try { _winrtDevice?.Dispose(); } catch { }
                _winrtDevice = null;
                try { _context?.Dispose(); } catch { }
                try { _device?.Dispose(); } catch { }
                _context = null;
                _device = null;
                _captureItem = null;
                _monitor = _hWnd = IntPtr.Zero;
                _captureAdapterVendorId = 0;
                _captureAdapterName = "";
            }
        }

        private static Windows.Graphics.Capture.GraphicsCaptureItem? TryCreateFromWindowId(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            try { return Windows.Graphics.Capture.GraphicsCaptureItem.TryCreateFromWindowId(new Windows.UI.WindowId((ulong)hwnd)); }
            catch { return null; }
        }

        private Windows.Graphics.Capture.GraphicsCaptureItem? CreateCaptureItem(out IntPtr window, out IntPtr monitor)
        {
            window = IntPtr.Zero;
            monitor = IntPtr.Zero;
            if (capturePrimaryDisplay)
            {
                monitor = MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY);
                return monitor == IntPtr.Zero ? null : CreateForMonitor(monitor);
            }

            window = GetForegroundWindow();
            var item = TryCreateFromWindowId(window);
            if (item != null) return item;
            window = IntPtr.Zero;
            return TryCreateFromMonitor();
        }

        [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IGraphicsCaptureItemInterop
        {
            IntPtr CreateForWindow(IntPtr window, in Guid iid);
            IntPtr CreateForMonitor(IntPtr monitor, in Guid iid);
        }

        private static Windows.Graphics.Capture.GraphicsCaptureItem CreateForMonitor(IntPtr monitor)
        {
            using var factory = WinRT.ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem",
                typeof(IGraphicsCaptureItemInterop).GUID);
            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factory.ThisPtr);
            var item = interop.CreateForMonitor(monitor, new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"));
            try { return WinRT.ComWrappersSupport.CreateRcwForComObject<Windows.Graphics.Capture.GraphicsCaptureItem>(item); }
            finally { Marshal.Release(item); }
        }

        private static Windows.Graphics.Capture.GraphicsCaptureItem? TryCreateFromMonitor()
        {
            try { return Windows.Graphics.Capture.GraphicsCaptureItem.TryCreateFromDisplayId(new Windows.Graphics.DisplayId(0)); }
            catch { return null; }
        }

        private bool CreateDevice()
        {
            try
            {
                var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
                var hr = Vortice.Direct3D11.D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels, out var device, out _, out var context);
                if (!hr.Success || device == null || context == null)
                {
                    context?.Dispose();
                    device?.Dispose();
                    hr = Vortice.Direct3D11.D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Warp, DeviceCreationFlags.BgraSupport, levels, out device, out _, out context);
                }
                _device = device;
                _context = context;
                return hr.Success && device != null && context != null;
            }
            catch { return false; }
        }

        // ── 消费侧 ─────────────────────────────────────────────────────────
        /// <summary>实时原始帧：消费侧检出期内拷贝到私有纹理，读回只面向私有纹理。</summary>
        public byte[]? CaptureBgra(out int width, out int height)
            => ConsumeBgra(true, out width, out height);

        /// <summary>
        /// 零拷贝（阶段B）：每帧先消费 stash 帧（检出 → CopyResource 到私有 _gpuTexture → 检入），
        /// 再返回私有纹理（B8G8R8A8，已在显存）的跨设备共享句柄，不读回 CPU。
        /// ★ P0-F(D03)：私有 _gpuTexture 只在消费 stash 时更新——若零拷贝不消费 stash，
        ///   编码器会永远编码同一张旧帧（画面冻结/重复）。本方法因此必须每帧 ConsumeStash。
        /// 无有效帧时返回 false（sharedHandle=0，width/height=0），调用方回退 CPU。
        /// </summary>
        public bool TryCaptureBgraTexture(out IntPtr sharedHandle, out int width, out int height)
        {
            sharedHandle = IntPtr.Zero; width = 0; height = 0;
            ReopenChangedPrimaryMonitor();
            if (!_running) return false;
            lock (_captureGate)
            {
                if (!_running) return false;
                // ★ P0-F(D03)：先消费 stash（CopyResource 到私有纹理），零拷贝拿到的才是新帧
                ConsumeStash();
                var gpuTex = _gpuTexture;
                if (gpuTex == null || _gpuFrameTs == 0) return false;
                // 跨设备共享前 Flush：保证本设备 CopyResource 结果对编码设备可见
                try { _context?.Flush(); } catch { }
                try
                {
                    using var dxgiRes = gpuTex.QueryInterface<IDXGIResource>();
                    sharedHandle = dxgiRes.SharedHandle;
                    if (sharedHandle == IntPtr.Zero) return false;
                }
                catch { return false; }
                width = _gpuWidth; height = _gpuHeight;
                return true;
            }
        }

        /// <summary>
        /// 抓一帧 JPEG（截图路径）。常驻会话运行时读私有纹理；无常驻则临时单帧抓取。
        /// </summary>
        public byte[]? CaptureJpeg(int quality, out int width, out int height)
        {
            width = 0; height = 0;
            if (_running)
            {
                var bgra = ConsumeBgra(false, out width, out height);
                return bgra == null ? null : StillCaptureImage.EncodeOpaqueJpeg(bgra, width, height, quality);
            }
            // 无常驻 → 临时单帧抓取
            var pixels = CaptureStillBgra(CancellationToken.None);
            width = pixels.Width;
            height = pixels.Height;
            return pixels.Bgra == null ? null : StillCaptureImage.EncodeOpaqueJpeg(pixels.Bgra, width, height, quality);
        }

        /// <summary>
        /// 取走 stash 帧 → 检出期内 CopyResource 到私有 _gpuTexture → 检入 → 读回私有纹理。
        /// ensureRunning=true 时（视频线程）无会话则启动；false 时（快照）无会话返回 null。
        /// </summary>
        private byte[]? ConsumeBgra(bool ensureRunning, out int width, out int height)
        {
            width = 0; height = 0;
            ReopenChangedPrimaryMonitor();
            if (ensureRunning && !_running)
            {
                lock (_lifeGate)
                {
                    if (_disposed) return null;
                    if (_refCount == 0) AddRef();
                    else Start();
                }
            }
            if (!_running) return null;

            lock (_captureGate)
            {
                if (!_running) return null;
                // 阶段0：取走 stash 帧（到达线程写的最新帧），检出期内拷贝到私有纹理后检入
                ConsumeStash();

                var device = _device;
                var context = _context;
                var gpuTex = _gpuTexture;
                if (gpuTex == null || device == null || context == null || _gpuFrameTs == 0)
                    return null;   // 尚未收到有效帧

                width = _gpuWidth; height = _gpuHeight;
                if (reuseUnchangedBgra && _readbackPixels != null && _readbackRevision == _textureRevision)
                    return _readbackPixels;
                var bgra = _readback.Read(device, context, gpuTex, width, height);
                if (bgra == null)
                {
                    _readbackPixels = null;
                    width = height = 0;
                    return null;
                }

                // ★ E：warmup 门——仅会话首 30 帧丢弃全黑过渡帧（DWM 起始黑过渡）；
                //   稳态放行真实暗内容（不误杀加载/暗场），只计数 + 节流日志。
                if (_frames.Sequence < 30 && IsMostlyBlack(bgra, width, height))
                {
                    _droppedBlackFrames++;
                    long now = Environment.TickCount64;
                    if (now - _lastBlackFrameLog >= 5000)
                    {
                        _lastBlackFrameLog = now;
                        RelayAgent.LogQuiet("[capture] WGC warmup 丢弃黑帧（seq=" + FrameSequence + " dropped=" + _droppedBlackFrames + "）");
                    }
                    width = height = 0;
                    return null;
                }
                if (reuseUnchangedBgra)
                {
                    _readbackPixels = bgra;
                    _readbackRevision = _textureRevision;
                }
                return bgra;
            }
        }

        private void ReopenChangedPrimaryMonitor()
        {
            if (!capturePrimaryDisplay || !_running || _monitor == MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY)) return;
            lock (_lifeGate)
            {
                if (!_running || _monitor == MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY)) return;
                Stop();
                Start();
            }
        }

        /// <summary>
        /// ★ P0-F(D03)：阶段0——取走 stash 帧（到达线程写的最新帧），检出期内 CopyResource 到
        /// 私有 _gpuTexture 后检入。CPU 读回路径与零拷贝路径共用本方法，保证 _gpuTexture
        /// 无论哪条路径消费都保持最新。
        /// </summary>
        private void ConsumeStash()
        {
            var frame = _frames.Take();
            if (frame == null) return;
            try { ProcessStashedFrame(ref frame); }
            catch { ResetTextures(); }
            finally { frame?.Dispose(); }
        }

        private void ProcessStashedFrame(ref Windows.Graphics.Capture.Direct3D11CaptureFrame? frame)
        {
            if (frame == null) return;
            var contentSize = frame.ContentSize;

            // ★ B：ContentSize 变化 → Recreate + 帧池代数自增（FFmpeg gfxcapture 同款）
            if (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height)
            {
                // 最小化窗口的 ContentSize 会缩成图标尺寸，此时不 Recreate：保留旧资源与缓存帧，
                // 窗口还原后尺寸再变化时自然恢复
                if (_hWnd != IntPtr.Zero && IsIconic(_hWnd)) return;

                var pool = _pool;
                var winrtDevice = _winrtDevice;
                var pump = _pump;
                if (pool == null || winrtDevice == null || pump == null) return;

                try
                {
                    // Return all checked-out buffers before Recreate. Frame callbacks that
                    // started before this reset can no longer publish into the new pool.
                    _frames.Reset(null);
                    var old = frame;
                    frame = null;
                    old.Dispose();
                    pump.Invoke(() => pool.Recreate(winrtDevice,
                        Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, contentSize), DispatchTimeout);
                    _frames.Reset(pump);
                }
                catch (Exception e)
                {
                    _running = false;
                    pump.Close(TimeSpan.Zero);
                    // Recreate 失败必须响亮：作废私有纹理与时间戳，让上层感知（返回空），下帧重试
                    ResetTextures();
                    RelayAgent.LogQuiet("[capture] WGC Recreate 失败：" + e.GetType().Name + "：" + e.Message);
                    return;
                }

                RelayAgent.LogQuiet("[capture] WGC Recreate：" + _poolSize.Width + "x" + _poolSize.Height
                    + " -> " + contentSize.Width + "x" + contentSize.Height);
                _poolSize = contentSize;
                ResetTextures();
                // 本帧 surface 仍是 Recreate 前旧尺寸，跳过，待新尺寸帧到达再渲染
                return;
            }

            // 检出期内：帧 Surface → 私有纹理（CopyResource 0.1ms 级；源=池尺寸，目标=池尺寸恒一致）
            using var srcTex = GetSurfaceTexture(frame);
            if (srcTex == null) return;
            EnsureGpuTexture(contentSize.Width, contentSize.Height);
            var gpuTex = _gpuTexture;
            var context = _context;
            if (gpuTex == null || context == null) return;
            context.CopyResource(gpuTex, srcTex);
            _textureRevision++;
            _gpuFrameTs = frame.SystemRelativeTime.Ticks;
        }

        // Called under _captureGate. A resize or device restart retires both sides of the copy.
        private void ResetTextures()
        {
            _readback.Dispose();
            _readbackPixels = null;
            _gpuFrameTs = 0;
            _gpuWidth = _gpuHeight = 0;
            try { _gpuTexture?.Dispose(); } catch { }
            _gpuTexture = null;
        }

        /// <summary>私有 GPU 纹理（DEFAULT usage，尺寸=池尺寸），尺寸变化时惰性重建。</summary>
        private void EnsureGpuTexture(int width, int height)
        {
            if (_gpuTexture != null && _gpuWidth == width && _gpuHeight == height) return;
            ResetTextures();
            var device = _device;
            if (device == null || width <= 0 || height <= 0) return;
            _gpuTexture = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.None,
                // ★ 零拷贝：Shared 使本纹理可被同进程其他 D3D11 设备打开（跨设备 CopyResource）。
                //   不影响现有 CopyResource/读回路径。
                MiscFlags = ResourceOptionFlags.Shared
            });
            _gpuWidth = width; _gpuHeight = height;
        }

        /// <summary>帧 Surface → ID3D11Texture2D（AddRef 过，调用方 using 释放）。</summary>
        private static ID3D11Texture2D? GetSurfaceTexture(Windows.Graphics.Capture.Direct3D11CaptureFrame frame)
        {
            try
            {
                var surface = frame.Surface;
                IntPtr surfNative = ((WinRT.IWinRTObject)surface).NativeObject.ThisPtr;
                Guid iidAccess = new Guid("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
                if (Marshal.QueryInterface(surfNative, in iidAccess, out IntPtr pAccess) < 0 || pAccess == IntPtr.Zero) return null;
                try
                {
                    var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(pAccess);
                    Guid iidTex = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                    if (access.GetInterface(ref iidTex, out IntPtr texPtr) < 0 || texPtr == IntPtr.Zero) return null;
                    // ★ SharpGen ComObject(IntPtr) 构造不 AddRef（只存指针），Dispose 才 Release：
                    //   此处把 GetInterface 给的 +1 引用转移给包装对象，调用方 using 释放时 Release。
                    //   绝不能再 Marshal.Release(texPtr)，否则 using Dispose 二次释放导致引用计数下溢。
                    return new ID3D11Texture2D(texPtr);
                }
                finally { Marshal.Release(pAccess); }
            }
            catch { return null; }
        }

        /// <summary>只检查 WGC 读回帧；自适应步长保证采样少于10万点，不做逐像素全扫。</summary>
        private static bool IsMostlyBlack(byte[] bgra, int width, int height)
        {
            if (width <= 0 || height <= 0) return false;
            int cellsX = (width + 7) / 8, cellsY = (height + 7) / 8;
            int stride = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(cellsX * (double)cellsY / 90000.0)));
            int samples = 0, black = 0;
            for (int y = 0; y < height; y += 8 * stride)
            for (int x = 0; x < width; x += 8 * stride)
            {
                int p = (y * width + x) * 4;
                samples++;
                if (bgra[p] == 0 && bgra[p + 1] == 0 && bgra[p + 2] == 0) black++;
            }
            return samples > 0 && black * 2 > samples;
        }

        internal StillCaptureImage.Pixels CaptureStillBgra(CancellationToken ct)
        {
            if (_disposed) return default;
            ID3D11Device? device = null;
            ID3D11DeviceContext? context = null;
            IntPtr winrtPtr = IntPtr.Zero;
            try
            {
                var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
                var hr = Vortice.Direct3D11.D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels, out device, out _, out context);
                if (!hr.Success || device == null)
                    hr = Vortice.Direct3D11.D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Warp, DeviceCreationFlags.BgraSupport, levels, out device, out _, out context);
                if (!hr.Success || device == null || context == null) return new(null, Status: StillCaptureStatus.BackendUnavailable);

                using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
                int ch = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out winrtPtr);
                if (ch < 0) return new(null, Status: StillCaptureStatus.BackendUnavailable);
                using var winrtDev = WinRT.ComWrappersSupport.CreateRcwForComObject<Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice>(winrtPtr);

                var item = CreateCaptureItem(out _, out IntPtr monitor);
                if (item == null) return new(null, Status: StillCaptureStatus.BackendUnavailable);

                int w = item.Size.Width, h = item.Size.Height;
                if (w <= 0 || h <= 0) return default;
                if (capturePrimaryDisplay && (!BitBltCapture.TryGetPrimaryMonitorGeometry(out int screenWidth,
                    out int screenHeight, out _, out _) || screenWidth != w || screenHeight != h)) return default;

                using var pool = Windows.Graphics.Capture.Direct3D11CaptureFramePool.CreateFreeThreaded(
                    winrtDev, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 2,
                    new Windows.Graphics.SizeInt32 { Width = w, Height = h });
                using var sess = pool.CreateCaptureSession(item);
                TrySetIsBorderRequired(sess, false);
                TrySetCursorCaptureEnabled(sess, false);
                sess.StartCapture();

                using var readback = new Readback();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                StillCaptureImage.Pixels result = default;
                while (sw.ElapsedMilliseconds < 750)
                {
                    ct.ThrowIfCancellationRequested();
                    using var frame = pool.TryGetNextFrame();
                    if (frame == null) { Thread.Sleep(15); continue; }
                    if (frame.ContentSize.Width != w || frame.ContentSize.Height != h) return default;
                    using var srcTex = GetSurfaceTexture(frame);
                    if (srcTex == null) continue;
                    var bgra = readback.Read(device, context, srcTex, w, h);
                    if (bgra == null) continue;
                    if (capturePrimaryDisplay && monitor != MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY)) return default;
                    if (StillCaptureImage.HasColor(bgra)) return new(bgra, w, h);
                    result = new(null, Status: StillCaptureStatus.Blank);
                }
                return result;
            }
            catch (UnauthorizedAccessException) { return new(null, Status: StillCaptureStatus.DesktopUnavailable); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return new(null, Status: StillCaptureStatus.BackendUnavailable); }
            finally
            {
                if (winrtPtr != IntPtr.Zero) Marshal.Release(winrtPtr);
                context?.Dispose();
                device?.Dispose();
            }
        }

        // The staging surface belongs to the capture instance, never to an encoder. Only
        // tight, immutable snapshots may outlive Unmap or cross a consumer boundary.
        internal sealed class Readback : IDisposable
        {
            private ID3D11Device? _device;
            private int _width, _height;
            internal ID3D11Texture2D? Staging { get; private set; }

            public void Dispose()
            {
                var old = Staging;
                Staging = null;
                _device = null;
                try { old?.Dispose(); } catch { }
            }

            internal byte[]? Read(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D srcTex,
                int width, int height)
            {
                try
                {
                    if (width <= 0 || height <= 0) { Dispose(); return null; }
                    if (Staging == null || !ReferenceEquals(device, _device) || width != _width || height != _height)
                    {
                        Dispose();
                        Staging = device.CreateTexture2D(new Texture2DDescription
                        {
                            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read
                        });
                        _device = device;
                        _width = width; _height = height;
                    }
                    var staging = Staging;
                    context.CopyResource(staging, srcTex);
                    var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        int rowPitch = checked((int)mapped.RowPitch);
                        int stride = checked(width * 4);
                        if (rowPitch < stride || mapped.DataPointer == IntPtr.Zero) throw new InvalidOperationException();
                        var tight = GC.AllocateUninitializedArray<byte>(checked(stride * height));
                        if (rowPitch == stride)
                        {
                            Marshal.Copy(mapped.DataPointer, tight, 0, tight.Length);
                        }
                        else
                        {
                            for (int y = 0; y < height; y++)
                                Marshal.Copy(IntPtr.Add(mapped.DataPointer, checked(y * rowPitch)), tight, y * stride, stride);
                        }
                        return tight;
                    }
                    finally { context.Unmap(staging, 0); }
                }
                catch { Dispose(); return null; }
            }
        }

        // ── 版本检测后的属性设置 ───────────────────────────────────────────
        private static void TrySetIsBorderRequired(Windows.Graphics.Capture.GraphicsCaptureSession s, bool v)
        {
            try { s.IsBorderRequired = v; } catch { }
        }

        private static bool TrySetCursorCaptureEnabled(Windows.Graphics.Capture.GraphicsCaptureSession s, bool v)
        {
            try { s.IsCursorCaptureEnabled = v; return true; }
            catch { return false; }
        }

        private static void TrySetMinUpdateInterval(Windows.Graphics.Capture.GraphicsCaptureSession s, TimeSpan ts)
        {
            try
            {
                var prop = s.GetType().GetProperty("MinUpdateInterval");
                if (prop != null && prop.CanWrite) prop.SetValue(s, ts);
            }
            catch { }
        }

        // ── P/Invoke ────────────────────────────────────────────────────────
        [DllImport("d3d11.dll")]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
        private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public int dwFlags; }

        [ComImport, Guid("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDirect3DDxgiInterfaceAccess { [PreserveSig] int GetInterface([In] ref Guid iid, [Out] out IntPtr pObject); }

        public void Dispose()
        {
            lock (_lifeGate)
            {
                if (_disposed) return;
                _disposed = true;
                _refCount = 0;
                _graceCts?.Cancel();
                _graceCts = null;
                Stop();
            }
        }
    }
#else
    // 无版本 TFM：不引用 WinRT/Vortice。文件为空（类型在版本化 TFM 才有）。
#endif
}
