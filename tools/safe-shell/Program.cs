using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using static SoulLink.SafeShell.NativeMethods;

namespace SoulLink.SafeShell;

/// <summary>
/// 纯 CPU 极简安全桌面外壳：
/// - 作为子账号的自定义 Winlogon/Policies Shell 常驻，替代 explorer.exe；
/// - 实现极简 Shell_TrayWnd 收容全会话托盘图标（平时零绘制、不创建图形表面）；
/// - 鼠标移入屏幕底边 20 像素时按需呼出极简 GDI 托盘弹窗，点击即唤起目标程序；
/// - 与 SoulLink.Agent.exe 完全解耦，代理热更新不会触发此进程退出或导致 RDP 会话注销。
/// </summary>
internal static class Program
{
    private const string InstanceMutexName = "Local\\SoulLink.SafeShell.Instance";
    private const string RestoreExplorerEventName = "Local\\SoulLink.SafeShell.RestoreExplorer";
    private const string ShutdownEventName = "Local\\SoulLink.SafeShell.Shutdown";
    private const int EdgeTriggerHeightPx = 20;

    private static uint _mainThreadId;
    private static TrayHostWindow? _trayHost;
    private static TrayPopupWindow? _trayPopup;
    private static HookProcDelegate? _mouseHookKeepAlive;
    private static IntPtr _mouseHook;
    private static bool _wasInBottomEdge;
    private static POINT _lastTriggerPoint;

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
            _trayPopup = new TrayPopupWindow();
            _trayHost = new TrayHostWindow(ShowTrayPopup);

            _mouseHookKeepAlive = MouseHookProc;
            _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseHookKeepAlive, GetModuleHandleW(null), 0);

            RunMessageLoop();
        }
        finally
        {
            try { shutdownEvent.Set(); } catch { }

            if (_mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
            _trayPopup?.Dispose();
            _trayPopup = null;
            _trayHost?.Dispose();
            _trayHost = null;
        }

        return 0;
    }

    private static void ShowTrayPopup()
    {
        if (_trayHost == null || _trayPopup == null || _trayPopup.IsOpen)
        {
            return;
        }

        var items = _trayHost.GetVisibleEntriesSnapshot();
        _trayPopup.Show(items, _lastTriggerPoint);
    }

    private static IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (uint)wParam.ToInt64() == WM_MOUSEMOVE && lParam != IntPtr.Zero)
        {
            var hookData = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            POINT pt = hookData.pt;

            int bottom = GetMonitorBottom(pt);
            bool inBottomEdge = pt.Y >= bottom - EdgeTriggerHeightPx && pt.Y <= bottom;

            if (!inBottomEdge)
            {
                _wasInBottomEdge = false;
            }
            else if (!_wasInBottomEdge)
            {
                _wasInBottomEdge = true;
                if (_trayHost != null && _trayHost.Handle != IntPtr.Zero && _trayPopup != null && !_trayPopup.IsOpen)
                {
                    _lastTriggerPoint = pt;
                    PostMessageW(_trayHost.Handle, TrayHostWindow.WM_APP_SHOW_POPUP, IntPtr.Zero, IntPtr.Zero);
                }
            }
        }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static int GetMonitorBottom(POINT pt)
    {
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        IntPtr monitor = MonitorFromPoint(pt, MONITOR_DEFAULTTOPRIMARY);
        if (monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref mi))
        {
            return mi.rcMonitor.Bottom;
        }
        return GetSystemMetrics(SM_CYSCREEN);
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
}
