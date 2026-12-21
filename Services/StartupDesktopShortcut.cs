using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

// Linked into each launcher. Win+D toggles the whole desktop, so issue it at most
// once per launch, only on an idle desktop belonging to the verified target user.
internal sealed class StartupDesktopShortcut
{
    private bool used;
    private nint target;
    private int failures;

    internal bool ShouldTry(nint window, bool eligible)
    {
        if (window != target || !eligible) failures = 0;
        target = window;
        if (used || window == 0 || !eligible || ++failures < 2) return false;
        used = true;
        return true;
    }

    internal static bool TryShow(nint foreground, uint previousInput, Func<bool> stillAuthorized,
        CancellationToken ct, out uint inputTick)
    {
        inputTick = previousInput;
        var shell = GetShellWindow();
        if (ct.IsCancellationRequested || foreground == 0 || shell == 0 || foreground == shell ||
            !OwnedWindow(shell) || !OwnedWindow(foreground)) return false;
        var name = new StringBuilder(128);
        if (GetClassNameW(foreground, name, name.Capacity) <= 0 || name.ToString() is "WorkerW" or "Progman")
            return false;
        if (!stillAuthorized() || GetForegroundWindow() != foreground || GetShellWindow() != shell) return false;
        // Do not turn a held modifier, drag, or a user's new keystroke into another shortcut.
        ReadOnlySpan<int> keys = [1, 2, 4, 5, 6, 0x10, 0x11, 0x12, 0x5B, 0x5C, 0x44];
        foreach (int key in keys)
            if (GetAsyncKeyState(key) < 0) return false;
        var last = new LastInput { Size = 8 };
        if (!GetLastInputInfo(ref last) || last.Tick != previousInput || ct.IsCancellationRequested) return false;
        uint tick = unchecked((uint)Environment.TickCount);
        if (unchecked(tick - previousInput) < 350) return false;
        if (!SendChord(tick, SendInput)) return false;
        inputTick = tick;
        return true;
    }

    private static bool OwnedWindow(nint window)
    {
        if (GetWindowThreadProcessId(window, out uint pid) == 0 ||
            !ProcessIdToSessionId(pid, out uint session) || session == 0 ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out uint own) || own != session) return false;
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid || !OpenProcessToken(process, 8, out var token)) return false;
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        using (var self = WindowsIdentity.GetCurrent())
            return !self.IsSystem && identity.User is { } owner && self.User is { } user && owner.Equals(user);
    }

    // The keyboard member starts at the same offset as MOUSEINPUT. Pad to the
    // full native INPUT union size on both Windows architectures.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Input
    {
        internal nuint Type; // DWORD plus alignment before the union on x64
        internal ushort Key, Scan;
        internal uint Flags, Time;
        internal nuint Extra;
        private uint padding1, padding2;
    }

    internal static bool SendChord(uint tick, Func<uint, Input[], int, uint> send)
    {
        Input Key(ushort key, uint flags) => new() { Type = 1, Key = key, Flags = flags, Time = tick };
        Input[] chord = [Key(0x5B, 1), Key(0x44, 0), Key(0x44, 2), Key(0x5B, 3)];
        int size = Marshal.SizeOf<Input>();
        uint sent = send(4, chord, size);
        if (sent == 2) send(1, [chord[2]], size);
        if (sent is > 0 and < 4) send(1, [chord[3]], size);
        return sent == 4;
    }

    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Tick; }
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput input);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetClassNameW(nint hwnd, StringBuilder name, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
}
