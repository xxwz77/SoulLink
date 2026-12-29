#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;

namespace SoulLink.Relay;

internal static partial class SessionProgramLaunch
{
    internal const string HelperArgument = "--session-desktop-program-v1";
    internal const string BatChildArgument = "--desktop-bat-child-v1";
    private const string EnvironmentPrefix = "SOULLINK_DESKTOP_BAT_";
    private const string NoDesktop = "无法确认目标 Windows 会话及其桌面权限。";
    private const string NoExplorer = "无法核实资源管理器与目标 Windows 账户属于同一次登录。请在目标会话打开桌面后重试。";
    private const string UserCancelled = "目标会话取消了 Windows 管理员授权。";
    private const string UnknownLaunch = "未确认程序是否已启动。请先查看目标会话中的程序和 Windows 授权提示。";
    private const int BgiForegroundUnconfirmed = 20;
    internal const string BgiForegroundCapabilityHeader = "X-SoulLink-Bgi-Foreground";
    internal const string BgiForegroundFailure = "BetterGI 可能已启动，但未确认窗口取得前台。请查看目标会话。";
    internal const string BgiForegroundSuccess = "已确认 BetterGI 窗口在前台。";

    internal sealed record Request(SessionExplorer.Binding Session, string Exe, string Arguments, string WorkingDirectory,
        bool HiddenBat, int ExistingBgiPid = 0, string? FlowMode = null);
    internal sealed record Reply(bool Ok, string Message, bool? BgiForegroundConfirmed = null, int Pid = 0);
    internal enum ConsentCheck
    {
        Allowed = 0,
        NoLinkedAdministrator = 13,
        UnverifiedToken,
        CredentialsRequired,
        SilentElevation,
        UacDisabled,
        UnverifiedPolicy,
        UnverifiedSession,
    }

    internal static string PipeName(string key) => "SoulLink_DesktopProgram_" + key;

    internal static int RunHelper(string[] args)
    {
        if (args.Length != 3 || args[0] != HelperArgument || !Guid.TryParseExact(args[1], "N", out var key) ||
            !uint.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint host) || host == 0)
            return 2;

        using var current = Process.GetCurrentProcess();
        if (SessionExplorer.InspectLoggedOn(current.SessionId) is not { } binding || !MatchesCurrentUser(binding))
            return 5;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            using var pipe = SessionExplorer.OpenPipe(PipeName(key.ToString("N")));
            pipe.Connect(4000);
            if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != host) return 5;
            var request = BgiQueuePipe.ReadAsync<Request>(pipe, deadline.Token).GetAwaiter().GetResult();
            bool Authorized() => !deadline.IsCancellationRequested && request.Session == binding && MatchesCurrentUser(binding);
            if (request.FlowMode != null)
            {
                deadline.CancelAfter(Timeout.Infinite);
                _ = WatchCommandPipeAsync(pipe, deadline);
            }
            var result = Execute(request, Authorized, deadline.Token);
            BgiQueuePipe.WriteAsync(pipe, result, deadline.Token).GetAwaiter().GetResult();
            return result.Ok ? 0 : 5;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or
            OperationCanceledException or JsonException or Win32Exception)
        {
            return 5;
        }
    }

    internal static Reply Execute(Request request, Func<bool> authorize, CancellationToken ct = default)
    {
        if (request.Session == null || !authorize()) return new(false, NoDesktop);
        if (request.FlowMode != null)
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!SessionExplorer.IsOrdinary(identity) || request.HiddenBat || request.ExistingBgiPid != 0 || request.Exe != "")
                return new(false, "此动作仅支持目标用户的普通权限会话。");
            return ExecuteFlowCommand(request.FlowMode, request.Arguments, request.WorkingDirectory, authorize, ct, RunCommandProcess);
        }
        if (!TryPrepare(request, out string exe, out string directory))
            return new(false, "请选择本机磁盘上的 EXE 文件及有效的工作目录。");
        try
        {
            using var image = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!authorize()) return new(false, NoDesktop);
            string manifest = BgiSessionLaunch.ReadManifestLevel(exe);
            bool isBgi = Path.GetFileName(exe).Equals("BetterGI.exe", StringComparison.OrdinalIgnoreCase);
            if (request.ExistingBgiPid > 0)
            {
                if (!isBgi || !string.IsNullOrWhiteSpace(request.Arguments)) return new(false, NoDesktop);
                var desktop = LaunchForeground.CaptureDesktop(request.Session.SessionId, request.Session.OwnerSid, out string diagnostic);
                if (desktop == null) return new(false, diagnostic);
                var focus = LaunchForeground.ActivateExistingBgi(request.ExistingBgiPid, exe, desktop, ct, authorize);
                return new(focus.Confirmed, focus.Confirmed ? "已有 BetterGI 窗口已取得前台，已保留当前任务。"
                    : "未确认已有 BetterGI 窗口取得前台。" + focus.Diagnostic, focus.Confirmed, request.ExistingBgiPid);
            }
            using var identity = WindowsIdentity.GetCurrent();
            bool desktopAdmin = HasExistingAdministratorAuthority(identity);
            if (request.HiddenBat)
            {
                bool direct = !isBgi && string.IsNullOrWhiteSpace(request.Arguments) && (desktopAdmin || manifest == "asInvoker");
                var launched = StartThroughBat(request, exe, directory, direct, authorize);
                return isBgi && launched.Ok ? launched with { BgiForegroundConfirmed = true, Message = BgiForegroundSuccess } : launched;
            }

            bool useConsent = manifest == "requireAdministrator" && !desktopAdmin;
            if (isBgi)
                return StartBgiThroughExplorer(exe, request.Arguments, directory, request.Session, useConsent, authorize,
                    pid => MatchesExplorer(pid, request.Session, desktopAdmin), InspectSameUserConsent, ct);
            return SubmitThroughExplorer(useConsent, authorize, pid => MatchesExplorer(pid, request.Session, desktopAdmin),
                InspectSameUserConsent, verify => RdpDropDestination.SubmitDesktopProgramLaunch(exe,
                    request.Arguments, directory, useConsent, verify));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new(false, UserCancelled);
        }
        catch (Win32Exception ex)
        {
            return new(false, $"Windows 拒绝启动程序（错误 {ex.NativeErrorCode}）。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return new(false, "目标 Windows 用户无法读取程序、工作目录或启动脚本。");
        }
    }

    internal static Reply StartBgiThroughExplorer(string exe, string arguments, string directory,
        SessionExplorer.Binding binding, bool useConsent, Func<bool> authorize, Func<uint, bool> matchesExplorer,
        Func<ConsentCheck> checkConsent, CancellationToken ct)
    {
        var desktop = LaunchForeground.CaptureDesktop(binding.SessionId, binding.OwnerSid, out string diagnostic);
        if (desktop == null) return new(false, diagnostic);
        uint shellPid = 0;
        SafeProcessHandle? shell = null;
        try
        {
            var submitted = SubmitThroughExplorer(useConsent, authorize, pid =>
            {
                if (!matchesExplorer(pid)) return false;
                if (shell != null) return shellPid == pid && !shell.IsInvalid;
                shell = SessionExplorer.OpenBgiExplorer(pid);
                shellPid = pid;
                return !shell.IsInvalid;
            }, checkConsent, verify => RdpDropDestination.SubmitDesktopProgramLaunch(exe, arguments, directory, useConsent, verify));
            if (!submitted.Ok) return submitted;
            if (shell == null) return new(false, BgiForegroundFailure);
            var (pid, foreground) = SessionExplorer.ConfirmExplorerBgi(shellPid, shell, exe, desktop, ct, authorize);
            ApplicationLog.Write("BGI", $"资源管理器启动 PID {pid} · 前台确认 {foreground.Confirmed} · {foreground.Diagnostic}",
                binding.SessionId.ToString(CultureInfo.InvariantCulture));
            return new(foreground.Confirmed, foreground.Confirmed ? BgiForegroundSuccess
                : $"{BgiForegroundFailure}{foreground.Diagnostic}", foreground.Confirmed, pid);
        }
        finally { shell?.Dispose(); }
    }

    internal static Reply SubmitThroughExplorer(bool useConsent, Func<bool> authorize, Func<uint, bool> matchesExplorer,
        Func<ConsentCheck> checkConsent, Func<Func<uint, bool>, RdpDropDestination.ExplorerLaunch> submit)
    {
        if (!authorize()) return new(false, DescribeConsent(ConsentCheck.UnverifiedSession));
        var initial = useConsent ? checkConsent() : ConsentCheck.Allowed;
        if (initial != ConsentCheck.Allowed) return new(false, DescribeConsent(initial));

        string failure = NoExplorer;
        var submitted = submit(pid =>
        {
            if (!authorize())
            {
                failure = DescribeConsent(ConsentCheck.UnverifiedSession);
                return false;
            }
            if (!matchesExplorer(pid)) return false;
            var current = useConsent ? checkConsent() : ConsentCheck.Allowed;
            if (current != ConsentCheck.Allowed)
            {
                failure = DescribeConsent(current);
                return false;
            }
            return true;
        });
        return submitted switch
        {
            RdpDropDestination.ExplorerLaunch.Submitted => new(true, "资源管理器已接受启动请求。"),
            RdpDropDestination.ExplorerLaunch.Cancelled => new(false, UserCancelled),
            RdpDropDestination.ExplorerLaunch.Unknown => new(false, UnknownLaunch),
            _ => new(false, failure),
        };
    }

    private static bool TryPrepare(Request request, out string exe, out string directory)
    {
        exe = directory = "";
        if (!SessionExplorer.TryNormalizePath(request.Exe, out exe) || !RdpFileDropProtocol.IsLocalDrive(exe[..3]) ||
            !Path.GetExtension(exe).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            request.Arguments is not { Length: <= 24000 } || request.Arguments.Contains('\0')) return false;
        string? working = string.IsNullOrEmpty(request.WorkingDirectory) ? Path.GetDirectoryName(exe) : request.WorkingDirectory;
        return SessionExplorer.TryNormalizePath(working, out directory) && RdpFileDropProtocol.IsLocalDrive(directory[..3]) &&
            HasLocalAttributes(exe, directory: false) && HasLocalAttributes(directory, directory: true);
    }

    private static bool HasLocalAttributes(string path, bool directory)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (((attributes & FileAttributes.Directory) != 0) != directory) return false;
            for (string? part = path; part != null; part = Path.GetDirectoryName(part))
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static Reply StartThroughBat(Request request, string exe, string directory, bool direct, Func<bool> authorize)
    {
        string? self = Environment.ProcessPath;
        if (!BgiSessionLaunch.IsHelperImage(self) || !SessionExplorer.TryNormalizePath(self, out string helper))
            return new(false, "找不到目标会话的受保护启动助手。");
        var temp = Directory.CreateTempSubdirectory("sl-program-");
        string script = Path.Combine(temp.FullName, "launch.bat");
        try
        {
            string dispatch = direct
                ? "start \"\" /b \"%" + EnvironmentPrefix + "EXE%\""
                : "\"%" + EnvironmentPrefix + "HELPER%\" " + BatChildArgument;
            File.WriteAllText(script, "@echo off\r\n" + dispatch + "\r\nexit /b %errorlevel%\r\n", Encoding.ASCII);
            if (!HasLocalAttributes(script, directory: false)) return new(false, "无法验证隐藏 BAT 的临时路径。");
            using var stableScript = File.Open(script, FileMode.Open, FileAccess.Read, FileShare.Read);
            var start = BuildHiddenCommand(directory, script);
            start.Environment[EnvironmentPrefix + "EXE"] = exe;
            if (!direct)
            {
                start.Environment[EnvironmentPrefix + "HELPER"] = helper;
                start.Environment[EnvironmentPrefix + "ARGS"] = request.Arguments;
                start.Environment[EnvironmentPrefix + "DIRECTORY"] = directory;
                start.Environment[EnvironmentPrefix + "OWNER"] = request.Session.OwnerSid;
                start.Environment[EnvironmentPrefix + "SESSION"] = request.Session.SessionId.ToString(CultureInfo.InvariantCulture);
                start.Environment[EnvironmentPrefix + "LOGON"] = request.Session.LogonTime.ToString(CultureInfo.InvariantCulture);
            }
            if (!authorize()) return new(false, NoDesktop);
            using var command = Process.Start(start);
            if (command == null || !command.WaitForExit(52_000)) return new(false, UnknownLaunch);
            return DescribeBatResult(command.ExitCode, direct);
        }
        finally
        {
            try { File.Delete(script); temp.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static Reply DescribeBatResult(int exitCode, bool direct) => exitCode switch
    {
        0 when direct => new(true, "已通过隐藏 BAT 提交程序启动请求。"),
        _ when direct => new(false, $"隐藏 BAT 未能提交程序启动请求（退出码 {exitCode}）。"),
        0 => new(true, "已通过隐藏 BAT 启动程序。"),
        BgiForegroundUnconfirmed => new(false, BgiForegroundFailure, false),
        12 => new(false, UserCancelled),
        >= (int)ConsentCheck.NoLinkedAdministrator and <= (int)ConsentCheck.UnverifiedSession =>
            new(false, DescribeConsent((ConsentCheck)exitCode)),
        _ => new(false, UnknownLaunch),
    };

    private static ProcessStartInfo BuildHiddenCommand(string directory, string script)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            Arguments = "/d /v:off /s /c \"\"%" + EnvironmentPrefix + "TARGET%\"\""
        };
        start.Environment[EnvironmentPrefix + "TARGET"] = script;
        return start;
    }

    internal static int RunBatChild(string[] args)
    {
        if (args is not [BatChildArgument]) return 2;
        string Read(string key) => Environment.GetEnvironmentVariable(EnvironmentPrefix + key) ?? "";
        if (!int.TryParse(Read("SESSION"), NumberStyles.None, CultureInfo.InvariantCulture, out int session) ||
            !long.TryParse(Read("LOGON"), NumberStyles.None, CultureInfo.InvariantCulture, out long logon)) return 5;
        var binding = new SessionExplorer.Binding(session, Read("OWNER"), logon);
        var request = new Request(binding, Read("EXE"), Read("ARGS"), Read("DIRECTORY"), HiddenBat: true);
        if (!MatchesCurrentUser(binding)) return (int)ConsentCheck.UnverifiedSession;
        if (!TryPrepare(request, out string exe, out string directory)) return 5;
        try
        {
            foreach (string key in new[] { "TARGET", "HELPER", "EXE", "ARGS", "DIRECTORY", "OWNER", "SESSION", "LOGON" })
                Environment.SetEnvironmentVariable(EnvironmentPrefix + key, null);
            var start = new ProcessStartInfo(exe) { WorkingDirectory = directory, Arguments = request.Arguments,
                UseShellExecute = false, CreateNoWindow = true };
            using var image = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            bool isBgi = Path.GetFileName(exe).Equals("BetterGI.exe", StringComparison.OrdinalIgnoreCase);
            bool focusFailed = false;
            int code = InvokeBatProgram(() => MatchesCurrentUser(binding), InspectSameUserConsent, useConsent =>
            {
                if (useConsent)
                {
                    start.UseShellExecute = true;
                    start.Verb = "runas";
                }
                LaunchForeground.DesktopSnapshot? desktop = null;
                if (isBgi)
                {
                    desktop = LaunchForeground.CaptureDesktop(binding.SessionId, binding.OwnerSid, out string diagnostic);
                    if (desktop == null)
                    {
                        ApplicationLog.Write("BGI", diagnostic, binding.SessionId.ToString(CultureInfo.InvariantCulture));
                        focusFailed = true;
                        return false;
                    }
                }
                using var process = Process.Start(start);
                if (process == null) return false;
                if (desktop == null) return true;
                var foreground = LaunchForeground.ActivateNewProcess(process, desktop, default, () => MatchesCurrentUser(binding));
                ApplicationLog.Write("BGI", $"隐藏 BAT 启动 PID {process.Id} · 前台确认 {foreground.Confirmed} · {foreground.Diagnostic}",
                    binding.SessionId.ToString(CultureInfo.InvariantCulture));
                focusFailed = !foreground.Confirmed;
                return foreground.Confirmed;
            });
            return focusFailed ? BgiForegroundUnconfirmed : code;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return 12; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Win32Exception)
        { return 5; }
    }

    internal static int InvokeBatProgram(Func<bool> sameSession, Func<ConsentCheck> checkConsent, Func<bool, bool> start)
    {
        try
        {
            if (!sameSession()) return (int)ConsentCheck.UnverifiedSession;
            try { return start(false) ? 0 : 5; }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 740)
            {
                // The first attempt created no process. Only Windows can obtain consent for the same user.
                if (!sameSession()) return (int)ConsentCheck.UnverifiedSession;
                var consent = checkConsent();
                if (consent != ConsentCheck.Allowed) return (int)consent;
                if (!sameSession()) return (int)ConsentCheck.UnverifiedSession;
                return start(true) ? 0 : 5;
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return 12; }
    }

    private static bool MatchesCurrentUser(SessionExplorer.Binding binding)
    {
        if (SessionExplorer.InspectLoggedOn(binding.SessionId) != binding) return false;
        using var process = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem || identity.User?.Value != binding.OwnerSid || process.SessionId != binding.SessionId) return false;
        if (SessionExplorer.IsOrdinary(identity)) return true;
        IntPtr desktop = GetShellWindow();
        return HasExistingAdministratorAuthority(identity) && desktop != IntPtr.Zero &&
            GetWindowThreadProcessId(desktop, out uint pid) != 0 && MatchesExplorer(pid, binding, desktopAdmin: true);
    }

    private static bool MatchesExplorer(uint pid, SessionExplorer.Binding binding, bool desktopAdmin)
    {
        try
        {
            using var process = OpenProcess(0x1000, false, pid);
            using var current = WindowsIdentity.GetCurrent();
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var image = new StringBuilder(1024);
            int length = image.Capacity;
            if (process.IsInvalid || windows.Length == 0 || !QueryFullProcessImageNameW(process, 0, image, ref length) ||
                !string.Equals(image.ToString(), Path.Combine(windows, "explorer.exe"), StringComparison.OrdinalIgnoreCase) ||
                !OpenProcessToken(process, 8, out var token)) return false;
            using (token)
            using (var shell = new WindowsIdentity(token.DangerousGetHandle()))
                return !shell.IsSystem && shell.User?.Value == binding.OwnerSid &&
                    GetTokenInformation(token, 12, out int sessionId, sizeof(int), out _) && sessionId == binding.SessionId &&
                    ReadAuthenticationId(token) is { } logon && logon == ReadAuthenticationId(current.AccessToken) &&
                    (desktopAdmin ? HasExistingAdministratorAuthority(shell) : SessionExplorer.IsOrdinary(shell));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException or Win32Exception)
        {
            return false;
        }
    }

    private static bool HasExistingAdministratorAuthority(WindowsIdentity identity)
    {
        if (!GetTokenInformation(identity.AccessToken, 18, out int type, sizeof(int), out _) || type != 1 ||
            !GetTokenInformation(identity.AccessToken, 20, out int elevated, sizeof(int), out _) || elevated != 1 ||
            IsTokenRestricted(identity.AccessToken) || SessionExplorer.HasEnabledAdministratorGroup(identity) != true)
            return false;
        using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
        return policy?.GetValue("EnableLUA") is 0;
    }

    private static ConsentCheck InspectSameUserConsent()
    {
        int type;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!GetTokenInformation(identity.AccessToken, 18, out type, sizeof(int), out _))
                return ConsentCheck.UnverifiedToken;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or Win32Exception)
        {
            return ConsentCheck.UnverifiedToken;
        }
        if (type != 3) return AssessConsent(type, null, null);
        try
        {
            using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
            return AssessConsent(type, policy?.GetValue("EnableLUA"), policy?.GetValue("ConsentPromptBehaviorAdmin"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return ConsentCheck.UnverifiedPolicy;
        }
    }

    internal static ConsentCheck AssessConsent(int tokenType, object? enableLua, object? adminPrompt) =>
        tokenType switch
        {
            1 => ConsentCheck.NoLinkedAdministrator,
            3 when enableLua is 0 => ConsentCheck.UacDisabled,
            3 when enableLua is 1 => adminPrompt switch
            {
                2 or 4 or 5 => ConsentCheck.Allowed,
                1 or 3 => ConsentCheck.CredentialsRequired,
                0 => ConsentCheck.SilentElevation,
                _ => ConsentCheck.UnverifiedPolicy,
            },
            3 => ConsentCheck.UnverifiedPolicy,
            _ => ConsentCheck.UnverifiedToken,
        };

    private static string DescribeConsent(ConsentCheck result) => result switch
    {
        ConsentCheck.NoLinkedAdministrator => "当前登录没有可用于同账号授权的管理员令牌。若刚加入 Administrators 组，请完整注销目标 Windows 会话后重新登录。",
        ConsentCheck.UnverifiedToken => "无法核实目标 Windows 账户的管理员授权令牌。请确认操作的是目标账号及本次登录。",
        ConsentCheck.CredentialsRequired => "目标 Windows 的 UAC 策略要求输入管理员凭据。请在目标桌面手动启动该程序。",
        ConsentCheck.SilentElevation => "目标 Windows 的 UAC 策略不会显示管理员确认。请在目标桌面手动启动该程序。",
        ConsentCheck.UacDisabled => "目标 Windows 未启用管理员批准模式，无法请求同账号确认。",
        ConsentCheck.UnverifiedPolicy => "无法读取或确认目标 Windows 的 UAC 策略。请在目标桌面核对授权提示。",
        ConsentCheck.UnverifiedSession => "无法核实目标 Windows 账户与本次登录会话。若已注销或切换账号，请重新连接。",
        _ => "无法确认目标 Windows 管理员授权。",
    };

    private static long? ReadAuthenticationId(SafeAccessTokenHandle token) =>
        GetTokenStatistics(token, 10, out var stats, Marshal.SizeOf<TokenStatistics>(), out _) && stats.AuthenticationId != 0
            ? stats.AuthenticationId : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenStatistics
    {
        public long TokenId, AuthenticationId, ExpirationTime;
        public int TokenType, ImpersonationLevel;
        public uint DynamicCharged, DynamicAvailable, GroupCount, PrivilegeCount;
        public long ModifiedId;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int length, out int required);

    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetTokenStatistics(SafeAccessTokenHandle token, int kind, out TokenStatistics value, int length, out int required);

    [DllImport("advapi32.dll")]
    private static extern bool IsTokenRestricted(SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int length);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
}
