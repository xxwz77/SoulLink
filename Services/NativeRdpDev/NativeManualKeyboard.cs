using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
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
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly InputSnapshot<Grant> _grant = new();
    private volatile NativeManualCaptureView? _owner;
    private IDisposable? _pulse;
    private ulong _capture;

    private sealed record Grant(NativeManualCaptureView View, NativeManualScope Scope, ulong Capture)
    {
        internal string? Revoked;
        internal string? Failure => Volatile.Read(ref Revoked) ??
            (View.HasKeyboardForeground() ? null : "窗口失焦或接管已停用");
    }

    private NativeManualKeyboard()
    {
        _hook = new() { HandleForegroundScanCode = OnKey };
        _ui.ShutdownStarted += (_, _) =>
        {
            _grant.Publish(null);
            _pulse?.Dispose();
            _hook.Dispose();
        };
    }

    private bool EnsureHook()
    {
        if (_hook.IsHooked) return true;
        _downBeforeInstall.Clear();
        for (int vk = 8; vk < 0xff; vk++)
            if (LowLevelKeyboardHook.IsPhysicalKeyDown(vk)) _downBeforeInstall.Add((uint)vk);
        return _hook.Install();
    }

    internal static bool Start(NativeManualCaptureView view)
    {
        var keyboard = _currentThread ??= new();
        keyboard._ui.VerifyAccess();
        if (keyboard._owner is { } previous && !ReferenceEquals(previous, view)) previous.Relock();
        keyboard._grant.Publish(null);
        keyboard._owner = view;
        keyboard._capture++;
        if (DesktopInputThread.Run(keyboard.EnsureHook)) return true;
        End(view);
        return false;
    }

    // Unlock requests are asynchronous. Do not forward until Inspect reports Taken.
    internal static void Activated(NativeManualCaptureView view)
    {
        var keyboard = _currentThread;
        if (keyboard == null || !ReferenceEquals(keyboard._owner, view)) return;
        keyboard._pulse ??= TickHub.RegisterInputRefresh(keyboard._ui, keyboard.Refresh);
        keyboard.Refresh();
    }

    // This runs on the owning dispatcher, after checking the actual input scope.
    // Sometimes the transport finishes unlocking before the first periodic tick.
    internal static bool AcceptPointer(NativeManualCaptureView view, NativeManualScope scope)
    {
        var keyboard = _currentThread;
        if (keyboard == null || !ReferenceEquals(view, keyboard._owner)) return false;
        if (keyboard._grant.Last == null) keyboard.Refresh();
        var grant = keyboard._grant.Last;
        if (grant == null || !ReferenceEquals(grant.View, view)) return false;
        if (grant.Failure is { } failure) view.RelockForInput(failure);
        else if (!scope.SameOwner(grant.Scope)) view.RelockForInput("画面或连接代次变化");
        else if (!keyboard._grant.Touch(grant)) view.RelockForInput("指针授权已过期");
        else return true;
        return false;
    }

    internal static IDisposable WatchPointer(object owner)
    {
        var keyboard = _currentThread!;
        var exact = keyboard._grant.Last;
        return TickHub.RegisterBackground("NativeRdp.Pointer", 1, () =>
        {
            var active = keyboard._grant.Read(out var observed, out var age);
            if (exact != null && ReferenceEquals(exact, observed))
            {
                var failure = exact.Failure;
                if (active != null && failure == null) return;
                keyboard.Revoke(exact, failure ?? $"后台检查发现授权刷新超时 {age} ms");
            }
            CursorClip.Clip.ReleaseOwned(owner);
        });
    }

    private void Refresh()
    {
        if (_owner is not { } view) return;
        var previous = _grant.Last;
        if (previous == null && view.InspectManualInput() == NativeManualCondition.Unlocking) return;
        if (view.ReadKeyboardScope() is not { } scope || !ReferenceEquals(view, _owner))
        {
            if (ReferenceEquals(view, _owner)) view.RelockForInput("前台焦点或画面接管已失效");
            return;
        }
        if (previous != null)
        {
            var reason = previous.Failure;
            if (reason == null && !scope.SameOwner(previous.Scope)) reason = "画面或连接代次变化";
            if (reason == null && _grant.Read(out _, out var age) == null) reason = $"界面授权刷新超时 {age} ms";
            if (reason != null) { view.RelockForInput(reason); return; }
        }
        _grant.Publish(previous ?? new Grant(view, scope, _capture));
    }

    internal static void End(NativeManualCaptureView view)
    {
        var keyboard = _currentThread;
        if (keyboard == null || !ReferenceEquals(keyboard._owner, view)) return;
        keyboard._grant.Publish(null);
        keyboard._owner = null;
        keyboard._pulse?.Dispose();
        keyboard._pulse = null;
        DesktopInputThread.Remove(keyboard.StopIfReleased);
    }

    private void Revoke(Grant grant, string reason)
    {
        if (Interlocked.CompareExchange(ref grant.Revoked, reason, null) != null) return;
        _ui.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (ReferenceEquals(_grant.Last, grant)) grant.View.RelockForInput(reason);
        }));
    }

    private bool PostKey(Grant grant, LowLevelKeyboardHook.ScanEvent key, NativeManualEvent evt, bool repeat)
    {
        long posted = Environment.TickCount64;
        uint modifiers = LowLevelKeyboardHook.CurrentModifiers;
        _ui.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!ReferenceEquals(_grant.Last, grant)) return;
            var view = grant.View;
            if (grant.Failure is { } reason) { view.RelockForInput(reason); return; }
            if (Environment.TickCount64 - posted > InputSnapshot<Grant>.ExpiryMs)
            { view.RelockForInput("键盘输入已过期"); return; }
            if (view.ReadKeyboardScope() is not { } scope || !scope.SameOwner(grant.Scope))
            { view.RelockForInput("键盘焦点或画面代次变化"); return; }
            if (!_grant.Touch(grant)) { view.RelockForInput("键盘授权已过期"); return; }
            if (!view.LocalKey(scope, key, evt, repeat, modifiers) && !view.QueueKeyboard(scope, evt, repeat))
                view.Relock();
        }));
        return true;
    }

    private bool OnKey(LowLevelKeyboardHook.ScanEvent key)
    {
        if (_downBeforeInstall.Contains(key.VirtualKey))
        {
            if (!key.Down) _downBeforeInstall.Remove(key.VirtualKey);
            return false;
        }
        if (!TryScanCode(key, out var code, out var flags)) return false;
        var grant = _grant.Read(out var observed, out var age);
        var failure = observed?.Failure;
        if (grant == null || failure != null)
        {
            if (observed != null) Revoke(observed, failure ?? $"键盘授权刷新超时 {age} ms");
            grant = null;
        }
        bool suppress = _presses.Handle(code, flags, key.Down, grant?.Capture ?? 0,
            (evt, repeat) => grant != null && PostKey(grant, key, evt, repeat));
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
        // VK_PACKET has no physical scan code. Pause uses a separate RDP sequence.
        code = flags = 0;
        if (key.VirtualKey is 0 or 0xff or 0xe7) return false;
        if (key.VirtualKey == 0x13)
        {
            code = 0x45;
            flags = 2;
            return true;
        }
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
        // Hardware power, sleep and wake stay with Windows rather than the remote session.
        if (scan is 0 or >0x7f || extended && scan is 0x5e or 0x5f or 0x63) return false;
        // Windows tags Num Lock as an extended message, but its set-1 code has no E0 prefix.
        if (key.VirtualKey == 0x90) extended = false;
        code = (ushort)scan;
        flags = extended ? (ushort)1 : (ushort)0;
        return true;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    internal static ushort ReadToggleFlags() => (ushort)(
        (GetKeyState(0x91) & 1) | ((GetKeyState(0x90) & 1) << 1) |
        ((GetKeyState(0x14) & 1) << 2) | ((GetKeyState(0x15) & 1) << 3));

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern short GetKeyState(int virtualKey);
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
