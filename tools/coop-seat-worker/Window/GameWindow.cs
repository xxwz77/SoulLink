using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OpenCvSharp;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace SoulLink.CoopSeat;

internal sealed class WindowBindingFailure() : InvalidOperationException("当前 Windows 会话需有且仅有一个可验证归属的原神窗口。");

internal sealed partial class GameWindow : IGameFrame, IDisposable
{
    internal const int Width = 1920;
    internal const int Height = 1080;
    private readonly nint _window;
    private readonly uint _pid;
    private readonly SafeProcessHandle _process;
    private readonly CancellationToken _ct;
    private readonly CancellationTokenRegistration _cancelInput;
    private WindowCapture? _capture;
    internal DebugShots? Shots { get; set; }

    private readonly FocusWatcher _focus;
    private readonly object _inputGate = new();
    private readonly object _ocrGate = new();
    private OcrEngine? _ocr;
    private volatile bool _focusLost;
    private volatile bool _disposed;

    public GameWindow(CancellationToken ct, StartupActivation? startup = null)
    {
        ct.ThrowIfCancellationRequested();
        _ct = ct;
        (_window, _pid, _process) = FindWindow();
        try
        {
            startup?.TryActivate(this);
            RequireForeground();
            _focus = new FocusWatcher(_window, OnFocusLost);
            RequireForeground();
            if (!HasKeyboardFocus())
                throw new NavigationFailure("原神窗口尚未获得键盘焦点") { ReasonCode = "window-keyboard" };
            _cancelInput = _ct.Register(ReleaseAll);
        }
        catch
        {
            _capture?.Dispose();
            _focus?.Dispose();

            _process.Dispose();
            throw;
        }
    }

    // Called only at quiescent boundaries. Next capture reopens this window lazily.
    public void SuspendCapture()
    {
        _capture?.Dispose();
        _capture = null;
        lock (_ocrGate) _ocr = null;
    }

    public Mat Capture() => Capture(false);
    public Mat CaptureFresh() => Capture(true);

    private Mat Capture(bool fresh, bool saveDebugScreenshot = true)
        => Capture(fresh, saveDebugScreenshot, out _);

    internal Mat Capture(bool fresh, bool saveDebugScreenshot, out long receivedAt)
    {
        RequireForeground();
        Mat frame;
        try { frame = (_capture ??= new WindowCapture(_window)).Capture(ClientCrop, _ct, fresh, out receivedAt); }
        catch (TimeoutException)
        {
            RequireForeground();
            throw;
        }
        try
        {
            RequireForeground();
            if (saveDebugScreenshot) Shots?.Observe(frame);
            ActionFrames.Offer(frame, receivedAt);
            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    public IReadOnlyList<OcrWord> ReadText(Mat bgr, Rect area)
    {
        _ct.ThrowIfCancellationRequested();
        if (area.Width <= 0 || area.Height <= 0 || area.X < 0 || area.Y < 0
            || area.Right > bgr.Width || area.Bottom > bgr.Height)
            throw new ArgumentOutOfRangeException(nameof(area));

        using var cropped = new Mat(bgr, area);
        using var enlarged = new Mat();
        using var bgra = new Mat();
        int scale = Math.Max(1, Math.Min(2, (int)OcrEngine.MaxImageDimension / Math.Max(area.Width, area.Height)));
        Cv2.Resize(cropped, enlarged, new Size(area.Width * scale, area.Height * scale),
            interpolation: InterpolationFlags.Cubic);
        Cv2.CvtColor(enlarged, bgra, ColorConversionCodes.BGR2BGRA);
        var bytes = new byte[checked(bgra.Width * bgra.Height * 4)];
        Marshal.Copy(bgra.Data, bytes, 0, bytes.Length);
        using var writer = new DataWriter();
        writer.WriteBytes(bytes);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(),
            BitmapPixelFormat.Bgra8, bgra.Width, bgra.Height);
        lock (_ocrGate)
        {
            _ocr ??= OcrEngine.AvailableRecognizerLanguages.FirstOrDefault(x =>
                    x.LanguageTag.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase)
                    || x.LanguageTag.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)) is Language chinese
                ? OcrEngine.TryCreateFromLanguage(chinese)
                : OcrEngine.TryCreateFromUserProfileLanguages();
            if (_ocr is null) throw new NavigationFailure("当前 Windows 会话缺少 OCR 语言包");
            var result = _ocr.RecognizeAsync(bitmap).AsTask().GetAwaiter().GetResult();
            _ct.ThrowIfCancellationRequested();
            return result.Lines.SelectMany(line => line.Words).Select(word =>
                new OcrWord(word.Text, area.X + (int)Math.Floor(word.BoundingRect.X / scale),
                    area.Y + (int)Math.Floor(word.BoundingRect.Y / scale),
                    (int)Math.Ceiling(word.BoundingRect.Width / scale),
                    (int)Math.Ceiling(word.BoundingRect.Height / scale))).ToArray();
        }
    }

    private void RequireForeground()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ct.ThrowIfCancellationRequested();
        if (!_focusLost && GetForegroundWindow() == _window && !IsIconic(_window)
            && GetWindowThreadProcessId(_window, out var pid) != 0 && pid == _pid
            && WaitForSingleObject(_process, 0) == 0x102)
            return;
        OnFocusLost();
        throw new NavigationFailure("绑定的原神窗口已关闭或不在前台")
        {
            ReasonCode = IsIconic(_window) ? "window-minimized" : "window-focus-lost"
        };
    }

    private void OnFocusLost()
    {
        _focusLost = true;
        ReleaseAll();
    }

    private Rect ClientCrop(int width, int height)
    {
        using var dpi = new DpiScope();
        var (client, origin) = ClientBounds();
        if (width == client.Width && height == client.Height) return client;
        if (DwmGetWindowAttribute(_window, 9, out var dwm, Marshal.SizeOf<NativeRect>()) == 0
            && TryCrop(dwm, width, height, origin, client, out var crop)) return crop;
        if (GetWindowRect(_window, out var window)
            && TryCrop(window, width, height, origin, client, out crop)) return crop;
        throw new WindowGeometryFailure("截图范围与原神客户区不一致，请保持窗口尺寸不变后重试。");
    }

    private (Rect Client, NativePoint Origin) ClientBounds()
    {
        NativePoint origin = default;
        if (!GetClientRect(_window, out var client) || !ClientToScreen(_window, ref origin)
            || client.Width <= 0 || client.Height <= 0 || Math.Abs(client.Width * 9L - client.Height * 16L) > 16)
            throw new WindowGeometryFailure("原神客户区需使用 16:9 分辨率。");
        return (new Rect(0, 0, client.Width, client.Height), origin);
    }

    private static bool TryCrop(NativeRect bounds, int width, int height, NativePoint origin, Rect client, out Rect crop)
    {
        crop = new Rect(origin.X - bounds.Left, origin.Y - bounds.Top, client.Width, client.Height);
        return bounds.Width == width && bounds.Height == height && crop.X >= 0 && crop.Y >= 0
            && crop.Right <= width && crop.Bottom <= height;
    }

    private static (nint Window, uint Pid, SafeProcessHandle Process) FindWindow()
    {
        using var currentProcess = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("无法确认当前 Windows 会话身份。");
        var session = currentProcess.SessionId;
        var processIds = new HashSet<uint>();
        foreach (var process in Process.GetProcessesByName("YuanShen").Concat(Process.GetProcessesByName("GenshinImpact")))
        {
            using (process)
            {
                if (ProcessIdToSessionId((uint)process.Id, out var procSession) && procSession == session)
                    processIds.Add((uint)process.Id);
            }
        }
        var candidates = new List<(nint Window, uint Pid, SafeProcessHandle Process)>();
        var ambiguousOwner = false;
        try
        {
            if (!EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || GetWindow(hwnd, 4) != 0
                    || GetWindowThreadProcessId(hwnd, out var pid) == 0 || !processIds.Contains(pid))
                    return true;
                SafeProcessHandle? process = OpenProcess(0x101000, false, pid);
                try
                {
                    if (process.IsInvalid || !ProcessIdToSessionId(pid, out var procSession) || procSession != session
                        || !HasGameImageName(process) || !OpenProcessToken(process, 0x0008, out var token))
                    {
                        ambiguousOwner = true;
                        return true;
                    }
                    using (token)
                    using (var target = new WindowsIdentity(token.DangerousGetHandle()))
                    {
                        if (target.User is null || !owner.Equals(target.User))
                        {
                            ambiguousOwner = true;
                            return true;
                        }
                    }
                    if (GetWindowThreadProcessId(hwnd, out var currentPid) == 0 || currentPid != pid
                        || WaitForSingleObject(process, 0) != 0x102) return true;
                    candidates.Add((hwnd, pid, process));
                    process = null;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { ambiguousOwner = true; }
                finally { process?.Dispose(); }
                return true;
            }, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法枚举当前会话的游戏窗口。");

            if (candidates.Count != 1 || ambiguousOwner)
                throw new WindowBindingFailure();
            var result = candidates[0];
            candidates.Clear();
            return result;
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Process.Dispose();
        }
    }

    private static bool HasGameImageName(SafeProcessHandle process)
    {
        var path = new StringBuilder(32768);
        uint length = (uint)path.Capacity;
        if (!QueryFullProcessImageNameW(process, 0, path, ref length)) return false;
        var image = Path.GetFileName(path.ToString());
        return image.Equals("YuanShen.exe", StringComparison.OrdinalIgnoreCase)
            || image.Equals("GenshinImpact.exe", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cancelInput.Dispose();
        ReleaseAll();
        _focus.Dispose();
        SuspendCapture();

        _process.Dispose();
    }

    private readonly struct DpiScope : IDisposable
    {
        private readonly nint _previous = SetThreadDpiAwarenessContext(-4);
        public DpiScope()
        {
            if (_previous == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法读取原神窗口的物理坐标。");
        }
        public void Dispose() => SetThreadDpiAwarenessContext(_previous);
    }

    private delegate bool EnumWindowCallback(nint window, nint data);
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint desiredAccess, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref uint length);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EnumWindows(EnumWindowCallback callback, nint data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref NativePoint point);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out NativeRect rect, int size);
}
