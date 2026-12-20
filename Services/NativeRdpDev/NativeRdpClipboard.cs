#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using static SoulLink.Services.NativeRdpClipboardData;

namespace SoulLink.Services;

internal sealed partial class A3PinnedNativeBundle
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint ClipboardVersion();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RegisterClipboard(NativeRdpClipboard.SequenceCallback sequence,
        NativeRdpClipboard.ReadCallback read, NativeRdpClipboard.WriteCallback write);

    internal bool TryBindClipboard(NativeRdpClipboard clipboard) =>
        Has("sl_native_clipboard_v1") && Has("sl_native_clipboard_init_v1") &&
        Get<ClipboardVersion>("sl_native_clipboard_v1")() == 1 &&
        Get<RegisterClipboard>("sl_native_clipboard_init_v1")(clipboard.Sequence, clipboard.Read, clipboard.Write) == 1;
}

// One worker, one RDP transport. Access is granted only after the foreground
// picture has taken keyboard control. The worker cannot signal its own grant.
internal sealed class NativeRdpClipboard : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate ulong SequenceCallback();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadCallback(uint expected, uint format, nint destination, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate uint WriteCallback(uint expected, uint format, nint source, uint length);

    // Keep the reverse P/Invoke thunks alive until the native owner has retired.
    internal readonly SequenceCallback Sequence;
    internal readonly ReadCallback Read;
    internal readonly WriteCallback Write;
    private readonly ManualResetEvent _gate = new(false);
    private readonly int _hostPid;
    private readonly CancellationToken _lifetime;
    private nint _window;
    private const uint MoveableZeroed = 0x42;

    internal NativeRdpClipboard(long gate, int hostPid, CancellationToken lifetime)
    {
        _gate.SafeWaitHandle.Dispose();
        _gate.SafeWaitHandle = new SafeWaitHandle((nint)gate, ownsHandle: true);
        _hostPid = hostPid;
        _lifetime = lifetime;
        Sequence = GetSequence;
        Read = ReadLocal;
        Write = WriteLocal;
    }

    private bool Allowed()
    {
        if (_lifetime.IsCancellationRequested || !_gate.WaitOne(0)) return false;
        return GetWindowThreadProcessId(GetForegroundWindow(), out uint pid) != 0 && pid == _hostPid;
    }

    private bool Current(uint expected) => Allowed() && GetClipboardSequenceNumber() == expected;

    private ulong GetSequence()
    {
        try
        {
            if (!Allowed()) return 0;
            uint sequence = GetClipboardSequenceNumber();
            return sequence | (IsClipboardFormatAvailable(UnicodeText) ? 1UL << 32 : 0) |
                (IsClipboardFormatAvailable(Dib) ? 1UL << 33 : 0);
        }
        catch (Exception) { return 0; }
    }

    private bool Open(uint expected)
    {
        if (!Current(expected)) return false;
        // EmptyClipboard needs a real owning window before SetClipboardData.
        if (_window == 0)
            _window = CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, -3, 0, 0, 0);
        return _window != 0 && OpenClipboard(_window);
    }

    private unsafe int ReadLocal(uint expected, uint format, nint destination, uint capacity)
    {
        try
        {
            if (format is not (UnicodeText or Dib) || !Current(expected) || !OpenClipboard(0)) return -1;
            try
            {
                if (!Current(expected)) return -1;
                nint data = GetClipboardData(format);
                if (data == 0) return -1;
                nuint bytes = GlobalSize(data);
                if (bytes == 0 || bytes > (nuint)(format == Dib ? NativeRdpDib.MaxBytes : TextLimit + 2)) return -1;
                nint source = GlobalLock(data);
                if (source == 0) return -1;
                try
                {
                    var block = new ReadOnlySpan<byte>((void*)source, (int)bytes);
                    int length = ValidLength(format, block, true);
                    if (length < 0 || !Current(expected)) return -1;
                    if (destination == 0 && capacity == 0) return length;
                    if (destination == 0 || length > capacity) return -1;
                    block[..length].CopyTo(new Span<byte>((void*)destination, length));
                    return length;
                }
                finally { GlobalUnlock(data); }
            }
            finally { CloseClipboard(); }
        }
        catch (Exception) { return -1; }
    }

    private unsafe uint WriteLocal(uint expected, uint format, nint source, uint length)
    {
        try
        {
            if (source == 0 || length == 0 || format is not (UnicodeText or Dib) ||
                length > (format == Dib ? NativeRdpDib.MaxBytes : TextLimit) || !Current(expected)) return 0;
            var block = new ReadOnlySpan<byte>((void*)source, (int)length);
            int bytes = ValidLength(format, block, false);
            if (bytes <= 0) return 0;
            nint data = GlobalAlloc(MoveableZeroed, (nuint)(bytes + (format == UnicodeText ? 2 : 0)));
            if (data == 0) return 0;
            try
            {
                nint target = GlobalLock(data);
                if (target == 0) return 0;
                try { block[..bytes].CopyTo(new Span<byte>((void*)target, bytes)); }
                finally { GlobalUnlock(data); }
                if (!Open(expected)) return 0;
                try
                {
                    if (!Current(expected) || !EmptyClipboard() || SetClipboardData(format, data) == 0) return 0;
                    data = 0; // The clipboard now owns the allocation.
                }
                finally { CloseClipboard(); }
                return GetClipboardSequenceNumber();
            }
            finally
            {
                if (data != 0) GlobalFree(data);
                // Do not leave a clipboard owner on the non-pumping native reader thread.
                if (_window != 0) { DestroyWindow(_window); _window = 0; }
            }
        }
        catch (Exception) { return 0; }
    }

    public void Dispose()
    {
        _gate.Dispose();
        if (_window != 0) DestroyWindow(_window);
        GC.KeepAlive(this);
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint ex, string name, string caption, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint memory);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
}
#endif
