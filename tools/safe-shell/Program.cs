using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace SoulLink.SafeShell;

/// <summary>
/// 纯 CPU 极简安全桌面外壳：
/// - 作为子账号的自定义 Winlogon/Policies Shell 常驻，替代 explorer.exe；
/// - 不使用 WPF / WinForms / D3D / DXGI / Direct2D / WebView2，不创建任何可见窗口或图形表面；
/// - 仅通过 HWND_MESSAGE 接收会话注销消息（WM_QUERYENDSESSION / WM_ENDSESSION），平时阻塞在 GetMessageW（0% CPU）；
/// - 与 SoulLink.Agent.exe 完全解耦，代理热更新不会触发此进程退出或导致 RDP 会话注销。
/// </summary>
internal static class Program
{
    private const string InstanceMutexName = "Local\\SoulLink.SafeShell.Instance";
    private const string RestoreExplorerEventName = "Local\\SoulLink.SafeShell.RestoreExplorer";
    private const string ShutdownEventName = "Local\\SoulLink.SafeShell.Shutdown";

    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_QUERYENDSESSION = 0x0011;
    private const uint WM_ENDSESSION = 0x0016;
    private const uint WM_QUIT = 0x0012;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private static WndProcDelegate? _wndProcKeepAlive;
    private static IntPtr _messageHwnd;
    private static uint _mainThreadId;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], "--signal-restore-explorer", StringComparison.OrdinalIgnoreCase))
        {
            return TrySignalEvent(RestoreExplorerEventName) ? 0 : 1;
        }
        if (args.Length > 0 && string.Equals(args[0], "--signal-shutdown", StringComparison.OrdinalIgnoreCase))
        {
            return TrySignalEvent(ShutdownEventName) ? 0 : 1;
        }

        using var instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // 当前会话已有极简壳在运行，避免重复常驻。
            return 0;
        }

        _mainThreadId = GetCurrentThreadId();
        using var restoreEvent = new EventWaitHandle(false, EventResetMode.AutoReset, RestoreExplorerEventName);
        using var shutdownEvent = new EventWaitHandle(false, EventResetMode.ManualReset, ShutdownEventName);

        var watcherThread = new Thread(() => WatchControlEvents(restoreEvent, shutdownEvent))
        {
            IsBackground = true,
            Name = "SafeShell.Control"
        };
        watcherThread.Start();

        try
        {
            _messageHwnd = CreateMessageOnlyWindow();
            RunMessageLoop();
        }
        finally
        {
            try { shutdownEvent.Set(); } catch { }
            if (_messageHwnd != IntPtr.Zero)
            {
                DestroyWindow(_messageHwnd);
                _messageHwnd = IntPtr.Zero;
            }
        }

        return 0;
    }

    private static void WatchControlEvents(EventWaitHandle restoreEvent, EventWaitHandle shutdownEvent)
    {
        var handles = new WaitHandle[] { shutdownEvent, restoreEvent };
        while (true)
        {
            int signaled;
            try
            {
                signaled = WaitHandle.WaitAny(handles);
            }
            catch
            {
                return;
            }

            if (signaled == 0)
            {
                if (_mainThreadId != 0) PostThreadMessageW(_mainThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                return;
            }

            if (signaled == 1)
            {
                TryLaunchExplorer();
            }
        }
    }

    private static void TryLaunchExplorer()
    {
        try
        {
            string explorer = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\explorer.exe");
            Process.Start(new ProcessStartInfo(explorer) { UseShellExecute = false });
        }
        catch
        {
        }
    }

    private static bool TrySignalEvent(string name)
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(name);
            return ev.Set();
        }
        catch
        {
            return false;
        }
    }

    private static IntPtr CreateMessageOnlyWindow()
    {
        const string className = "SoulLink.SafeShell.MessageWindow";
        _wndProcKeepAlive = WndProc;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive),
            hInstance = GetModuleHandleW(null),
            lpszClassName = className,
        };
        RegisterClassExW(ref wc);

        return CreateWindowExW(
            0,
            className,
            "SoulLink SafeShell",
            0,
            0, 0, 0, 0,
            HWND_MESSAGE,
            IntPtr.Zero,
            wc.hInstance,
            IntPtr.Zero);
    }

    private static void RunMessageLoop()
    {
        while (true)
        {
            int ret = GetMessageW(out MSG msg, IntPtr.Zero, 0, 0);
            if (ret <= 0) break;
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_QUERYENDSESSION:
                return new IntPtr(1);
            case WM_ENDSESSION:
                if (wParam != IntPtr.Zero) PostQuitMessage(0);
                return IntPtr.Zero;
            case WM_CLOSE:
                DestroyWindow(hWnd);
                return IntPtr.Zero;
            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
}
