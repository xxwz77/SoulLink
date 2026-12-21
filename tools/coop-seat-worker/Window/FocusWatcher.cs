using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SoulLink.CoopSeat;

internal sealed class FocusWatcher : IDisposable
{
    private const uint Foreground = 3;
    private const uint MinimizeStart = 0x16;
    private const uint Quit = 0x12;
    private readonly ManualResetEventSlim _started = new();
    private readonly Thread _thread;
    private readonly WinEventCallback _callback;
    private uint _threadId;
    private int _startError;
    private volatile bool _stopping;

    public FocusWatcher(nint target, Action focusLost)
    {
        _callback = (_, kind, window, _, _, _, _) =>
        {
            if (!_stopping && ((kind == Foreground && window != target) || (kind == MinimizeStart && window == target)))
                focusLost();
        };
        _thread = new Thread(Run) { IsBackground = true, Name = "SoulLink CoopSeat focus" };
        _thread.Start();
        _started.Wait();
        if (_startError == 0) return;
        _thread.Join();
        _started.Dispose();
        throw new Win32Exception(_startError, "无法监控原神窗口的焦点变化。");
    }

    internal static void EnsureMessageQueue() => PeekMessageW(out _, 0, 0, 0, 0);

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        EnsureMessageQueue();
        var foreground = SetWinEventHook(Foreground, Foreground, 0, _callback, 0, 0, 0);
        var minimize = SetWinEventHook(MinimizeStart, MinimizeStart, 0, _callback, 0, 0, 0);
        if (foreground == 0 || minimize == 0) _startError = Math.Max(1, Marshal.GetLastPInvokeError());
        _started.Set();
        try
        {
            if (_startError != 0) return;
            while (!_stopping && GetMessageW(out var message, 0, 0, 0) > 0)
            {
                TranslateMessage(in message);
                DispatchMessageW(in message);
            }
        }
        finally
        {
            if (foreground != 0) UnhookWinEvent(foreground);
            if (minimize != 0) UnhookWinEvent(minimize);
        }
    }

    public void Dispose()
    {
        _stopping = true;
        PostThreadMessageW(_threadId, Quit, 0, 0);
        _thread.Join();
        _started.Dispose();
    }

    private delegate void WinEventCallback(nint hook, uint kind, nint window, int objectId, int childId, uint threadId, uint eventTime);
    [StructLayout(LayoutKind.Sequential)] private struct Message
    {
        public nint Window;
        public uint Kind;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventCallback callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message message, nint window, uint min, uint max, uint flags);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(in Message message);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(in Message message);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint thread, uint message, nuint wParam, nint lParam);
}
