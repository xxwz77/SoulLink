using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows.Automation;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    internal static uint? LastInputTick()
    {
        var input = new LastInput { Size = Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref input) ? input.Time : null;
    }

    // Only the process returned by our direct game launch may receive this permission.
    // Windows can decline it. A grant is never evidence of actual focus.
    internal static bool TryGrantForeground(Process child, uint? beforeStart, CancellationToken ct) =>
        beforeStart.HasValue && child.Id > 0 && WaitForSingleObject(child.SafeHandle, 0) == 0x102 &&
        LastInputTick() == beforeStart && !ct.IsCancellationRequested && AllowSetForegroundWindow((uint)child.Id);

    // Only before the first frame. Keep the input baseline and budget across window recreation.
    internal sealed class StartupActivation(Func<bool> exclusive, Func<bool> timeLeft, Action<string> report,
        uint? beforeStart, Func<bool>? captionTimeLeft = null)
    {
        internal enum Request { None, Restore, Activate, KeyboardFocus, CaptionClick }
        private bool inputChanged;
        private int attempts, consecutive;
        private nint previous;
        private bool requestedFocus, triedCaption;

        internal Request Next(nint target, uint lastInput, bool minimized, bool focused, bool verified)
        {
            // An already focused window may still be waiting for its first frame.
            // Never adopt later input as the baseline, even after a rebind.
            if (beforeStart != lastInput) inputChanged = true;
            if (target != previous || minimized || focused || !verified) consecutive = 0;
            previous = target;
            if (inputChanged || !verified || target == 0 || (focused && !minimized) || attempts >= 6)
                return Request.None;
            attempts++;
            if (minimized) return Request.Restore;
            if (++consecutive >= 3 && !requestedFocus && timeLeft())
            {
                requestedFocus = true;
                return Request.KeyboardFocus;
            }
            if (consecutive >= 4 && !triedCaption && (captionTimeLeft ?? timeLeft)())
            {
                triedCaption = true;
                return Request.CaptionClick;
            }
            return Request.Activate;
        }

        internal void TryActivate(GameWindow game)
        {
            var target = game._window;
            var foreground = GetForegroundWindow();
            bool minimized = IsIconic(target);
            if (beforeStart == null || inputChanged || LastInputTick() is not { } tick) return;
            var request = Next(target, tick, minimized, foreground == target && game.HasKeyboardFocus(),
                game.CanActivate());
            if (request == Request.None) return;

            if (!exclusive())
                throw new NavigationFailure("BetterGI 仍在运行，未接管游戏") { ReasonCode = "bettergi-running" };
            bool Unchanged()
            {
                if (LastInputTick() != beforeStart) inputChanged = true;
                return !inputChanged && GetForegroundWindow() == foreground && IsIconic(target) == minimized &&
                    game.CanActivate();
            }
            if (!Unchanged()) return;
            // Restore asynchronously. The outer loop rechecks the actual HWND before capture.
            if (request == Request.Restore)
            {
                ShowWindowAsync(target, 9); // SW_RESTORE
                return;
            }
            if (request == Request.Activate && SetForegroundWindow(target)) return;
            if (request == Request.CaptionClick)
            {
                report(game.TryCaptionClick(() => (captionTimeLeft ?? timeLeft)() && exclusive() && Unchanged(), tick));
                return;
            }
            if (foreground == 0 || GetForegroundWindow() != foreground) return;

            // A worker launched in the background may lack foreground permission. Only
            // share a queue briefly with an idle window in the same user's session.
            var thread = GetWindowThreadProcessId(foreground, out uint pid);
            var current = GetCurrentThreadId();
            if (thread == 0 || thread == current || !SameUserSession(pid, game._pid)) return;
            var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
            bool StillIdle() => GetWindowThreadProcessId(foreground, out var owner) == thread && pid == owner &&
                GetGUIThreadInfo(thread, ref info) && (info.Flags & 0x001e) == 0 && info.Capture == 0 && Unchanged();

            // Windows can flash the taskbar button instead of granting foreground access.
            // Ask only the verified game window for focus. Never toggle the whole desktop.
            if (request == Request.KeyboardFocus)
            {
                if (!StillIdle() || unchecked((uint)Environment.TickCount - tick) < 350 ||
                    SendMessageTimeoutW(target, 0, 0, 0, 2, 80, out _) == 0) return; // WM_NULL, SMTO_ABORTIFHUNG
                try
                {
                    var element = AutomationElement.FromHandle(target);
                    var candidate = FindWindow();
                    using var process = candidate.Process;
                    if (candidate.Window != target || candidate.Pid != game._pid || !timeLeft() ||
                        !exclusive() || !StillIdle() || game.HasKeyboardFocus()) return;
                    element.SetFocus();
                }
                catch (Exception ex) when (ex is InvalidOperationException or COMException or
                    ElementNotAvailableException or ElementNotEnabledException or UnauthorizedAccessException or
                    System.ComponentModel.Win32Exception or ArgumentException or TimeoutException)
                {
                    report("原神窗口未接受键盘焦点请求");
                    return;
                }
                report("已请求原神窗口获得键盘焦点，等待确认");
                return;
            }

            FocusWatcher.EnsureMessageQueue();
            if (!StillIdle() || !AttachThreadInput(current, thread, true)) return;
            try
            {
                if (StillIdle()) SetForegroundWindow(target);
            }
            finally { AttachThreadInput(current, thread, false); }
        }

        internal static bool SameUserSession(uint pid, uint gamePid)
        {
            if (!ProcessIdToSessionId(pid, out var session) ||
                !ProcessIdToSessionId(gamePid, out var expected) || session != expected) return false;
            using var process = OpenProcess(0x1000, false, pid);
            if (process.IsInvalid || !OpenProcessToken(process, 8, out var token)) return false;
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            using (var self = WindowsIdentity.GetCurrent())
                return identity.User is { } owner && self.User is { } current && owner.Equals(current);
        }
    }

    private bool HasKeyboardFocus()
    {
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(0, ref info) && info.Active == _window &&
            (info.Focus == _window || (info.Focus != 0 && IsChild(_window, info.Focus) &&
                GetWindowThreadProcessId(info.Focus, out var pid) != 0 && pid == _pid)) &&
            GetForegroundWindow() == _window;
    }

    private bool CanActivate() => !_ct.IsCancellationRequested && !_focusLost &&
        IsWindowVisible(_window) && IsWindowEnabled(_window) && GetWindow(_window, 4) == 0 &&
        GetWindowThreadProcessId(_window, out var pid) != 0 && pid == _pid &&
        WaitForSingleObject(_process, 0) == 0x102;

    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public int Size; public uint Time; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public NativeRect CaretRect;
    }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nuint wParam,
        nint lParam, uint flags, uint timeout, out nuint result);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
