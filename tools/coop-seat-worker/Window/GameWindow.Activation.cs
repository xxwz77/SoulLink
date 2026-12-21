using System.Runtime.InteropServices;
using System.Security.Principal;
using SoulLink.Services;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    // Only before the first frame. Keep the shortcut budget across window recreation.
    internal sealed class StartupActivation(Func<bool> exclusive, Func<bool> timeLeft, Action<string> report)
    {
        private readonly StartupDesktopShortcut desktop = new();
        private uint? firstInput;
        private int attempts;

        internal bool MayAttempt(uint lastInput, bool minimized, bool foreground, bool verified)
        {
            if (!verified || (foreground && !minimized) || attempts >= 6) return false;
            firstInput ??= lastInput;
            if (firstInput != lastInput) return false;
            attempts++;
            return true;
        }

        internal void TryActivate(GameWindow game)
        {
            var target = game._window;
            var foreground = GetForegroundWindow();
            bool minimized = IsIconic(target);
            var input = new LastInput { Size = Marshal.SizeOf<LastInput>() };
            if (!GetLastInputInfo(ref input) ||
                !MayAttempt(input.Time, minimized, foreground == target, game.CanActivate())) return;

            if (!exclusive())
                throw new NavigationFailure("BetterGI 仍在运行，未接管游戏") { ReasonCode = "bettergi-running" };
            // Count a failed request only when a subsequent poll still finds the
            // window in the background. Leave time for both restore and activation.
            if (desktop.ShouldTry(target, !minimized && attempts > 1 && attempts <= 4 && timeLeft()) &&
                StartupDesktopShortcut.TryShow(foreground, input.Time, StillCurrent, game._ct, out uint tick))
            {
                firstInput = tick;
                report("已发送 Win+D，正在切回原神");
                return;
            }
            bool StillCurrent()
            {
                var candidate = FindWindow();
                using var process = candidate.Process;
                return candidate.Window == target && candidate.Pid == game._pid && exclusive() && timeLeft() &&
                    game.CanActivate() && !IsIconic(target) && GetForegroundWindow() == foreground;
            }
            // Restore asynchronously. The outer loop rechecks the actual HWND before capture.
            if (minimized)
            {
                ShowWindowAsync(target, 9); // SW_RESTORE
                return;
            }
            if (SetForegroundWindow(target) || foreground == 0 || GetForegroundWindow() != foreground) return;

            // A worker launched in the background may lack foreground permission. Only
            // share a queue briefly with an idle window in the same user's session.
            var thread = GetWindowThreadProcessId(foreground, out uint pid);
            var current = GetCurrentThreadId();
            if (thread == 0 || thread == current || !SameUserSession(pid, game._pid)) return;
            var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
            if (!GetGUIThreadInfo(thread, ref info) || (info.Flags & 0x001e) != 0 || info.Capture != 0 ||
                !Unchanged() || !AttachThreadInput(current, thread, true)) return;
            try
            {
                if (Unchanged()) SetForegroundWindow(target);
            }
            finally { AttachThreadInput(current, thread, false); }

            bool Unchanged() => GetForegroundWindow() == foreground &&
                GetWindowThreadProcessId(foreground, out var owner) == thread && pid == owner &&
                GetLastInputInfo(ref input) && input.Time == firstInput && game.CanActivate();
        }

        private static bool SameUserSession(uint pid, uint gamePid)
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
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
