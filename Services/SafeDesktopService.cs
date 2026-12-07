using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;
using SoulLink.Models;

namespace SoulLink.Services;

/// <summary>
/// 每子账号「安全桌面」（无桌面纯黑极简壳，纯 CPU 不调用显卡）服务。
///
/// 机制：
///   写入目标子账号的每用户组策略键：
///     HKU\&lt;SID&gt;\Software\Microsoft\Windows\CurrentVersion\Policies\System\Shell = "&lt;BrokerInstall.Root&gt;\SoulLink.SafeShell.exe"
///   userinit.exe 登录时会原生优先读取该键，完全跳过 explorer.exe / 任务栏 / StartMenu / SearchHost / WebView2，
///   且无需修改任何 HKLM 全局键（如 IniFileMapping），不影响主控账号及其他未开启的子账号。
/// </summary>
internal static class SafeDesktopService
{
    internal const string ShellExeName = "SoulLink.SafeShell.exe";
    private const string PolicySubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string ShellValueName = "Shell";
    private const string OwnershipSubKeyPath = @"Software\SoulLink\SafeDesktop";
    private const string OwnershipValueName = "Owned";
    private const string OwnershipPathValueName = "ShellPath";

    internal static string DeployedExePath => Path.Combine(BrokerInstall.Root, ShellExeName);

    internal sealed record Result(bool Ok, bool Enabled, bool RequiresRelogon, string Message);

    internal static bool CanConfigureAccount(Account? account, out string reason)
    {
        if (account == null)
        {
            reason = "未选择账号。";
            return false;
        }
        if (!RdpSessionOperation.UsesLocalSession(account.RdpHost, AccountScope.IsLanAgentPaired(account)))
        {
            reason = "安全桌面仅支持本机子账号，不支持局域网远端账号。";
            return false;
        }
        return CanConfigureUser(account.UserName, out reason);
    }

    internal static bool CanConfigureUser(string? userName, out string reason)
    {
        reason = "";
        string bare = SessionService.BareName(userName ?? "");
        if (string.IsNullOrWhiteSpace(bare))
        {
            reason = "请先填写有效的本机 Windows 子账号名称。";
            return false;
        }
        if (string.Equals(bare, Environment.UserName, StringComparison.OrdinalIgnoreCase))
        {
            reason = "为防止锁死本机桌面，禁止对当前主控账号启用安全桌面。";
            return false;
        }

        if (!TryResolveSid(userName!, out var sid, out string sidError))
        {
            reason = sidError;
            return false;
        }

        try
        {
            var currentSid = WindowsIdentity.GetCurrent().User;
            if (currentSid != null && currentSid.Equals(sid))
            {
                reason = "为防止锁死本机桌面，禁止对当前主控账号启用安全桌面。";
                return false;
            }
        }
        catch
        {
            reason = "无法校验当前主控账号身份，已拒绝修改安全桌面策略。";
            return false;
        }

        if (sid.Value.EndsWith("-500", StringComparison.OrdinalIgnoreCase))
        {
            reason = "为防止锁死系统管理账号，禁止对内置 Administrator 启用安全桌面。";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 查询目标子账号当前注册表中是否启用了 SoulLink 安全桌面。
    /// 在线账号直接读取 HKU\&lt;SID&gt;；离线账号返回 null（不主动挂载 NTUSER.DAT，避免切账号时卡顿）。
    /// </summary>
    internal static bool? TryQueryLoadedState(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName) || !TryResolveSid(userName, out var sid, out _))
            return null;

        try
        {
            using var userRoot = Registry.Users.OpenSubKey(sid.Value, writable: false);
            if (userRoot == null) return null;
            using var policyKey = userRoot.OpenSubKey(PolicySubKeyPath, writable: false);
            if (policyKey?.GetValue(ShellValueName) is not string value || string.IsNullOrWhiteSpace(value))
                return false;
            return IsSoulLinkShellValue(value);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 为指定本机子账号启用或关闭安全桌面。
    /// 自动兼容在线账号（直接写 HKU\&lt;SID&gt;）与离线账号（reg load NTUSER.DAT）。
    /// </summary>
    internal static Result ApplyForUser(string userName, bool enable)
    {
        if (!CanConfigureUser(userName, out string guardReason))
            return new Result(false, !enable, false, guardReason);

        if (!SystemLauncher.IsElevated)
            return new Result(false, !enable, false, "修改子账号安全桌面策略需要管理员权限，请以管理员身份运行 SoulLink。");

        string deployedExe = DeployedExePath;
        if (enable && !EnsureShellDeployed(out deployedExe, out string deployError))
            return new Result(false, false, false, deployError);

        if (!TryResolveSid(userName, out var sid, out string sidError))
            return new Result(false, !enable, false, sidError);

        string bare = SessionService.BareName(userName);
        bool loggedOn = SessionSlimmer.IsUserLoggedOn(bare);
        string shellCommand = FormatShellCommand(deployedExe);

        try
        {
            using var loadedRoot = Registry.Users.OpenSubKey(sid.Value, writable: true);
            if (loadedRoot != null)
            {
                var applied = ApplyToHive(loadedRoot, enable, shellCommand);
                ApplicationLog.Write("safe-desktop",
                    $"user={bare} mode=online enable={enable} ok={applied.Ok} msg={applied.Message}");
                return applied with
                {
                    RequiresRelogon = applied.Ok && loggedOn,
                    Message = BuildUserMessage(applied.Ok, enable, loggedOn, applied.Message)
                };
            }

            // 离线子账号：从 ProfileList 找 NTUSER.DAT 挂载后修改。
            using var profile = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid.Value);
            if (profile?.GetValue("ProfileImagePath") is not string profileDir || string.IsNullOrWhiteSpace(profileDir))
            {
                return new Result(false, !enable, false,
                    "未找到该子账号的本机配置文件目录，请先用该子账号正常登录一次后再开启安全桌面。");
            }

            string hiveFile = Path.Combine(Environment.ExpandEnvironmentVariables(profileDir), "NTUSER.DAT");
            if (!File.Exists(hiveFile))
            {
                return new Result(false, !enable, false,
                    "该子账号尚未生成 NTUSER.DAT，请先用该子账号正常登录一次后再开启安全桌面。");
            }

            string mountName = "SoulLink_SafeDesktop_" + Guid.NewGuid().ToString("N");
            string mountKey = @"HKU\" + mountName;
            var load = RunReg(new[] { "load", mountKey, hiveFile });
            if (load.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(load.Output) ? $"exit={load.ExitCode}" : load.Output;
                ApplicationLog.Write("safe-desktop", $"user={bare} mode=offline load_failed detail={detail}");
                return new Result(false, !enable, false, "挂载子账号配置失败：" + detail);
            }

            Result offlineResult;
            try
            {
                using var offlineRoot = Registry.Users.OpenSubKey(mountName, writable: true)
                    ?? throw new IOException("无法以写入方式打开已挂载的用户配置。");
                offlineResult = ApplyToHive(offlineRoot, enable, shellCommand);
                offlineRoot.Flush();
            }
            finally
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                TryUnload(mountKey);
            }

            ApplicationLog.Write("safe-desktop",
                $"user={bare} mode=offline enable={enable} ok={offlineResult.Ok} msg={offlineResult.Message}");
            return offlineResult with
            {
                RequiresRelogon = offlineResult.Ok && loggedOn,
                Message = BuildUserMessage(offlineResult.Ok, enable, loggedOn, offlineResult.Message)
            };
        }
        catch (Exception ex)
        {
            ApplicationLog.Write("safe-desktop", $"user={bare} enable={enable} exception={ex.Message}");
            return new Result(false, !enable, false, "写入安全桌面策略失败：" + ex.Message);
        }
    }

    private static Result ApplyToHive(RegistryKey userRoot, bool enable, string shellCommand)
    {
        if (enable)
        {
            using var policyKey = userRoot.CreateSubKey(PolicySubKeyPath, writable: true)
                ?? throw new IOException("无法创建 Policies\\System 注册表键。");
            policyKey.SetValue(ShellValueName, shellCommand, RegistryValueKind.String);

            using var ownKey = userRoot.CreateSubKey(OwnershipSubKeyPath, writable: true);
            ownKey?.SetValue(OwnershipValueName, 1, RegistryValueKind.DWord);
            ownKey?.SetValue(OwnershipPathValueName, shellCommand, RegistryValueKind.String);
            return new Result(true, true, false, "已启用安全桌面。");
        }

        using var existingPolicy = userRoot.OpenSubKey(PolicySubKeyPath, writable: true);
        string? currentShell = existingPolicy?.GetValue(ShellValueName) as string;
        bool owned = IsOwnedBySoulLink(userRoot, currentShell);
        if (!string.IsNullOrWhiteSpace(currentShell) && !owned)
        {
            return new Result(false, false, false,
                "检测到该子账号的自定义 Shell 不是由 SoulLink 写入，已保留原值未覆盖。");
        }

        if (existingPolicy != null && currentShell != null)
        {
            existingPolicy.DeleteValue(ShellValueName, throwOnMissingValue: false);
        }

        using var existingOwn = userRoot.OpenSubKey(OwnershipSubKeyPath, writable: true);
        if (existingOwn != null)
        {
            existingOwn.DeleteValue(OwnershipValueName, throwOnMissingValue: false);
            existingOwn.DeleteValue(OwnershipPathValueName, throwOnMissingValue: false);
        }

        return new Result(true, false, false, "已关闭安全桌面，恢复标准 Windows 桌面。");
    }

    private static bool IsOwnedBySoulLink(RegistryKey userRoot, string? currentShell)
    {
        if (IsSoulLinkShellValue(currentShell)) return true;
        try
        {
            using var ownKey = userRoot.OpenSubKey(OwnershipSubKeyPath, writable: false);
            if (ownKey?.GetValue(OwnershipValueName) is int flag && flag != 0)
            {
                string? recorded = ownKey.GetValue(OwnershipPathValueName) as string;
                if (string.IsNullOrWhiteSpace(recorded) || string.IsNullOrWhiteSpace(currentShell))
                    return true;
                return string.Equals(recorded.Trim(), currentShell.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return false;
    }

    private static bool IsSoulLinkShellValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim().Trim('"');
        return trimmed.EndsWith(ShellExeName, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildUserMessage(bool ok, bool enable, bool loggedOn, string baseMessage)
    {
        if (!ok) return baseMessage;
        if (enable)
        {
            return loggedOn
                ? "已启用安全桌面（纯黑极简壳，纯 CPU 不调用显卡）。请注销该子账号并重新登录后生效。"
                : "已启用安全桌面（纯黑极简壳，纯 CPU 不调用显卡），下次登录该子账号生效。";
        }
        return loggedOn
            ? "已关闭安全桌面。请注销该子账号并重新登录后恢复标准桌面。"
            : "已关闭安全桌面，下次登录将使用标准桌面。";
    }

    private static string FormatShellCommand(string exePath)
        => exePath.Contains(' ') ? $"\"{exePath}\"" : exePath;

    /// <summary>
    /// 确保 SoulLink.SafeShell.exe 已部署到 BrokerInstall.Root（Program Files 受 ACL 保护目录，所有子账号可读可执行）。
    /// 如果目标文件已存在且正被其他安全桌面会话占用，则保留现有可用副本，绝不强杀运行中的安全桌面壳。
    /// </summary>
    internal static bool EnsureShellDeployed(out string deployedPath, out string error)
    {
        deployedPath = DeployedExePath;
        error = "";

        string? source = FindBundledShellExe();
        if (source == null)
        {
            if (File.Exists(deployedPath))
                return true;
            error = $"缺少组件 {ShellExeName}（请确认安装目录或 tools\\ 下存在该文件）。";
            return false;
        }

        try
        {
            Directory.CreateDirectory(BrokerInstall.Root);
            if (!File.Exists(deployedPath) || !FilesIdentical(source, deployedPath))
            {
                try
                {
                    File.Copy(source, deployedPath, overwrite: true);
                }
                catch (IOException) when (File.Exists(deployedPath))
                {
                    // 已有其他子账号的安全桌面正在运行并占用该文件：保留现有有效副本，不中断在线会话。
                    ApplicationLog.Write("safe-desktop", "deploy_skipped_in_use path=" + deployedPath);
                }
            }

            if (!File.Exists(deployedPath))
            {
                error = "部署安全桌面极简壳失败，目标文件不存在。";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "部署安全桌面极简壳失败：" + ex.Message;
            return false;
        }
    }

    private static string? FindBundledShellExe()
    {
        string? processDir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "tools", ShellExeName),
            Path.Combine(AppContext.BaseDirectory, ShellExeName),
            string.IsNullOrEmpty(processDir) ? "" : Path.Combine(processDir, "tools", ShellExeName),
            string.IsNullOrEmpty(processDir) ? "" : Path.Combine(processDir, ShellExeName),
        };
        foreach (string candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static bool FilesIdentical(string pathA, string pathB)
    {
        try
        {
            var infoA = new FileInfo(pathA);
            var infoB = new FileInfo(pathB);
            if (infoA.Length != infoB.Length) return false;
            using var fsA = File.OpenRead(pathA);
            using var fsB = File.OpenRead(pathB);
            byte[] hashA = SHA256.HashData(fsA);
            byte[] hashB = SHA256.HashData(fsB);
            return CryptographicOperations.FixedTimeEquals(hashA, hashB);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryResolveSid(string userName, out SecurityIdentifier sid, out string error)
    {
        sid = null!;
        error = "";
        try
        {
            string bare = SessionService.BareName(userName);
            var account = userName.Contains('\\') ? new NTAccount(userName) : new NTAccount(Environment.MachineName, bare);
            sid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
            return true;
        }
        catch (Exception ex)
        {
            error = $"无法解析本机 Windows 账号「{userName}」的 SID：{ex.Message}";
            return false;
        }
    }

    private static void TryUnload(string mountKey)
    {
        try { RunReg(new[] { "unload", mountKey }); } catch { }
    }

    private sealed class RegOut { public int ExitCode; public string Output = ""; }

    private static RegOut RunReg(string[] args)
    {
        var psi = new ProcessStartInfo("reg.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi);
        string o = p?.StandardOutput.ReadToEnd() ?? "";
        string e = p?.StandardError.ReadToEnd() ?? "";
        p?.WaitForExit(8000);
        return new RegOut
        {
            ExitCode = p?.ExitCode ?? -1,
            Output = (o + " " + e).Trim()
        };
    }
}
