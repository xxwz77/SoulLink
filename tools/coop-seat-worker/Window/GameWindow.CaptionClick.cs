using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    private const uint NcHitTest = 0x84, MouseActivate = 0x21, NcDown = 0xa1, NcUp = 0xa2, CancelMode = 0x1f;
    private const int Caption = 2; // HTCAPTION

    // Only use non-client messages addressed to this HWND. Global mouse input could land
    // in a different window after the hit test, or move the user's cursor.
    private string TryCaptionClick(Func<bool> unchanged, uint input)
    {
        const string skip = "window-caption-skip";
        string code;
        try
        {
            using var dpi = new DpiScope();
            var timer = Stopwatch.StartNew();
            var thread = GetWindowThreadProcessId(_window, out var pid);
            bool Original() => thread != 0 && pid == _pid && WaitForSingleObject(_process, 0) == 0x102 &&
                GetWindowThreadProcessId(_window, out var owner) == thread && owner == _pid;
            bool Ready()
            {
                var fg = GetWindowThreadProcessId(GetForegroundWindow(), out var fgPid);
                return fg != 0 && StartupActivation.SameUserSession(fgPid, _pid) &&
                    Idle(fg) && (fg == thread || Idle(thread)) && !HasKeyboardFocus() &&
                    !IsIconic(_window) && Original() && unchanged() && timer.ElapsedMilliseconds < 300;
            }

            nint? CheckCaption()
            {
                if (unchecked((uint)Environment.TickCount - input) < 350 || !Ready()) return null;
                var candidate = FindWindow();
                using var process = candidate.Process;
                if (candidate.Window != _window || candidate.Pid != _pid || !Original() ||
                    (GetWindowLongW(_window, -16) & 0xc00000) != 0xc00000 || // WS_CAPTION
                    !GetWindowRect(_window, out var rect)) return null;
                NativePoint origin = default;
                if (!ClientToScreen(_window, ref origin) ||
                    CaptionPoint(rect.Left, rect.Top, rect.Right, origin.Y) is not { } point ||
                    !Exposed(point) || !Ready()) return null;
                var packed = (nint)((point.X & 0xffff) | (point.Y << 16));
                if (Send(NcHitTest, 0, packed) != Caption || !Ready() || !Exposed(point) ||
                    LastInputTick() != input || _ct.IsCancellationRequested) return null;
                return packed;
            }

            nuint? Send(uint msg, nuint param, nint position)
            {
                // Reserve bounded cleanup for a matching up even when down times out.
                if (!Original()) return null;
                return SendMessageTimeoutW(_window, msg, param, position, 0x23, 60, out var result) != 0
                    ? result : null; // BLOCK | ABORTIFHUNG | ERRORONEXIT
            }
            nuint? Activate() => Send(MouseActivate, (nuint)_window, (nint)((NcDown << 16) | Caption));
            bool Click(uint message, nint point) => Send(message, Caption, point) != null;
            void EndMove()
            {
                // Default caption handling may enter the system move loop. Never cancel
                // another thread's gesture or a move initiated by new user input.
                if (Original() && LastInputTick() == input && ThreadInfo(thread) is { } state &&
                    (state.Flags & 2) != 0) Send(CancelMode, 0, 0);
            }
            code = CaptionAttempt(CheckCaption, Activate, Click, EndMove,
                () => { if (Ready()) SetForegroundWindow(_window); }, HasKeyboardFocus);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            code = skip;
        }
        return ExecutionDiagnostics.Phase(code)!;
    }

    internal static string CaptionAttempt(Func<nint?> check, Func<nuint?> activate, Func<uint, nint, bool> send,
        Action endMove, Action foreground, Func<bool> focused)
    {
        const string denied = "window-caption-denied", skip = "window-caption-skip";
        if (check() is not { } point) return skip;
        var response = activate();
        if (response is not (1 or 2)) return denied;
        if (check() != point) return skip;
        if (response == 1) // MA_ACTIVATE. MA_ACTIVATEANDEAT explicitly discards the click.
        {
            bool down, up;
            try { down = send(NcDown, point); }
            finally
            {
                try { up = send(NcUp, point); }
                finally { endMove(); }
            }
            if (!down || !up) return denied;
        }
        foreground();
        return focused() ? "window-caption-focused" : "window-caption-request";
    }

    internal static (int X, int Y)? CaptionPoint(int left, int top, int right, int clientTop)
    {
        long height = (long)clientTop - top, width = (long)right - left;
        // Stay well clear of resize edges, the system menu, caption buttons and the client.
        if (height < 12 || width < 10 * height) return null;
        long x = left + width / 2, y = top + height * 2 / 3;
        if (x is < short.MinValue or > short.MaxValue || y is < short.MinValue or > short.MaxValue)
            return null;
        return ((int)x, (int)y);
    }

    private bool Exposed((int X, int Y) point)
    {
        // WindowFromPoint can skip disabled windows. Reject overlapping windows above
        // this point too, including transparent overlays, and bound the Z-order walk.
        nint next = _window;
        for (int i = 0; i < 128; i++)
        {
            next = GetWindow(next, 3); // GW_HWNDPREV
            if (next == 0) return WindowFromPoint(new NativePoint { X = point.X, Y = point.Y }) == _window;
            if (!IsWindowVisible(next)) continue;
            if (!GetWindowRect(next, out var r) ||
                (point.X >= r.Left && point.X < r.Right && point.Y >= r.Top && point.Y < r.Bottom)) return false;
        }
        return false;
    }

    private static GuiThreadInfo? ThreadInfo(uint thread)
    {
        var state = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(thread, ref state) ? state : null;
    }

    private static bool Idle(uint thread)
    {
        if (ThreadInfo(thread) is not { } state || (state.Flags & 0x1e) != 0 || state.Capture != 0) return false;
        ReadOnlySpan<int> keys = [1, 2, 4, 5, 6, 16, 17, 18, 91, 92];
        foreach (int key in keys)
            if (GetAsyncKeyState(key) < 0) return false;
        return true;
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint window, int index);
}
