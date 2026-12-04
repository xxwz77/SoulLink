using System.Runtime.InteropServices;

namespace SoulLink.RemoteClient;

internal sealed partial class RemoteKeyboardCapture : IDisposable
{
    private const int LowLevelKeyboard = 13;
    private const int GetRootWindow = 2;
    private readonly HookProcedure _callback;
    private readonly Func<int, bool, bool> _input;
    private IntPtr _window;
    private IntPtr _hook;

    internal RemoteKeyboardCapture(Func<int, bool, bool> input)
    {
        _input = input;
        _callback = OnKey;
    }

    internal bool Start(IntPtr window)
    {
        if (_hook != IntPtr.Zero) return true;
        if (window == IntPtr.Zero) return false;
        _window = window;
        _hook = SetWindowsHookEx(LowLevelKeyboard, _callback, GetModuleHandle(null), 0);
        return _hook != IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = _window = IntPtr.Zero;
    }

    private IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        int kind = message.ToInt32();
        if (code == 0 && kind is 0x100 or 0x101 or 0x104 or 0x105 &&
            GetAncestor(GetForegroundWindow(), GetRootWindow) == _window &&
            _input(Marshal.ReadInt32(data), kind is 0x100 or 0x104))
            return new IntPtr(1);
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    private delegate IntPtr HookProcedure(int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, HookProcedure procedure, IntPtr moduleHandle, uint threadId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(IntPtr hook);

    [LibraryImport("user32.dll")]
    private static partial IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetAncestor(IntPtr hwnd, int flags);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetModuleHandle(string? moduleName);
}
