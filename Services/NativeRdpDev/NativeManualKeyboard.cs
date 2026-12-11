using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace SoulLink.Services;

// This is shared by the bitmap and GPU views on the UI dispatcher. The hook
// forwards only to the granted, foreground view; the connection still owns I/O.
internal sealed class NativeManualKeyboard
{
    [ThreadStatic] private static NativeManualKeyboard? _currentThread;

    private readonly LowLevelKeyboardHook _hook;
    private readonly NativeManualKeyOwnership _presses = new();
    private readonly HashSet<uint> _downBeforeInstall = [];
    private NativeManualCaptureView? _owner;
    private ulong _capture;

    private NativeManualKeyboard()
    {
        _hook = new() { HandleForegroundScanCode = OnKey };
        Dispatcher.CurrentDispatcher.ShutdownStarted += (_, _) => _hook.Dispose();
    }

    internal static bool Start(NativeManualCaptureView view)
    {
        var keyboard = _currentThread ??= new();
        if (keyboard._owner is { } previous && !ReferenceEquals(previous, view))
            previous.Relock();
        if (!keyboard._hook.IsHooked)
        {
            keyboard._downBeforeInstall.Clear();
            for (int vk = 8; vk < 0xff; vk++)
                if (LowLevelKeyboardHook.IsPhysicalKeyDown(vk))
                    keyboard._downBeforeInstall.Add((uint)vk);
            if (!keyboard._hook.Install()) return false;
        }
        keyboard._owner = view;
        keyboard._capture++;
        return true;
    }

    internal static void End(NativeManualCaptureView view)
    {
        var keyboard = _currentThread;
        if (keyboard == null || !ReferenceEquals(keyboard._owner, view)) return;
        keyboard._owner = null;
        keyboard.StopIfReleased();
    }

    private bool OnKey(LowLevelKeyboardHook.ScanEvent key)
    {
        if (_downBeforeInstall.Contains(key.VirtualKey))
        {
            if (!key.Down) _downBeforeInstall.Remove(key.VirtualKey);
            return false;
        }
        if (!TryScanCode(key, out var code, out var flags)) return false;

        var view = _owner;
        var scope = view?.ReadKeyboardScope();
        bool suppress = _presses.Handle(code, flags, key.Down, scope.HasValue ? _capture : 0,
            (evt, repeat) => scope.HasValue && view!.QueueKeyboard(scope.Value, evt, repeat));
        StopIfReleased();
        return suppress;
    }

    private void StopIfReleased()
    {
        // A key pressed remotely before release/blur still belongs to that
        // old capture until its physical key-up. Do not leak it to Windows.
        if (_owner != null || _presses.HasSuppressedKeys) return;
        _hook.Uninstall();
        _presses.Clear();
    }

    internal static bool TryScanCode(LowLevelKeyboardHook.ScanEvent key, out ushort code, out ushort flags)
    {
        // VK_PACKET is a Unicode injection, while Pause uses an E1 sequence.
        code = flags = 0;
        if (key.VirtualKey is 0 or 0xff or 0xe7 or 0x13) return false;
        uint scan = key.ScanCode;
        bool extended = key.Extended;
        if (scan == 0)
        {
            uint mapped = MapVirtualKeyW(key.VirtualKey, 4);
            if ((mapped >> 8) is not (0 or 0xe0)) return false;
            scan = mapped & 0xff;
            extended |= (mapped >> 8) == 0xe0;
        }
        else if ((scan >> 8) == 0xe0)
        {
            scan &= 0xff;
            extended = true;
        }
        if (scan is 0 or >0x7f) return false;
        // Windows tags Num Lock as an extended message, but its set-1 code has no E0 prefix.
        if (key.VirtualKey == 0x90) extended = false;
        bool supported = extended
            ? scan is 0x10 or 0x19 or 0x1c or 0x1d or 0x20 or 0x21 or 0x22 or 0x24 or 0x2e or
                0x30 or 0x32 or 0x35 or 0x37 or 0x38 or 0x46 or 0x47 or 0x48 or 0x49 or 0x4b or 0x4d or
                0x4f or 0x50 or 0x51 or 0x52 or 0x53 or 0x5b or 0x5c or 0x5d or (>= 0x65 and <= 0x6d)
            : scan is >= 1 and <= 0x53 or >= 0x56 and <= 0x58 or >= 0x64 and <= 0x6f or
                0x70 or 0x73 or 0x76 or 0x79 or 0x7b or 0x7d or 0x7e;
        if (!supported) return false;
        code = (ushort)scan;
        flags = extended ? (ushort)1 : (ushort)0;
        return true;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);
}

internal sealed class NativeManualKeyOwnership
{
    private const ulong Blocked = ulong.MaxValue;
    private readonly Dictionary<int, ulong> _down = [];
    private int _suppressed;

    internal bool HasSuppressedKeys => _suppressed != 0;
    internal void Clear() { _down.Clear(); _suppressed = 0; }

    internal bool Handle(ushort code, ushort flags, bool down, ulong capture,
        Func<NativeManualEvent, bool, bool> enqueue)
    {
        int key = code | (flags << 8);
        if (_down.TryGetValue(key, out ulong original))
        {
            if (!down)
            {
                _down.Remove(key);
                if (original != 0) _suppressed--;
                if (original != 0 && original == capture)
                    enqueue(new(NativeManualAction.KeyUp, code, flags), false);
            }
            else if (original != 0 && original == capture)
            {
                enqueue(new(NativeManualAction.KeyDown, code, flags), true);
            }
            return original != 0;
        }
        if (!down) return false;

        if (capture != 0)
        {
            // Once the foreground gate accepts keyboard ownership, do not
            // reinterpret a failed remote write as a local shell shortcut.
            bool blocked = IsSecureChord(key, capture);
            if (!blocked) enqueue(new(NativeManualAction.KeyDown, code, flags), false);
            _down.Add(key, blocked ? Blocked : capture);
            _suppressed++;
            return true;
        }
        _down.Add(key, 0);
        return false;
    }

    private bool IsSecureChord(int key, ulong capture)
    {
        bool Has(int code) => key == code || _down.TryGetValue(code, out ulong owner) && owner == capture;
        // The existing native writer rejects the secure chord, including its
        // RDP Ctrl+Alt+End equivalent, irrespective of press order.
        return (Has(0x1d) || Has(0x11d)) && (Has(0x38) || Has(0x138)) && (Has(0x153) || Has(0x14f));
    }
}
