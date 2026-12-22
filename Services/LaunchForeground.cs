using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using SoulLink.Relay;

namespace SoulLink.Services;

/// <summary>Hands a launched GUI window focus on its own interactive Windows desktop.</summary>
internal static class LaunchForeground
{
    private static readonly TimeSpan StartupLimit = TimeSpan.FromSeconds(8);

    internal sealed record DesktopSnapshot(SessionExplorer.Binding Session, IntPtr ForegroundWindow,
        int ForegroundPid, uint LastInput, long CapturedAt);

    internal readonly record struct Outcome(bool Confirmed, string Diagnostic);
    private enum ForegroundState { Unchanged, TemporarilyUnavailable, Moved, InputChanged, InputUnavailable }

    internal static DesktopSnapshot? CaptureDesktop(int sessionId, string expectedOwnerSid)
        => CaptureDesktop(sessionId, expectedOwnerSid, out _);

    internal static DesktopSnapshot? CaptureDesktop(int sessionId, string expectedOwnerSid, out string diagnostic)
    {
        try
        {
            if (sessionId <= 0 || !IsCurrentSession(sessionId))
            {
                diagnostic = "捕获桌面失败：助手不在目标 Windows 会话。";
                return null;
            }
            if (SessionExplorer.Inspect(sessionId) is not { } session || !HasNormalInputDesktop(sessionId))
            {
                diagnostic = "捕获桌面失败：目标会话的活动输入桌面不可用。";
                return null;
            }
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.IsSystem || identity.User?.Value != session.OwnerSid ||
                expectedOwnerSid.Length > 0 && expectedOwnerSid != session.OwnerSid)
            {
                diagnostic = "捕获桌面失败：会话所有者验证未通过。";
                return null;
            }
            if (!ReadLastInput(out uint lastInput))
            {
                diagnostic = "捕获桌面失败：无法读取目标会话的输入状态。";
                return null;
            }
            IntPtr foreground = GetForegroundWindow();
            diagnostic = "";
            return new DesktopSnapshot(session, foreground, WindowPid(foreground), lastInput, DateTime.UtcNow.ToFileTimeUtc());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or
            UnauthorizedAccessException or System.Security.SecurityException)
        {
            diagnostic = "捕获桌面失败：无法验证目标会话的桌面或身份。";
            return null;
        }
    }

    internal static Outcome ActivateNewProcess(Process started, DesktopSnapshot desktop, CancellationToken ct,
        Func<bool> authorize)
    {
        try
        {
            // Read the creation time from the handle returned by the actual launch.
            if (!GetProcessTimes(started.SafeHandle, out long created, out _, out _, out _))
                return new(false, "无法从已创建进程的句柄确认启动时间。");
            return ActivateWithin(started.Id, created, desktop, StartupLimit, StartupLimit, ct, authorize, useForegroundInputQueue: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or UnauthorizedAccessException or
            System.Security.SecurityException)
        {
            return new(false, "无法验证已创建进程的句柄。");
        }
    }

    internal static bool Activate(int pid, long creationTime, DesktopSnapshot desktop,
        CancellationToken ct = default, Func<bool>? authorize = null)
        => TryActivate(pid, creationTime, desktop, ct, authorize).Confirmed;

    internal static bool ActivateBgi(int pid, long creationTime, DesktopSnapshot desktop,
        CancellationToken ct, Func<bool>? authorize)
        => ActivateWithin(pid, creationTime, desktop, StartupLimit, StartupLimit, ct, authorize,
            useForegroundInputQueue: true).Confirmed;

    private static Outcome TryActivate(int pid, long creationTime, DesktopSnapshot desktop,
        CancellationToken ct, Func<bool>? authorize)
        => ActivateWithin(pid, creationTime, desktop, StartupLimit, StartupLimit, ct, authorize);

    internal static Outcome ActivateWithin(int pid, long creationTime, DesktopSnapshot desktop,
        TimeSpan startupLimit, TimeSpan budget, CancellationToken ct, Func<bool>? authorize,
        bool useForegroundInputQueue = false)
        => ActivateCore(pid, creationTime, desktop, startupLimit, budget, ct, authorize, useForegroundInputQueue, null);

    internal static Outcome ActivateExistingBgi(int pid, string expectedImage, DesktopSnapshot desktop,
        CancellationToken ct, Func<bool> authorize)
    {
        if (pid <= 0 || !BgiSessionLaunch.TryExecutable(expectedImage, out string image))
            return new(false, "无法确认已有 BetterGI 的程序路径。");
        using var process = OpenProcess(0x1000, false, (uint)pid);
        if (process.IsInvalid || !GetProcessTimes(process, out long creation, out _, out _, out _))
            return new(false, "无法验证已有 BetterGI 的进程实例。");
        return ActivateCore(pid, creation, desktop, StartupLimit, StartupLimit, ct, authorize, true, image);
    }

    private static Outcome ActivateCore(int pid, long creationTime, DesktopSnapshot desktop,
        TimeSpan startupLimit, TimeSpan budget, CancellationToken ct, Func<bool>? authorize,
        bool useForegroundInputQueue, string? existingBgiImage)
    {
        try
        {
            if (CheckDesktop(desktop, ct, authorize) is { } unavailable) return new(false, unavailable);
            if (pid <= 0 || (existingBgiImage == null && creationTime < desktop.CapturedAt))
                return new(false, "进程启动时间或标识不符合本次启动。");
            var age = existingBgiImage == null ? DateTime.UtcNow - DateTime.FromFileTimeUtc(creationTime) : TimeSpan.Zero;
            if (age < TimeSpan.Zero || age >= startupLimit)
                return new(false, "已错过本次启动的窗口确认时限。");

            const uint queryLimitedInformation = 0x1000, synchronize = 0x00100000, waitTimeout = 258;
            using var target = OpenProcess(queryLimitedInformation | synchronize, false, (uint)pid);
            if (target.IsInvalid || !GetProcessTimes(target, out long actualCreation, out _, out _, out _) ||
                actualCreation != creationTime || !ProcessIdToSessionId((uint)pid, out uint targetSession) ||
                targetSession != (uint)desktop.Session.SessionId || !HasOwner(target, desktop.Session.OwnerSid))
                return new(false, "已创建进程的标识、启动时间、会话或所有者校验未通过。");

            if (existingBgiImage != null)
            {
                var path = new StringBuilder(32768);
                int length = path.Capacity;
                if (!QueryFullProcessImageNameW(target, 0, path, ref length) ||
                    !string.Equals(path.ToString(), existingBgiImage, StringComparison.OrdinalIgnoreCase))
                    return new(false, "已有 BetterGI 的程序路径与请求不一致。");
            }

            var wait = Stopwatch.StartNew();
            TimeSpan remaining = startupLimit - age;
            if (budget < remaining) remaining = budget;
            bool sawWindow = false, sawUsableWindow = false, restoreRequested = false;
            int attempts = 0;
            Outcome? lastAttempt = null;
            while (wait.Elapsed < remaining)
            {
                if (ct.IsCancellationRequested) return new(false, "焦点确认已取消或已到时限。");
                if (WaitForSingleObject(target, 0) != waitTimeout) return new(false, "目标进程已退出或无法确认仍在运行。");
                IntPtr foreground = GetForegroundWindow();
                if (HasKeyboardFocus(foreground, pid))
                    return VerifiedDesktop(desktop, pid, ct, authorize, "目标窗口自行成为前台。");

                ForegroundState state = WindowPid(foreground) == pid ? ForegroundState.Unchanged : ReadForegroundState(desktop, foreground);
                // A resumed RDP desktop can deliver mouse activity after the launch was
                // dispatched. Only settle input on the same shell desktop background.
                if (useForegroundInputQueue && state == ForegroundState.InputChanged &&
                    foreground == desktop.ForegroundWindow && foreground != IntPtr.Zero &&
                    foreground == GetShellWindow() && WindowPid(foreground) == desktop.ForegroundPid &&
                    ReadLastInput(out uint tick))
                {
                    if (unchecked((uint)Environment.TickCount - tick) < 350)
                    {
                        ct.WaitHandle.WaitOne(80);
                        continue;
                    }
                    desktop = desktop with { LastInput = tick };
                    state = ReadForegroundState(desktop, GetForegroundWindow());
                }
                // Task startup can change the active window before BGI finishes loading.
                // Accept that transition only when no new input selected the other window.
                if (useForegroundInputQueue && state == ForegroundState.Moved)
                {
                    int currentPid = WindowPid(foreground);
                    using var current = OpenProcess(0x1000, false, (uint)currentPid);
                    if (!current.IsInvalid && HasOwner(current, desktop.Session.OwnerSid) &&
                        !ct.WaitHandle.WaitOne(120) && GetForegroundWindow() == foreground &&
                        ReadLastInput(out uint latest) && latest == desktop.LastInput)
                    {
                        desktop = desktop with { ForegroundWindow = foreground, ForegroundPid = currentPid };
                        state = ReadForegroundState(desktop, GetForegroundWindow());
                    }
                }
                if (state is not (ForegroundState.Unchanged or ForegroundState.TemporarilyUnavailable))
                    return new(false, DescribeState(state));

                IntPtr window = FindWindow(pid, out bool observed);
                sawWindow |= observed;
                sawUsableWindow |= window != IntPtr.Zero;
                // NULL can occur mid-transition. Wait for the captured foreground to return
                // before attempting activation, even if a candidate was found in the same pass.
                if (window != IntPtr.Zero && state == ForegroundState.Unchanged)
                {
                    var outcome = ClaimWindow(window, pid, desktop, ct, authorize, useForegroundInputQueue,
                        ref restoreRequested, remaining - wait.Elapsed, attempts > 0, out bool retryable);
                    if (outcome is { } result)
                    {
                        if (!retryable || !useForegroundInputQueue || ++attempts >= 3) return result;
                        lastAttempt = result;
                        // Retry only the attested window. Never minimize other windows
                        // or rewrite the desktop's original input timestamp.
                    }
                }

                if (ct.WaitHandle.WaitOne(80)) return new(false, "焦点确认已取消或已到时限。");
            }
            return lastAttempt ?? new Outcome(false, sawUsableWindow ? "已找到目标窗口，但前台窗口在时限内仍不可确认。"
                : sawWindow ? "等待超时：目标进程有窗口，未找到可激活的顶层窗口。"
                : "等待超时：目标进程未出现顶层窗口。");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or
            UnauthorizedAccessException or System.Security.SecurityException or OperationCanceledException)
        {
            return new(false, "窗口确认中断：系统未能继续验证目标桌面或进程。");
        }
    }

    private static bool IsCurrentSession(int sessionId)
        => ProcessIdToSessionId((uint)Environment.ProcessId, out uint actual) && actual == (uint)sessionId;

    internal static BgiGameRestore.Result RestoreDragonGame(string bgiExe, DesktopSnapshot desktop, CancellationToken ct,
        out BgiGameRestore.Handoff? handoff)
    {
        handoff = null;
        string? game = BgiGameRestore.ReadGame(bgiExe);
        if (game == null) return BgiGameRestore.Result.Unbound;
        var binding = desktop.Session;
        int pid = UniqueGamePid(binding.SessionId);
        if (pid == 0) return BgiGameRestore.Result.NoTarget;
        using var process = OpenProcess(0x1000 | 0x100000, false, (uint)pid);
        if (process.IsInvalid || !HasOwner(process, binding.OwnerSid) ||
            !ProcessIdToSessionId((uint)pid, out uint session) || session != binding.SessionId)
            return BgiGameRestore.Result.NoTarget;
        var image = new StringBuilder(32768);
        int size = image.Capacity;
        if (!QueryFullProcessImageNameW(process, 0, image, ref size) ||
            !string.Equals(image.ToString(), game, StringComparison.OrdinalIgnoreCase))
            return BgiGameRestore.Result.NoTarget;

        var window = UniqueGameWindow(pid);
        if (window == 0) return BgiGameRestore.Result.NoTarget;
        bool? Minimized() => WaitForSingleObject(process, 0) == 258 && WindowPid(window) == pid &&
            IsWindowVisible(window) && IsWindowEnabled(window) ? IsIconic(window) : null;
        bool SameTarget() => CheckDesktop(desktop, ct, null) == null &&
            ReadForegroundState(desktop, GetForegroundWindow()) == ForegroundState.Unchanged &&
            HasOwner(process, binding.OwnerSid) && UniqueGameWindow(pid) == window;
        bool Restore()
        {
            const int showNoActivate = 4; // SW_SHOWNOACTIVATE, never SW_RESTORE or a focus request.
            return string.Equals(BgiGameRestore.ReadGame(bgiExe), game, StringComparison.OrdinalIgnoreCase) &&
                UniqueGamePid(binding.SessionId) == pid && SameTarget() && Minimized() == true &&
                !ct.IsCancellationRequested && ShowWindowAsync(window, showNoActivate);
        }
        var result = BgiGameRestore.Restore(Minimized, Restore, ct);
        if (result == BgiGameRestore.Result.AlreadyVisible &&
            GetProcessTimes(process, out long created, out _, out _, out _))
        {
            // The preflight handle closes on return. Reopen and compare its creation
            // time before acting. Do not adopt a replacement game, even with a reused PID.
            bool? Observe()
            {
                if (!ReadLastInput(out var input) || input != desktop.LastInput ||
                    WindowPid(window) != pid || !IsWindowVisible(window) || !IsWindowEnabled(window))
                    return null;
                return IsIconic(window);
            }
            bool RestoreDuringLaunch()
            {
                if (ct.IsCancellationRequested || CheckDesktop(desktop, ct, null) != null ||
                    !string.Equals(BgiGameRestore.ReadGame(bgiExe), game, StringComparison.OrdinalIgnoreCase) ||
                    UniqueGamePid(binding.SessionId) != pid) return false;
                using var live = OpenProcess(0x1000 | 0x100000, false, (uint)pid);
                return !live.IsInvalid && GetProcessTimes(live, out var start, out _, out _, out _) &&
                    start == created && HasOwner(live, binding.OwnerSid) &&
                    ProcessIdToSessionId((uint)pid, out var sessionId) && sessionId == binding.SessionId &&
                    UniqueGameWindow(pid) == window && WaitForSingleObject(live, 0) == 258 &&
                    Observe() == true && !ct.IsCancellationRequested && ShowWindowAsync(window, 4);
            }
            handoff = new BgiGameRestore.Handoff(Observe, RestoreDuringLaunch);
        }
        return result == BgiGameRestore.Result.Restored && (!SameTarget() || Minimized() != false)
            ? BgiGameRestore.Result.Failed : result;
    }

    private static int UniqueGamePid(int session)
    {
        int found = 0;
        foreach (string name in new[] { "YuanShen", "GenshinImpact" })
        {
            foreach (var candidate in Process.GetProcessesByName(name))
            using (candidate)
            {
                if (!ProcessIdToSessionId((uint)candidate.Id, out uint actual) || actual != session) continue;
                found = found == 0 ? candidate.Id : -1;
            }
        }
        return found > 0 ? found : 0;
    }

    private static IntPtr UniqueGameWindow(int pid)
    {
        IntPtr found = 0;
        var name = new StringBuilder(128);
        bool complete = EnumWindows((window, _) =>
        {
            if (WindowPid(window) != pid || !IsWindowVisible(window) || GetWindow(window, 4) != 0 ||
                GetClassNameW(window, name, name.Capacity) == 0 || name.ToString() != "UnityWndClass") return true;
            if (found != 0) return false;
            found = window;
            return true;
        }, 0);
        return complete ? found : 0;
    }

    private static bool HasOwner(SafeProcessHandle target, string expectedOwnerSid)
    {
        const uint tokenQuery = 8;
        if (!OpenProcessToken(target, tokenQuery, out var token)) return false;
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            return identity.User?.Value == expectedOwnerSid && !identity.IsSystem;
    }

    private static string? CheckDesktop(DesktopSnapshot desktop, CancellationToken ct, Func<bool>? authorize)
    {
        if (ct.IsCancellationRequested) return "焦点确认已取消或已到时限。";
        if (!IsCurrentSession(desktop.Session.SessionId) ||
            SessionExplorer.Inspect(desktop.Session.SessionId) != desktop.Session || !HasNormalInputDesktop(desktop.Session.SessionId))
            return "目标会话登录或输入桌面已变化。";
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem || identity.User?.Value != desktop.Session.OwnerSid) return "目标会话所有者已变化。";
        return authorize?.Invoke() == false ? "焦点请求已取消：目标会话授权未通过。" : null;
    }

    private static bool HasKeyboardFocus(IntPtr window, int pid)
    {
        if (window == IntPtr.Zero || !IsWindowVisible(window) || !IsWindowEnabled(window) || IsIconic(window)) return false;
        uint thread = GetWindowThreadProcessId(window, out int owner);
        var gui = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && owner == pid && GetGUIThreadInfo(thread, ref gui) &&
            WindowPid(gui.Focus) == pid && GetForegroundWindow() == window;
    }

    private static Outcome VerifiedDesktop(DesktopSnapshot desktop, int pid, CancellationToken ct, Func<bool>? authorize, string evidence)
    {
        if (CheckDesktop(desktop, ct, authorize) is { } unavailable) return new(false, unavailable);
        return HasKeyboardFocus(GetForegroundWindow(), pid) ? new(true, evidence) : new(false, "确认时目标窗口已失去键盘焦点。");
    }

    private static ForegroundState ReadForegroundState(DesktopSnapshot desktop, IntPtr foreground)
    {
        if (!ReadLastInput(out uint lastInput)) return ForegroundState.InputUnavailable;
        return ClassifyForeground(desktop, foreground, WindowPid(foreground), lastInput);
    }

    private static ForegroundState ClassifyForeground(DesktopSnapshot desktop, IntPtr foreground, int pid, uint lastInput)
    {
        if (lastInput != desktop.LastInput) return ForegroundState.InputChanged;
        if (foreground == IntPtr.Zero && desktop.ForegroundWindow == IntPtr.Zero) return ForegroundState.Unchanged;
        if (foreground == IntPtr.Zero || pid <= 0) return ForegroundState.TemporarilyUnavailable;
        return foreground == desktop.ForegroundWindow && pid == desktop.ForegroundPid
            ? ForegroundState.Unchanged : ForegroundState.Moved;
    }

    private static string DescribeState(ForegroundState state) => state switch
    {
        ForegroundState.TemporarilyUnavailable => "准备激活时暂时无法读取前台窗口。",
        ForegroundState.Moved => "前台已转移到其他窗口，已停止焦点切换。",
        ForegroundState.InputChanged => "目标会话在启动后出现新的输入活动，已停止焦点切换。",
        _ => "无法读取目标会话输入状态，已停止焦点切换。"
    };

    private static bool ReadLastInput(out uint tick)
    {
        var info = new LastInputInfo { Size = 8 };
        bool ok = GetLastInputInfo(ref info);
        tick = info.Tick;
        return ok;
    }

    private static int WindowPid(IntPtr window)
    {
        if (window == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(window, out int pid);
        return pid;
    }

    internal static IntPtr FindResponsiveWindow(int pid)
    {
        const uint nullMessage = 0, abortIfHung = 2;
        IntPtr window = FindWindow(pid, out _);
        return window != IntPtr.Zero &&
            SendMessageTimeoutW(window, nullMessage, IntPtr.Zero, IntPtr.Zero, abortIfHung, 80, out _) != IntPtr.Zero &&
            WindowPid(window) == pid ? window : IntPtr.Zero;
    }

    private static IntPtr FindWindow(int pid, out bool observed)
    {
        const int ownerWindow = 4;
        const int extendedStyle = -20;
        const int toolWindow = 0x00000080;
        const int appWindow = 0x00040000;
        const int noActivate = 0x08000000;
        const int cloaked = 14;
        IntPtr candidate = IntPtr.Zero;
        bool sawWindow = false;
        EnumWindows((window, _) =>
        {
            if (WindowPid(window) != pid) return true;
            sawWindow = true;
            if (!IsWindowVisible(window) || !IsWindowEnabled(window)) return true;
            int style = GetWindowLongW(window, extendedStyle);
            if ((style & noActivate) != 0 || (style & toolWindow) != 0 && (style & appWindow) == 0) return true;
            IntPtr owner = GetWindow(window, ownerWindow);
            if (owner != IntPtr.Zero && IsWindowEnabled(owner) && (style & appWindow) == 0) return true;
            if (DwmGetWindowAttribute(window, cloaked, out int hidden, sizeof(int)) == 0 && hidden != 0) return true;
            candidate = window;
            return false;
        }, IntPtr.Zero);
        observed = sawWindow;
        return candidate;
    }

    private static Outcome? ClaimWindow(IntPtr window, int pid, DesktopSnapshot desktop,
        CancellationToken ct, Func<bool>? authorize, bool useForegroundInputQueue, ref bool restoreRequested,
        TimeSpan remaining, bool previousAttempt, out bool retryable)
    {
        retryable = false;
        if (CheckDesktop(desktop, ct, authorize) is { } unavailable) return new(false, unavailable);
        if (WindowPid(window) != pid) return new(false, "准备激活时目标窗口已关闭或更换。");

        IntPtr foreground = GetForegroundWindow();
        if (HasKeyboardFocus(foreground, pid)) return VerifiedDesktop(desktop, pid, ct, authorize, "目标窗口已在前台。");
        ForegroundState state = WindowPid(foreground) == pid ? ForegroundState.Unchanged : ReadForegroundState(desktop, foreground);
        if (state == ForegroundState.TemporarilyUnavailable) return null;
        if (state != ForegroundState.Unchanged) return new(false, DescribeState(state));
        if (IsIconic(window))
        {
            if (restoreRequested) return null;
            restoreRequested = true;
            return ShowWindowAsync(window, 9) ? null : new(false, "Windows 未接受还原目标窗口的请求。"); // SW_RESTORE
        }
        if (!IsWindowVisible(window) || !IsWindowEnabled(window))
            return new(false, "准备激活时目标窗口已不可用。");

        // SetForegroundWindow has no GetLastError contract. Report its documented BOOL.
        bool accepted = SetForegroundWindow(window);
        string call = accepted ? "SetForegroundWindow 返回 1" : "SetForegroundWindow 返回 0，Windows 未接受激活请求";
        if (!accepted && useForegroundInputQueue &&
            TryActivateFromForegroundQueue(window, pid, desktop, ct, authorize, out bool attachedResult))
        {
            accepted = attachedResult;
            call = accepted ? "通过目标桌面的前台输入队列激活" : "通过目标桌面的前台输入队列重试，Windows 未接受激活请求";
        }
        // A background role agent can be denied even on the foreground input queue.
        // Ask the UI Automation provider for this exact window to focus it. SetFocus
        // can itself advance the last-input tick; the actual foreground is read first below.
        foreground = GetForegroundWindow();
        if ((!accepted || previousAttempt || WindowPid(foreground) == pid && !HasKeyboardFocus(foreground, pid)) &&
            useForegroundInputQueue && FindResponsiveWindow(pid) == window &&
            (WindowPid(foreground) == pid || ReadForegroundState(desktop, foreground) == ForegroundState.Unchanged) &&
            CheckDesktop(desktop, ct, authorize) == null)
        {
            try
            {
                var element = AutomationElement.FromHandle(window);
                if (CheckDesktop(desktop, ct, authorize) is { } changed) return new(false, changed);
                foreground = GetForegroundWindow();
                state = WindowPid(foreground) == pid ? ForegroundState.Unchanged : ReadForegroundState(desktop, foreground);
                if (state != ForegroundState.Unchanged || WindowPid(window) != pid)
                    return new(false, state == ForegroundState.Unchanged ? "准备激活时目标窗口已关闭或更换。" : DescribeState(state));
                element.SetFocus();
                call = "已通过 UI Automation 请求目标窗口焦点";
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException or
                ElementNotAvailableException or ElementNotEnabledException or UnauthorizedAccessException)
            {
                call = "目标窗口暂未接受 UI Automation 焦点请求";
            }
        }
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 500 && wait.Elapsed < remaining)
        {
            foreground = GetForegroundWindow();
            if (HasKeyboardFocus(foreground, pid))
                return VerifiedDesktop(desktop, pid, ct, authorize, call + "，已确认目标窗口在前台。");
            state = WindowPid(foreground) == pid ? ForegroundState.Unchanged : ReadForegroundState(desktop, foreground);
            if (state is not (ForegroundState.Unchanged or ForegroundState.TemporarilyUnavailable))
                return new(false, call + "。" + DescribeState(state));
            if (ct.WaitHandle.WaitOne(20)) return new(false, call + "，焦点确认已取消或已到时限。");
        }
        retryable = true;
        return new(false, accepted ? call + "，等待实际前台确认超时。" : call + "。");
    }

    private static bool TryActivateFromForegroundQueue(IntPtr window, int pid, DesktopSnapshot desktop,
        CancellationToken ct, Func<bool>? authorize, out bool accepted)
    {
        accepted = false;
        IntPtr foreground = GetForegroundWindow();
        if (ReadForegroundState(desktop, foreground) != ForegroundState.Unchanged ||
            CheckDesktop(desktop, ct, authorize) != null)
            return false;

        uint foregroundThread = GetWindowThreadProcessId(foreground, out int foregroundPid);
        uint currentThread = GetCurrentThreadId();
        if (foregroundThread == 0 || foregroundThread == currentThread || foregroundPid != desktop.ForegroundPid ||
            !ProcessIdToSessionId((uint)foregroundPid, out uint session) || session != (uint)desktop.Session.SessionId)
            return false;

        using var foregroundProcess = OpenProcess(0x1000, false, (uint)foregroundPid);
        if (foregroundProcess.IsInvalid || !HasOwner(foregroundProcess, desktop.Session.OwnerSid)) return false;

        const uint interactiveGuiFlags = 0x001E; // Move/size and the three menu states.
        var gui = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(foregroundThread, ref gui) ||
            (gui.Flags & interactiveGuiFlags) != 0 || gui.Capture != IntPtr.Zero)
            return false;

        // The role agent's pipe thread may not have an input queue yet.
        PeekMessageW(out _, IntPtr.Zero, 0, 0, 0);
        if (ct.IsCancellationRequested || GetForegroundWindow() != foreground ||
            ReadForegroundState(desktop, foreground) != ForegroundState.Unchanged ||
            !AttachThreadInput(currentThread, foregroundThread, true))
            return false;

        try
        {
            // Do not wait or do IPC with the input queues attached.
            if (ct.IsCancellationRequested || ReadForegroundState(desktop, GetForegroundWindow()) != ForegroundState.Unchanged ||
                WindowPid(window) != pid || !IsWindowVisible(window) || !IsWindowEnabled(window))
                return false;
            accepted = SetForegroundWindow(window);
            return true;
        }
        finally
        {
            AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    private static bool HasNormalInputDesktop(int sessionId)
    {
        var name = new StringBuilder(16);
        IntPtr station = GetProcessWindowStation();
        return station != IntPtr.Zero &&
            GetUserObjectInformationW(station, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().Equals("WinSta0", StringComparison.OrdinalIgnoreCase) && AgentSecurity.InputDesktopReady(sessionId);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size, Tick; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int CaretLeft, CaretTop, CaretRight, CaretBottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowMessage
    {
        public IntPtr Window;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(IntPtr window, StringBuilder name, int count);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out UIntPtr result);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PeekMessageW(out WindowMessage message, IntPtr window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint thread, uint targetThread, bool attach);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(IntPtr obj, int index, StringBuilder name, int length, out int needed);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);
    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint pid, out uint sessionId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
}
