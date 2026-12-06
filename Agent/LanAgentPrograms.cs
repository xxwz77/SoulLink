using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;

namespace SoulLink.Agent;

internal sealed class LanAgentPrograms(LanAgentConfiguration config)
{
    private static readonly HashSet<string> BlockedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "cmd.exe", "powershell.exe", "powershell_ise.exe", "pwsh.exe", "wscript.exe", "cscript.exe",
        "mshta.exe", "rundll32.exe", "regsvr32.exe", "msiexec.exe", "installutil.exe", "msbuild.exe", "dotnet.exe",
        "ssh.exe", "sshd.exe", "wsl.exe", "bash.exe", "sh.exe", "zsh.exe", "fish.exe", "busybox.exe",
        "py.exe", "python.exe", "pythonw.exe", "python3.exe", "node.exe", "deno.exe", "bun.exe", "java.exe",
        "javaw.exe", "ruby.exe", "perl.exe", "php.exe", "lua.exe", "autohotkey.exe", "autoit3.exe",
        "schtasks.exe", "runas.exe", "psexec.exe", "psexec64.exe", "wmic.exe", "sc.exe",
        "SoulLink.Agent.exe", "SoulLink.Broker.exe", "SoulLink.exe", "SoulLink-Stable.exe"
    };

    internal async Task<LanAgentResult> ExecuteAsync(LanAgentCommand command, CancellationToken ct)
    {
        LanAgentResult Result(bool ok, string message) => new(command.Id, ok, message);
        if (command.Action is not ("open" or "close" or "restart"))
            return Result(false, "局域网代理仅支持打开、关闭和重启程序。");
        if (command.Exe == null || !config.Programs.TryGetValue(command.Exe, out string path))
            return Result(false, "快捷动作的完整程序路径未加入 B 端的 allowedPrograms 白名单。");
        string arguments = "";
        if (!string.IsNullOrWhiteSpace(command.Arguments))
        {
            if (!config.ProgramArguments.TryGetValue(path, out string[] allowed)
                || Array.Find(allowed, line => line.Equals(command.Arguments, StringComparison.Ordinal)) is not string exact)
                return Result(false, "快捷动作的完整启动参数未加入 B 端的 allowedProgramArguments 白名单。");
            arguments = exact;
        }

        string name = Path.GetFileName(path);
        var processes = new List<SafeProcessHandle>();
        try
        {
            LanAgentConfiguration.VerifyLocalPath(path);
            using var executable = File.OpenRead(path);
            if (!AllowsExecutable(path))
                return Result(false, "局域网代理不执行命令解释器、系统命令工具或 SoulLink 组件。");

            bool isBgi = name.Equals("BetterGI.exe", StringComparison.OrdinalIgnoreCase);
            bool namedTask = BgiTaskArguments.StartsTask(arguments);
            if (command.Action != "close" && BgiTaskArguments.HasTaskSwitch(arguments) && (!isBgi || !namedTask))
                return Result(false, "请使用白名单中的 BetterGI.exe 和有效的一条龙或配置组参数。");
            bool close = command.Action != "open" || isBgi && namedTask;
            if (close || isBgi)
            {
                if (!TryFindProcesses(path, close, processes))
                    return Result(false, "无法核对当前会话中同名进程的程序路径或 Windows 用户。");
                if (!close && processes.Count > 0)
                {
                    if (arguments.Length > 0)
                        return Result(false, "BetterGI 已运行。本次打开未应用新参数，请显式重启后应用。");
                    if (processes.Count != 1) return Result(false, "当前会话存在多个 BetterGI 实例，无法确认目标窗口。");
                    int pid = GetProcessId(processes[0]);
                    var existingDesktop = LaunchForeground.CaptureDesktop(config.SessionId, config.Owner.Value, out string diagnostic);
                    if (existingDesktop == null) return Result(false, diagnostic);
                    var existingFocus = LaunchForeground.ActivateExistingBgi(pid, path, existingDesktop, ct, () => !ct.IsCancellationRequested);
                    return existingFocus.Confirmed ? Result(true, "已有 BetterGI 窗口已取得前台，已保留当前任务。")
                        : Result(false, "未确认已有 BetterGI 窗口取得前台。" + existingFocus.Diagnostic);
                }
                if (close && isBgi && command.Action != "close" && processes.Count > 0 &&
                    LaunchForeground.CaptureDesktop(config.SessionId, config.Owner.Value, out string desktopError) == null)
                    return Result(false, desktopError);
                await EndProcessesAsync(processes, ct).ConfigureAwait(false);
            }

            if (command.Action == "close")
                return Result(true, processes.Count == 0 ? name + " 在当前会话未运行。" : "已关闭 " + name + "。");

            ct.ThrowIfCancellationRequested();
            LaunchForeground.DesktopSnapshot? desktop = null;
            if (isBgi)
            {
                desktop = LaunchForeground.CaptureDesktop(config.SessionId, config.Owner.Value, out string diagnostic);
                if (desktop == null) return Result(false, diagnostic);
            }
            using var started = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(path),
                UseShellExecute = false
            });
            if (started == null) return Result(false, "启动程序失败。");
            string launched = (command.Action == "restart" ? "已重启 " : "已打开 ") + name + "（PID " + started.Id + "）。";
            if (desktop == null) return Result(true, launched);
            var foreground = LaunchForeground.ActivateNewProcess(started, desktop, ct, () => !ct.IsCancellationRequested);
            return foreground.Confirmed ? Result(true, launched + "已确认窗口在前台。")
                : Result(false, $"BetterGI 已创建（PID {started.Id}），未确认窗口取得前台。{foreground.Diagnostic}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidDataException
            or InvalidOperationException or TimeoutException)
        {
            return Result(false, ex.Message);
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    internal static bool AllowsExecutable(string path)
    {
        var version = FileVersionInfo.GetVersionInfo(path);
        return !IsBlocked(Path.GetFileName(path)) && !IsBlocked(version.OriginalFilename) && !IsBlocked(version.InternalName)
            && !path.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBlocked(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string stem = Path.GetFileNameWithoutExtension(name);
        return BlockedNames.Contains(name) || BlockedNames.Contains(stem + ".exe")
            || stem.StartsWith("python", StringComparison.OrdinalIgnoreCase)
            || stem.StartsWith("autohotkey", StringComparison.OrdinalIgnoreCase)
            || stem.StartsWith("autoit", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryFindProcesses(string path, bool terminate, List<SafeProcessHandle> matches)
    {
        var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
        try
        {
            foreach (var candidate in candidates)
            {
                int pid = candidate.Id;
                if (pid <= 4 || pid == Environment.ProcessId || !ProcessIdToSessionId(pid, out int session)
                    || session != config.SessionId) continue;

                var process = OpenProcess(QueryLimitedInformation | Synchronize | (terminate ? Terminate : 0), false, pid);
                if (process.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    process.Dispose();
                    if (error == ErrorInvalidParameter) continue;
                    return false;
                }

                var image = new StringBuilder(32768);
                int size = image.Capacity;
                if (!QueryFullProcessImageName(process, 0, image, ref size))
                {
                    bool exited = HasExited(process);
                    process.Dispose();
                    if (exited) continue;
                    return false;
                }
                if (!path.Equals(image.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    process.Dispose();
                    continue;
                }
                if (!OwnsProcess(process))
                {
                    process.Dispose();
                    return false;
                }
                matches.Add(process);
            }
            return true;
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    private bool OwnsProcess(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token)) return false;
        using (token)
        {
            if (!GetTokenInformation(token, TokenSessionId, out int session, sizeof(int), out _) || session != config.SessionId)
                return false;
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            return config.Owner.Equals(identity.User);
        }
    }

    private static async Task EndProcessesAsync(List<SafeProcessHandle> matches, CancellationToken ct)
    {
        foreach (var process in matches)
        {
            ct.ThrowIfCancellationRequested();
            if (!HasExited(process) && !TerminateProcess(process, 1) && !HasExited(process))
                throw new Win32Exception("结束已核对的进程失败。");
        }

        var timeout = Stopwatch.StartNew();
        foreach (var process in matches)
        {
            while (!HasExited(process))
            {
                if (timeout.Elapsed >= TimeSpan.FromSeconds(5)) throw new TimeoutException("未能确认原程序进程已退出。");
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool HasExited(SafeProcessHandle process) => WaitForSingleObject(process, 0) == 0;

    private const uint Terminate = 0x0001;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint TokenQuery = 0x0008;
    private const int TokenSessionId = 12;
    private const int ErrorInvalidParameter = 87;
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(int processId, out int sessionId);
    [DllImport("kernel32.dll")]
    private static extern int GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int bytes, out int returned);
}
