using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Relay;

namespace SoulLink.Services
{
    /// <summary>核实快捷动作的目标会话并执行对应任务。</summary>
    public static class ActionService
    {
        private static readonly SemaphoreSlim QuickActionGate = new(1, 1);

        public sealed class Target
        {
            public Account Account { get; set; } = new Account();
            public SessionInfo Session { get; set; } = new SessionInfo();
            internal string ExpectedOwnerSid { get; init; } = "";
            internal bool IsPrimaryQuickAction { get; init; }
            internal Func<bool>? Authorize { get; set; }
            // 密码字段已移除：投送/启动走 SYSTEM 计划任务 + WTSQueryUserToken，
            // 目标会话不需要任何凭据。
        }

        /// <summary>解析账号对应的会话；失败的友好提示。</summary>
        public static Target? Resolve(Account account, IEnumerable<SessionInfo> sessions, AppConfig cfg, out string error)
            => Resolve(account, sessions, cfg, allowCurrentSessionFallback: true, out error);

        private static Target? Resolve(Account account, IEnumerable<SessionInfo> sessions, AppConfig cfg,
            bool allowCurrentSessionFallback, out string error)
        {
            error = "";
            if (!string.IsNullOrEmpty(account.LanAgentBinding))
            {
                error = "该账号属于局域网代理，请使用已配对设备的快捷动作。";
                return null;
            }
            var list = sessions.ToList();

            string user = SessionService.BareName(account.UserName);
            SessionInfo? s = account.SessionId > 0 && user.Length > 0
                ? list.FirstOrDefault(x => x.Id == account.SessionId && string.Equals(
                    SessionService.BareName(x.UserName), user, StringComparison.OrdinalIgnoreCase))
                : null;

            // 会话 ID 可在注销后被其他用户复用；旧配置的固定会话必须核对用户名。
            s ??= SessionService.Find(list, account.UserName);

            if (s == null && allowCurrentSessionFallback && cfg.Settings.AllowCurrentSessionFallback && !cfg.Settings.OnlyAutomationAccounts
                && string.Equals(SessionService.BareName(account.UserName), SessionService.CurrentUser,
                    StringComparison.OrdinalIgnoreCase))
            {
                int sid = SessionService.CurrentSessionId;
                s = list.FirstOrDefault(x => x.Id == sid) ?? new SessionInfo
                {
                    UserName = account.UserName, Id = sid, State = "Active"
                };
            }

            if (s == null)
            {
                error = "找不到用户 " + account.UserName + " 的登录会话，请确认该用户已登录。";
                return null;
            }

            return new Target { Account = account, Session = s };
        }

        /// <summary>检查投送通道是否就绪（需要管理员权限）。</summary>
        public static Task<bool> EnsureToolAsync(AppConfig cfg, CancellationToken ct = default)
        {
            SystemLauncher.EnablePrivileges();
            return Task.FromResult(SystemLauncher.IsElevated);
        }

        // ── 打开 ──────────────────────────────────────────────────────────────

        public static Task<ExecResult> LaunchAsync(Target t, string exePath, string? arguments, CancellationToken ct = default)
            => LaunchAsync(t, exePath, arguments, ct, bringToForeground: false, launchMode: null);

        internal static Task<ExecResult> LaunchFromDesktopAsync(Target t, string exePath, string? arguments,
            CancellationToken ct = default)
            => LaunchAsync(t, exePath, arguments, ct, bringToForeground: true, launchMode: ProgramLaunchMode.Explorer);

        internal static async Task<ExecResult> LaunchFlowProgramAsync(string accountId, int sessionId, string ownerSid, string exe,
            string arguments, string directory, CancellationToken ct, Func<bool> authorized, bool bringToForeground,
            ProgramLaunchMode mode, bool restoreDragonGame = false)
        {
            if (BgiTaskArguments.StartsTask(arguments) && BgiSessionLaunch.TryExecutable(exe, out _))
            {
                if (CoopMainOnlineRuntime.BlockingRide(accountId, "自动化启动任务") is { } busy)
                    return ExecResult.Fail(busy);
                var original = authorized;
                authorized = () => original() && CoopMainOnlineRuntime.BlockingRide(accountId, "自动化启动任务") == null;
            }
            if (mode is (ProgramLaunchMode.Explorer or ProgramLaunchMode.HiddenBat) &&
                BgiSessionLaunch.TryExecutable(exe, out string bgi))
            {
                var desktop = await LaunchDesktopBgiAsync(sessionId, ownerSid, bgi, arguments, directory, mode,
                    BgiTaskArguments.StartsTask(arguments), closeGame: false, waitSeconds: 0, authorized, ct).ConfigureAwait(false);
                if (desktop.Ok) BgiRuntimeStatus.ReportLaunchAccepted(accountId, sessionId);
                return desktop;
            }

            // Quick actions and typed automation use the same role-agent path for local BetterGI child processes.
            var result = await SystemLauncher.LaunchQuickActionAsync(sessionId, ownerSid, false, exe, arguments,
                directory, ct, authorized, bringToForeground, mode == ProgramLaunchMode.ChildProcess ? null : mode,
                restoreDragonGame && mode == ProgramLaunchMode.ChildProcess && BgiTaskArguments.StartsOneDragon(arguments))
                .ConfigureAwait(false);
            if (BgiSessionLaunch.TryExecutable(exe, out _) && MissingBgiForeground(result))
                return ExecResult.Fail("BetterGI 可能已启动，但未确认窗口取得前台。请查看目标会话。");
            return result.Ok ? new ExecResult { Ok = true, Message = result.Message, LaunchedPid = result.Pid }
                : ExecResult.Fail(result.Message);
        }

        private static bool MissingBgiForeground(SystemLauncher.Result result) =>
            result.Ok && result.BgiForegroundConfirmed != true && !result.BgiWindowReady;

        private static async Task<ExecResult> LaunchAsync(Target t, string exePath, string? arguments,
            CancellationToken ct, bool bringToForeground, ProgramLaunchMode? launchMode, string? workingDirectory = null)
        {
            var elapsed = Stopwatch.StartNew();
            ct.ThrowIfCancellationRequested();
            if (!QuickActionPlan.IsAuthorized(t.Authorize)) return ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage);
            if (string.IsNullOrWhiteSpace(exePath))
                return ExecResult.Fail("没有配置要启动的程序路径。");

            string exe = launchMode.HasValue ? ResolveProgramPath(exePath) : exePath.Trim().Trim('"');
            bool batch = SystemLauncher.IsBatchFile(exe);
            if (launchMode != null && !RdpSessionOperation.UsesLocalSession(t.Account.RdpHost,
                AccountScope.IsLanAgentPaired(t.Account)))
                return ExecResult.Fail("此程序启动方式需要本机 Windows 会话。");
            if (batch && (!IsLocalBatchPath(exe) ||
                !RdpSessionOperation.UsesLocalSession(t.Account.RdpHost, AccountScope.IsLanAgentPaired(t.Account))))
                return ExecResult.Fail("批处理快捷动作需要本机 Windows 会话和本机磁盘上的完整脚本路径。");
            if (batch && launchMode != null) launchMode = ProgramLaunchMode.HiddenBat;
            if (!File.Exists(exe))
                return ExecResult.Fail("目标程序不存在：" + exe);

            if (!TryResolveWorkingDirectory(workingDirectory, out string workingDir))
                return ExecResult.Fail(InvalidWorkingDirectory);
            if (workingDir.Length == 0) workingDir = Path.GetDirectoryName(exe) ?? "";
            string ownerSid = t.ExpectedOwnerSid;
            bool isBgi = IsBgiProgram(exe);
            if (ownerSid.Length == 0 && (isBgi || batch || launchMode != null || BrokerProgramProtocol.IsOrdinaryExecutable(exe)))
                ownerSid = ReadSessionOwnerSid(t.Session.Id, t.Account.UserName) ?? "";
            if ((isBgi || batch || launchMode != null) && ownerSid.Length == 0)
                return ExecResult.Fail("无法核实程序启动的目标 Windows 用户。");
            bringToForeground &= !batch;
            var launch = t.IsPrimaryQuickAction || t.Authorize != null
                ? await SystemLauncher.LaunchQuickActionAsync(t.Session.Id, ownerSid, t.IsPrimaryQuickAction,
                    exe, arguments ?? "", workingDir, ct, t.Authorize, bringToForeground, launchMode).ConfigureAwait(false)
                : await SystemLauncher.LaunchAsync(t.Session.Id, exe, arguments ?? "",
                    workingDir: workingDir, ct: ct, expectedOwnerSid: ownerSid,
                    bringToForeground: bringToForeground, launchMode: launchMode).ConfigureAwait(false);

            string route = launch.DispatchRoute;
            if (route.Length == 0 && launchMode == null) route = launch.ViaBroker ? "Broker" : "SYSTEM";
            var result = new ExecResult
            {
                Command = (route.Length == 0 ? "" : route + " → ") + "session " + t.Session.Id + " : " + Path.GetFileName(exe)
                          + (string.IsNullOrWhiteSpace(arguments) ? "" : " " + arguments),
                ExitCode = launch.Ok ? 0 : 1,
                ElapsedMs = elapsed.ElapsedMilliseconds
            };

            if (!launch.Ok)
            {
                result.Ok = false;
                result.Message = launch.Message;
                return result;
            }
            if (isBgi && MissingBgiForeground(launch))
            {
                result.ExitCode = 1;
                result.Message = "BetterGI 可能已启动，但未确认窗口取得前台。请查看目标会话。";
                return result;
            }

            result.Ok = true;
            result.AffectedCount = launch.Pid > 0 ? 1 : 0;
            result.Message = isBgi || launchMode != null || launch.Pid <= 0 ? launch.Message
                : "已在 " + t.Account.UserName + " 的会话 " + t.Session.Id + " 启动 " + Path.GetFileName(exe) + " · PID " + launch.Pid;
            return result;
        }

        internal static bool IsBgiProgram(string? path) => string.Equals(Path.GetFileName(path?.Trim().Trim('"')),
            "BetterGI.exe", StringComparison.OrdinalIgnoreCase);

        internal static bool IsLocalBatchPath(string? path)
        {
            string fullPath = (path ?? "").Trim().Trim('"');
            return RdpFileDropProtocol.IsDrivePath(fullPath) && RdpFileDropProtocol.IsLocalDrive(fullPath[..3]);
        }

        internal const string InvalidWorkingDirectory = "工作目录必须是本机磁盘上已存在的文件夹完整路径。";

        internal static bool TryResolveWorkingDirectory(string? value, out string directory)
        {
            directory = (value ?? "").Trim().Trim('"');
            return directory.Length == 0 || RdpFileDropProtocol.IsDrivePath(directory) &&
                RdpFileDropProtocol.IsLocalDrive(directory[..3]) && Directory.Exists(directory);
        }

        internal static string ResolveProgramPath(string value)
        {
            string path = value.Trim().Trim('"');
            // Resolve common Windows interpreters from the system directory, without searching the host's PATH.
            return path.ToLowerInvariant() switch
            {
                "cmd" or "cmd.exe" => Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "powershell" or "powershell.exe" => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "wscript" or "wscript.exe" => Path.Combine(Environment.SystemDirectory, "wscript.exe"),
                "cscript" or "cscript.exe" => Path.Combine(Environment.SystemDirectory, "cscript.exe"),
                _ => path
            };
        }

        // ── 关闭 ──────────────────────────────────────────────────────────────

        public static async Task<ExecResult> CloseAsync(Target t, string exePath, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (!QuickActionPlan.IsAuthorized(t.Authorize)) return ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage);
            if (string.IsNullOrWhiteSpace(exePath))
                return ExecResult.Fail("没有配置要关闭的程序路径。");
            if (SystemLauncher.IsBatchFile(exePath)) return ExecResult.Fail("批处理脚本仅支持打开。关闭时请选择实际运行的程序。");

            string exe = exePath.Trim().Trim('"');
            var all = ProcessService.List(t.Session.Id, true);
            bool exactBgi = Path.GetFileName(exe).Equals("BetterGI.exe", StringComparison.OrdinalIgnoreCase);
            if (exactBgi && !Path.IsPathFullyQualified(exe))
                return ExecResult.Fail("关闭 BetterGI 时请选择完整的程序路径。");
            var matches = exactBgi
                ? all.Where(process => !string.IsNullOrWhiteSpace(process.ExePath) && string.Equals(
                    ProcessService.Normalize(process.ExePath), ProcessService.Normalize(exe), StringComparison.OrdinalIgnoreCase)).ToList()
                : ProcessService.MatchByExe(all, exe);

            if (matches.Count == 0)
                return ExecResult.Success("会话 " + t.Session.Id + " 中没有运行中的 " + Path.GetFileName(exe) + "，无需关闭。");

            int killed = 0;
            var errors = new List<string>();
            if (exactBgi && t.ExpectedOwnerSid.Length == 0)
            {
                string? ownerSid = ReadSessionOwnerSid(t.Session.Id, t.Account.UserName);
                if (ownerSid == null) return ExecResult.Fail("无法确认 BetterGI 的目标登录账号。");
                t = new Target { Account = t.Account, Session = t.Session, ExpectedOwnerSid = ownerSid,
                    IsPrimaryQuickAction = t.IsPrimaryQuickAction, Authorize = t.Authorize };
            }
            bool verifyOwner = t.ExpectedOwnerSid.Length != 0;
            foreach (var m in matches)
            {
                ct.ThrowIfCancellationRequested();
                if (!QuickActionPlan.IsAuthorized(t.Authorize))
                {
                    errors.Add(QuickActionPlan.AuthorizationChangedMessage);
                    break;
                }
                var r = verifyOwner
                    ? await CloseVerifiedProcessAsync(t, m, ct, exactBgi ? exe : null).ConfigureAwait(false)
                    : await ProcessService.KillAsync(m, ct).ConfigureAwait(false);
                if (r.Ok) killed++;
                else errors.Add(r.Message);
            }

            var res = new ExecResult
            {
                Ok = verifyOwner ? killed == matches.Count : killed > 0,
                AffectedCount = killed,
                Command = "taskkill /f  " + Path.GetFileName(exe) + "  @session " + t.Session.Id
            };
            res.Message = res.Ok
                ? "已在 " + t.Account.UserName + " 的桌面关闭 " + Path.GetFileName(exe) +
                  (matches.Count > killed ? "（" + killed + "/" + matches.Count + "）" : "（" + killed + " 个进程）")
                : (killed > 0 ? $"关闭失败（已关闭 {killed}/{matches.Count} 个进程）：" : "关闭失败：")
                    + (errors.FirstOrDefault() ?? "未知原因");
            return res;
        }

        private static async Task<ExecResult> CloseVerifiedProcessAsync(Target target, RemoteProcess match,
            CancellationToken ct, string? exactBgi)
        {
            try
            {
                using var process = Process.GetProcessById(match.Pid);
                _ = process.SafeHandle;
                var owner = BrokerSecurity.InspectProcess(match.Pid);
                if (owner.SessionId != target.Session.Id || owner.Sid != target.ExpectedOwnerSid || match.StartFileTime <= 0
                    || process.StartTime.ToFileTimeUtc() != match.StartFileTime || match.Pid == Environment.ProcessId)
                    return ExecResult.Fail("无法确认目标进程的归属或目标进程是 SoulLink 本身。");
                ct.ThrowIfCancellationRequested();
                if (!QuickActionPlan.IsAuthorized(target.Authorize)) return ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage);
                if (exactBgi != null)
                {
                    string? actualPath = process.MainModule?.FileName;
                    if (string.IsNullOrEmpty(actualPath) || !string.Equals(ProcessService.Normalize(actualPath),
                            ProcessService.Normalize(exactBgi), StringComparison.OrdinalIgnoreCase))
                        return ExecResult.Fail("无法确认正在运行的 BetterGI 路径。");
                    ct.ThrowIfCancellationRequested();
                    if (!QuickActionPlan.IsAuthorized(target.Authorize)) return ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage);
                    process.Kill(entireProcessTree: false);
                    await process.WaitForExitAsync(ct).ConfigureAwait(false);
                    return ExecResult.Success("已结束 BetterGI.exe (PID " + match.Pid + " · 会话 " + target.Session.Id + ")");
                }
                return await ProcessService.KillAsync(match, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ExecResult.Fail("无法核对目标进程 PID " + match.Pid + "：" + ex.Message);
            }
        }

        // ── 重启 ──────────────────────────────────────────────────────────────

        public static Task<ExecResult> RestartAsync(Target t, string exePath, string? arguments, CancellationToken ct = default)
            => RestartAsync(t, exePath, arguments, ct, bringToForeground: false, launchMode: null);

        private static async Task<ExecResult> RestartAsync(Target t, string exePath, string? arguments,
            CancellationToken ct, bool bringToForeground, ProgramLaunchMode? launchMode, string? workingDirectory = null)
        {
            ct.ThrowIfCancellationRequested();
            if (!QuickActionPlan.IsAuthorized(t.Authorize)) return ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage);
            if (string.IsNullOrWhiteSpace(exePath)) return ExecResult.Fail("没有配置要重启的程序路径。");
            if (SystemLauncher.IsBatchFile(exePath)) return ExecResult.Fail("批处理脚本仅支持打开。重启时请选择实际运行的程序。");
            if (launchMode.HasValue) exePath = ResolveProgramPath(exePath);
            if (IsBgiProgram(exePath))
            {
                if (!t.IsPrimaryQuickAction && t.Session.Id != SessionService.CurrentSessionId)
                {
                    if (!RdpSessionOperation.UsesLocalSession(t.Account.RdpHost, AccountScope.IsLanAgentPaired(t.Account)))
                        return ExecResult.Fail("重启 BetterGI 需要目标角色的本机会话。");
                    string owner = ReadSessionOwnerSid(t.Session.Id, t.Account.UserName) ?? "";
                    if (owner.Length == 0 || t.ExpectedOwnerSid.Length > 0 && t.ExpectedOwnerSid != owner)
                        return ExecResult.Fail("无法核实重启 BetterGI 的目标账号。");
                    if (!TryResolveWorkingDirectory(workingDirectory, out string directory))
                        return ExecResult.Fail(InvalidWorkingDirectory);
                    var result = await SystemLauncher.RestartRoleBgiAsync(t.Session.Id, owner, exePath, arguments ?? "",
                        directory, false, 0, () => QuickActionPlan.IsAuthorized(t.Authorize), ct).ConfigureAwait(false);
                    return result.Ok ? ExecResult.Success(result.Message) : ExecResult.Fail(result.Message);
                }
                var guard = await BgiStartGuard.BeforeStartAsync(t.Session.Id, exePath, ct, authorize: t.Authorize).ConfigureAwait(false);
                if (!guard.Ok) return ExecResult.Fail(guard.Message);
            }
            var close = await CloseAsync(t, exePath, ct).ConfigureAwait(false);
            if (!close.Ok) return close;
            ct.ThrowIfCancellationRequested();
            string targetPath = ProcessService.Normalize(exePath.Trim().Trim('"'));
            if (ProcessService.MatchByExe(ProcessService.List(t.Session.Id, true), exePath).Any(process =>
                string.IsNullOrWhiteSpace(process.ExePath) || string.Equals(ProcessService.Normalize(process.ExePath), targetPath,
                    StringComparison.OrdinalIgnoreCase)))
                return ExecResult.Fail("原进程尚未退出，已取消重启。");
            var open = await LaunchAsync(t, exePath, arguments, ct, bringToForeground, launchMode, workingDirectory).ConfigureAwait(false);
            return new ExecResult
            {
                Ok = open.Ok,
                Message = (open.Ok && open.AffectedCount > 0 ? "重启完成 · " : "重启 · ") + open.Message,
                Command = open.Command,
                ExitCode = open.ExitCode,
                ElapsedMs = close.ElapsedMs + open.ElapsedMs,
                AffectedCount = open.AffectedCount
            };
        }

        /// <summary>供桌面快捷动作入口按保存的目标与任务顺序执行。</summary>
        internal static async Task<ExecResult> ExecuteQuickActionAsync(ActionItem action, AppConfig cfg,
            CancellationToken ct = default, Func<bool>? authorize = null, bool bringToForeground = false)
        {
            if (!await QuickActionGate.WaitAsync(0, ct).ConfigureAwait(false))
                return ExecResult.Fail("已有快捷动作正在执行。");
            try
            {
                if (!QuickActionPlan.IsAuthorized(authorize)) return ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage);
                bool revoked = false;
                bool Recheck()
                {
                    if (!revoked) revoked = !QuickActionPlan.IsAuthorized(authorize);
                    return !revoked;
                }
                Func<bool>? recheck = authorize == null ? null : Recheck;
                // Callers with a delegated authorization callback cannot request local input or focus.
                bringToForeground &= authorize == null;
                if (QuickActionPlan.IsBatch(action))
                    return await ExecuteBatchAsync(action, cfg, ct, recheck, bringToForeground).ConfigureAwait(false);
                return await ExecuteSingleAsync(action, cfg,
                    verifyTarget: action.AccountId == QuickActionPlan.PrimaryId || recheck != null,
                    ct, recheck, bringToForeground, desktopSavedAction: bringToForeground,
                    localQuickAction: recheck == null).ConfigureAwait(false);
            }
            finally { QuickActionGate.Release(); }
        }

        /// <summary>执行现有单账号入口绑定的快捷动作。</summary>
        public static Task<ExecResult> ExecuteAsync(ActionItem action, AppConfig cfg, CancellationToken ct = default)
            => ExecuteBoundActionAsync(action, cfg, ct, bringToForeground: false);

        internal static Task<ExecResult> ExecuteAutomationActionAsync(ActionItem action, AppConfig cfg,
            CancellationToken ct = default, bool bringToForeground = true, Func<bool>? authorize = null,
            bool allowConfiguredPrimary = true)
        {
            string id = action.Id;
            string accountId = action.AccountId;
            string? boundId = accountId == QuickActionPlan.PrimaryId
                ? QuickActionPlan.ConfiguredPrimaryAccount(cfg)?.Id : accountId;
            if (string.IsNullOrWhiteSpace(boundId))
                return Task.FromResult(ExecResult.Fail("无法唯一核实自动化动作的目标账号。"));
            var accounts = cfg.Accounts.Where(account => account?.Id == boundId).Take(2).ToArray();
            if (accounts.Length != 1) return Task.FromResult(ExecResult.Fail("无法唯一核实自动化动作的目标账号。"));
            var boundAccount = accounts[0];
            var accountBinding = (boundAccount.UserName, boundAccount.SessionId, boundAccount.RdpHost, boundAccount.LanAgentBinding);
            var requestedTask = (action.Kind, action.ExePath, action.Arguments, action.WorkingDirectory,
                action.LaunchMode, action.LaunchModeExplicit, action.BgiQueueMode, action.StopBgiFirst, action.CloseGenshin, action.StopWaitSeconds);
            bool StillBound() => !ct.IsCancellationRequested && action.Id == id && action.AccountId == accountId
                && requestedTask == (action.Kind, action.ExePath, action.Arguments, action.WorkingDirectory,
                    action.LaunchMode, action.LaunchModeExplicit, action.BgiQueueMode, action.StopBgiFirst, action.CloseGenshin, action.StopWaitSeconds)
                && cfg.Actions.Count(candidate => candidate?.Id == id) == 1 && cfg.Actions.Contains(action)
                && accountBinding == (boundAccount.UserName, boundAccount.SessionId, boundAccount.RdpHost, boundAccount.LanAgentBinding)
                && cfg.Accounts.Count(account => account?.Id == boundId) == 1 && cfg.Accounts.Contains(boundAccount)
                && (accountId != QuickActionPlan.PrimaryId || ReferenceEquals(QuickActionPlan.ConfiguredPrimaryAccount(cfg), boundAccount))
                && QuickActionPlan.IsAuthorized(authorize);
            return ExecuteBoundActionAsync(action, cfg, ct, bringToForeground, StillBound, allowConfiguredPrimary);
        }

        private static Task<ExecResult> ExecuteBoundActionAsync(ActionItem action, AppConfig cfg, CancellationToken ct,
            bool bringToForeground, Func<bool>? automationAuthorization = null, bool allowConfiguredPrimary = false)
        {
            ct.ThrowIfCancellationRequested();
            if (QuickActionPlan.IsBatch(action) || action.AccountId == QuickActionPlan.PrimaryId && automationAuthorization == null)
                return Task.FromResult(ExecResult.Fail("请从桌面快捷动作入口执行此动作。"));
            return ExecuteSingleAsync(action, cfg, verifyTarget: false, ct, authorize: automationAuthorization,
                bringToForeground: bringToForeground, automation: automationAuthorization != null,
                localQuickAction: allowConfiguredPrimary);
        }

        private static async Task<ExecResult> ExecuteBatchAsync(ActionItem action, AppConfig cfg,
            CancellationToken ct, Func<bool>? authorize, bool bringToForeground)
        {
            var steps = action.Steps.ToArray();
            var failedTargets = new HashSet<string>(StringComparer.Ordinal);
            var lines = new List<string>(steps.Length);
            var elapsed = Stopwatch.StartNew();
            int succeeded = 0, affected = 0;
            for (int index = 0; index < steps.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (!QuickActionPlan.IsAuthorized(authorize))
                {
                    lines.Add($"{index + 1}. 跳过 · {QuickActionPlan.AuthorizationChangedMessage}");
                    continue;
                }
                var step = steps[index];
                string? targetId = step?.AccountId;
                string targetName = targetId == QuickActionPlan.PrimaryId ? "主会话"
                    : cfg.Accounts.FirstOrDefault(account => account?.Id == targetId)?.UserName ?? targetId ?? "";
                string label = $"{index + 1}. {(string.IsNullOrWhiteSpace(targetName) ? "未选目标" : targetName)} · {step?.Name ?? "未配置任务"}";
                if (string.IsNullOrWhiteSpace(targetId) || step == null)
                {
                    lines.Add(label + " · 失败 · 没有指定目标账号。");
                    continue;
                }
                if (targetId == QuickActionPlan.PrimaryId && authorize == null)
                    targetId = QuickActionPlan.ConfiguredPrimaryAccount(cfg)?.Id ?? targetId;
                if (failedTargets.Contains(targetId))
                {
                    lines.Add(label + " · 跳过 · 此目标的前一步执行失败。");
                    continue;
                }

                ExecResult result;
                try
                {
                    result = QuickActionPlan.IsBatch(step) ? ExecResult.Fail("步骤不能包含其他步骤。")
                        : await ExecuteSingleAsync(step, cfg, verifyTarget: true, ct, authorize,
                            bringToForeground, localQuickAction: authorize == null).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    result = ExecResult.Fail(ex.Message);
                }
                ct.ThrowIfCancellationRequested();

                if (result.Ok) succeeded++;
                else failedTargets.Add(targetId);
                affected += result.AffectedCount;
                lines.Add(label + (result.Ok ? " · 成功 · " : " · 失败 · ") + result.Message);
            }

            return new ExecResult
            {
                Ok = succeeded == steps.Length,
                ExitCode = succeeded == steps.Length ? 0 : 1,
                Message = $"已完成 {succeeded}/{steps.Length} 项" + Environment.NewLine
                    + string.Join(Environment.NewLine, lines),
                ElapsedMs = elapsed.ElapsedMilliseconds,
                AffectedCount = affected
            };
        }

        private static async Task<ExecResult> ExecuteSingleAsync(
            ActionItem action, AppConfig cfg, bool verifyTarget, CancellationToken ct,
            Func<bool>? authorize = null, bool bringToForeground = false, bool desktopSavedAction = false,
            bool automation = false, bool localQuickAction = false)
        {
            ct.ThrowIfCancellationRequested();
            var queueMode = action.BgiQueueMode;
            if (string.IsNullOrWhiteSpace(action.AccountId)) return ExecResult.Fail("没有指定目标账号。");
            bool primary = action.AccountId == QuickActionPlan.PrimaryId;
            Account? account = primary || verifyTarget ? null : cfg.Accounts.FirstOrDefault(a => a?.Id == action.AccountId);
            string missingAccount = "动作「" + action.Name + "」绑定的账号不存在。";
            if (!primary && !verifyTarget && account == null) return ExecResult.Fail(missingAccount);
            if ((verifyTarget || automation) && !Enum.IsDefined(action.Kind)) return ExecResult.Fail("任务类型无效。");
            if (!Enum.IsDefined(queueMode)) return ExecResult.Fail("执行方式无效。");
            var launchMode = action.LaunchMode;
            if (queueMode == BgiQueueMode.Off && (action.Kind is ActionKind.Launch or ActionKind.Restart) && !Enum.IsDefined(launchMode))
                return ExecResult.Fail("程序启动方式无效。");
            bool runBatch = SystemLauncher.IsBatchFile(action.ExePath);
            if (runBatch && (action.Kind != ActionKind.Launch || queueMode != BgiQueueMode.Off))
                return ExecResult.Fail("批处理脚本仅支持直接打开。");
            string workingDirectory = "";
            if (queueMode == BgiQueueMode.Off && action.Kind != ActionKind.Close &&
                !TryResolveWorkingDirectory(action.WorkingDirectory, out workingDirectory))
                return ExecResult.Fail(InvalidWorkingDirectory);

            if (action.DelaySeconds > 0)
            {
                LogBus.Info("等待 " + action.DelaySeconds + " 秒后执行「" + action.Name + "」");
                await Task.Delay(TimeSpan.FromSeconds(action.DelaySeconds), ct).ConfigureAwait(false);
            }
            if (!QuickActionPlan.IsAuthorized(authorize)) return ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage);

            var targetAccount = primary
                ? automation ? QuickActionPlan.ConfiguredPrimaryAccount(cfg) : null
                : cfg.Accounts.FirstOrDefault(a => a?.Id == action.AccountId);
            bool primaryAccount = targetAccount != null && AccountScope.IsPrimaryUser(targetAccount, cfg);
            bool configuredPrimary = primaryAccount && !AccountScope.OnlyAutomationAccounts(cfg);
            if (primaryAccount && !localQuickAction)
                return ExecResult.Fail("此动作需要从本机桌面或自动化流程控制主会话。");
            if (targetAccount != null && !AccountScope.UsesLocalDelivery(targetAccount) && !AccountScope.IsLanAgentPaired(targetAccount))
                return ExecResult.Fail("此账号的 RDP 地址在远端。请从中控台账号配置中的「配对局域网代理」完成配对，并在远端启动代理。");

            if (targetAccount is { LanAgentBinding.Length: > 0 } remote)
            {
                if (!AccountScope.IsAllowed(remote, cfg)) return ExecResult.Fail("目标账号未授权。");
                if (runBatch || workingDirectory.Length > 0)
                    return ExecResult.Fail("批处理和自定义工作目录需要本机 Windows 会话。");
                if (queueMode != BgiQueueMode.Off || action.CloseGenshin || (action.Kind == ActionKind.Launch && action.StopBgiFirst))
                    return ExecResult.Fail("局域网代理支持直接打开、关闭和重启授权程序。请关闭动作的茶包队列、停止 BGI 和关闭游戏选项。");
                return await LanAgentHost.RunAsync(remote, action, authorize, ct).ConfigureAwait(false);
            }

            DesktopBgiLaunch.Route? desktopBgi = null;
            if (!configuredPrimary && !action.LaunchModeExplicit && action.UseDesktopBgiHelper && desktopSavedAction &&
                launchMode == ProgramLaunchMode.Explorer && workingDirectory.Length == 0)
            {
                var prepared = await DesktopBgiLaunch.PrepareAsync(action, cfg, ct).ConfigureAwait(false);
                if (prepared.Error != null) return prepared.Error;
                desktopBgi = prepared.Route;
            }

            Target target;
            if (desktopBgi != null)
            {
                target = desktopBgi.Target;
                verifyTarget = true;
            }
            else if (primary || configuredPrimary)
            {
                var session = QuickActionPlan.ResolveCurrentPrimarySession();
                if (session == null) return ExecResult.Fail("无法确认本机主会话。请以主会话的登录用户运行 SoulLink。");
                if ((configuredPrimary || automation) &&
                    (targetAccount == null || !ReferenceEquals(targetAccount, QuickActionPlan.ConfiguredPrimaryAccount(cfg))
                    || !QuickActionPlan.CanUseCurrentPrimarySession(targetAccount, session)))
                    return ExecResult.Fail("无法唯一核实主会话账号与当前 Windows 用户的绑定。");
                verifyTarget = true;
                target = new Target
                {
                    Account = targetAccount ?? new Account { Id = QuickActionPlan.PrimaryId, UserName = session.UserName },
                    Session = new SessionInfo { Id = session.Id, UserName = session.UserName, State = "Active", SessionName = "Console" },
                    ExpectedOwnerSid = session.OwnerSid,
                    IsPrimaryQuickAction = true
                };
            }
            else
            {
                if (verifyTarget || automation)
                {
                    var accounts = cfg.Accounts.Where(a => a?.Id == action.AccountId).Take(2).ToArray();
                    if (accounts.Length == 0) return ExecResult.Fail(missingAccount);
                    if (accounts.Length > 1) return ExecResult.Fail("目标账号有重复标识，请修正账号配置。");
                    account = accounts[0];
                }
                if (automation && !RdpSessionOperation.UsesLocalSession(account!.RdpHost, false))
                    return ExecResult.Fail("自动化快捷动作需要已核实的本机 Windows 会话或已配对的局域网代理。");
                if (queueMode == BgiQueueMode.Off && (action.Kind is ActionKind.Launch or ActionKind.Restart) &&
                    !RdpSessionOperation.UsesLocalSession(account!.RdpHost, false))
                    return ExecResult.Fail("此程序启动方式需要本机 Windows 会话。");
                var sessions = SessionService.FilterUsers(await SessionService.QueryAsync().WaitAsync(ct).ConfigureAwait(false));
                var resolved = Resolve(account!, sessions, cfg, allowCurrentSessionFallback: !verifyTarget, out string error);
                if (resolved == null) return ExecResult.Fail(error);
                target = resolved;
                if (verifyTarget || automation)
                {
                    if (!automation && !AccountScope.IsAllowed(target.Account, cfg))
                        return ExecResult.Fail("主用户已被全局挂机账号模式排除。");
                    if (!automation && QuickActionPlan.IsPhysicalConsoleSession(target.Session.Id))
                        return ExecResult.Fail("此账号当前在主会话中，请直接选择主会话。");
                    string? ownerSid = ReadSessionOwnerSid(target.Session.Id, target.Account.UserName);
                    if (ownerSid == null) return ExecResult.Fail("无法确认目标账号及会话归属。");
                    target = new Target { Account = target.Account, Session = target.Session, ExpectedOwnerSid = ownerSid };
                }
            }
            if (runBatch && (!IsLocalBatchPath(action.ExePath) || !RdpSessionOperation.UsesLocalSession(target.Account.RdpHost, false)))
                return ExecResult.Fail("批处理快捷动作需要本机 Windows 会话和本机磁盘上的完整脚本路径。");
            if (queueMode == BgiQueueMode.Off && (action.Kind is ActionKind.Launch or ActionKind.Restart) &&
                target.ExpectedOwnerSid.Length == 0)
            {
                string? owner = ReadSessionOwnerSid(target.Session.Id, target.Account.UserName);
                if (owner == null) return ExecResult.Fail("无法核实程序启动的目标 Windows 用户。");
                target = new Target { Account = target.Account, Session = target.Session, ExpectedOwnerSid = owner };
            }
            bool mayReplaceBgi = queueMode != BgiQueueMode.Off || action.Kind is ActionKind.Launch or ActionKind.Restart &&
                (action.StopBgiFirst || BgiTaskArguments.StartsTask(action.Arguments) ||
                 action.Kind == ActionKind.Restart && IsBgiProgram(action.ExePath));
            var authorized = desktopBgi?.Authorized ?? (verifyTarget || automation
                ? CreateDispatchAuthorization(target, cfg, authorize, automation) : authorize);
            if (mayReplaceBgi && QuickActionPlan.IsAuthorized(authorized) &&
                CoopMainOnlineRuntime.BlockingRide(target.Account.Id, action.Name) is { } reason)
                return ExecResult.Fail(reason);
            target.Authorize = mayReplaceBgi ? () => QuickActionPlan.IsAuthorized(authorized) &&
                CoopMainOnlineRuntime.BlockingRide(target.Account.Id, action.Name) == null : authorized;
            ct.ThrowIfCancellationRequested();
            if (!QuickActionPlan.IsAuthorized(target.Authorize)) return ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage);

            if (runBatch)
            {
                var batch = BgiBatchLaunch.Resolve(action.ExePath, action.Arguments, target.Account.UserName);
                if (batch.Error != null) return ExecResult.Fail(batch.Error);
                if (batch.Route is { } redirect)
                {
                    if (!await EnsureToolAsync(cfg, ct).ConfigureAwait(false))
                        return ExecResult.Fail("需要管理员权限才能在目标会话启动 BetterGI。");
                    var launched = await LaunchDesktopBgiAsync(target.Session.Id, target.ExpectedOwnerSid, redirect.Exe,
                        redirect.Arguments, redirect.WorkingDirectory, ProgramLaunchMode.HiddenBat,
                        action.StopBgiFirst || BgiTaskArguments.StartsTask(redirect.Arguments), action.CloseGenshin,
                        action.StopBgiFirst ? action.StopWaitSeconds : 0,
                        () => QuickActionPlan.IsAuthorized(target.Authorize) && redirect.BindingMatches(), ct).ConfigureAwait(false);
                    if (launched.Ok && target.Account.Id != QuickActionPlan.PrimaryId)
                        BgiRuntimeStatus.ReportLaunchAccepted(target.Account.Id, target.Session.Id);
                    return launched;
                }
            }
            if (action.Kind is ActionKind.Launch or ActionKind.Restart && BgiTaskArguments.HasTaskSwitch(action.Arguments) &&
                (!BgiSessionLaunch.TryExecutable(action.ExePath, out _) || !BgiTaskArguments.StartsTask(action.Arguments)))
                return ExecResult.Fail("BetterGI 任务需要实际的 BetterGI.exe 及有效的一条龙或配置组参数。");

            if (queueMode != BgiQueueMode.Off)
            {
                if (!RdpSessionOperation.UsesLocalSession(target.Account.RdpHost, false))
                    return ExecResult.Fail("茶包助手接口仅支持本机 BetterGI。");
                if (!TryGetBgiQueueTask(action, out var oneDragon, out var groups))
                    return ExecResult.Fail("茶包队列通道需要打开 BetterGI 并指定一条龙名称或配置组。");
                if (verifyTarget || automation)
                {
                    if (groups.Length > 1) return ExecResult.Fail("茶包助手接口只支持一个配置组，请重新选择。");
                    var submission = await BgiQueueDispatcher.SubmitQuickActionAsync(target.Session.Id,
                        target.ExpectedOwnerSid, target.IsPrimaryQuickAction, action.ExePath, oneDragon, groups, ct, target.Authorize)
                        .ConfigureAwait(false);
                    if (submission.Ok && target.Account.Id != QuickActionPlan.PrimaryId)
                        BgiRuntimeStatus.ReportLaunchAccepted(target.Account.Id, target.Session.Id);
                    return new ExecResult { Ok = submission.Ok, Message = submission.Message, OutcomeUnknown = submission.OutcomeUnknown };
                }
                return await SubmitBgiTasksAsync(target.Session.Id, action.ExePath, oneDragon, groups, ct)
                    .ConfigureAwait(false);
            }

            if (!await EnsureToolAsync(cfg, ct).ConfigureAwait(false))
                return ExecResult.Fail("需要管理员权限：请右键 SoulLink.exe →「以管理员身份运行」。");

            if (action.LaunchModeExplicit && (action.Kind is ActionKind.Launch or ActionKind.Restart) &&
                (launchMode is ProgramLaunchMode.Explorer or ProgramLaunchMode.HiddenBat) &&
                BgiSessionLaunch.TryExecutable(action.ExePath, out var desktopExe))
                return await LaunchSelectedBgiModeAsync(target, action, desktopExe, workingDirectory, ct).ConfigureAwait(false);

            // ★ 执行前清场：一条龙 / 配置组必须从"BGI 空闲"状态启动，
            //   否则会被"已有任务在跑"挡住。只在**打开**类动作上做，
            //   且只影响目标会话。
            if (!target.IsPrimaryQuickAction && desktopBgi == null
                && (action.Kind == ActionKind.Restart || action.Kind == ActionKind.Launch && action.StopBgiFirst)
                && BgiSessionLaunch.TryExecutable(action.ExePath, out var roleExe))
            {
                var launched = await SystemLauncher.RestartRoleBgiAsync(target.Session.Id, target.ExpectedOwnerSid, roleExe,
                    action.Arguments ?? "", workingDirectory, action.StopBgiFirst && action.CloseGenshin,
                    action.StopBgiFirst ? action.StopWaitSeconds : 0, () => QuickActionPlan.IsAuthorized(target.Authorize), ct)
                    .ConfigureAwait(false);
                return new ExecResult { Ok = launched.Ok, ExitCode = launched.Ok ? 0 : 1, Message = launched.Message,
                    Command = $"角色代理 → 会话 {target.Session.Id} · BetterGI.exe", AffectedCount = launched.Ok ? 1 : 0 };
            }
            if (desktopBgi != null && !action.StopBgiFirst && !BgiTaskArguments.StartsTask(action.Arguments) &&
                BgiTaskPreparer.FindBgiPid(target.Session.Id, action.ExePath) > 0)
                return await LaunchDesktopBgiAsync(target.Session.Id, target.ExpectedOwnerSid, action.ExePath,
                    action.Arguments, workingDirectory, ProgramLaunchMode.Explorer, false, false, 0,
                    () => QuickActionPlan.IsAuthorized(target.Authorize), ct).ConfigureAwait(false);

            if (action.Kind == ActionKind.Launch && (IsBgiProgram(action.ExePath) && action.StopBgiFirst ||
                desktopBgi != null && BgiTaskArguments.StartsTask(action.Arguments)))
            {
                try
                {
                    // BGI 路径：优先用动作里配置的 exe
                    string bgiExe = action.ExePath;
                    LogBus.Info("准备执行「" + action.Name + "」：先停止目标账号的 BGI");

                    var prep = await BgiTaskPreparer.PrepareAsync(
                        target.Session.Id, bgiExe,
                        stopBgi: true,
                        closeGenshin: action.CloseGenshin,
                        extraWaitSeconds: action.StopWaitSeconds,
                        ct, authorize: target.Authorize).ConfigureAwait(false);

                    LogBus.Write(prep.Ok ? LogLevel.Info : LogLevel.Error,
                        "清场" + (prep.Ok ? "完成" : "失败"), prep.Message + "（方式：" + prep.StopMethod + "）");

                    if (!prep.Ok)
                        return ExecResult.Fail("停止 BGI 失败：" + prep.Message);
                }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    LogBus.Error("清场异常：" + ex.Message);
                    return ExecResult.Fail("清场失败：" + ex.Message);
                }
            }

            ct.ThrowIfCancellationRequested();
            if (action.Kind == ActionKind.Close)
                return await CloseAsync(target, action.ExePath, ct).ConfigureAwait(false);

            ProgramLaunchMode? dispatchMode = launchMode == ProgramLaunchMode.ChildProcess ? null : launchMode;
            var result = desktopBgi != null ? await desktopBgi.StartAsync(ct).ConfigureAwait(false)
                : action.Kind == ActionKind.Restart
                    ? await RestartAsync(target, action.ExePath, action.Arguments, ct, bringToForeground, dispatchMode,
                        workingDirectory).ConfigureAwait(false)
                    : await LaunchAsync(target, action.ExePath, action.Arguments, ct, bringToForeground, dispatchMode,
                        workingDirectory).ConfigureAwait(false);
            if (result.Ok && target.Account.Id != QuickActionPlan.PrimaryId && BgiSessionLaunch.TryExecutable(action.ExePath, out _))
            {
                BgiRuntimeStatus.ReportLaunchAccepted(target.Account.Id, target.Session.Id);
            }
            return result;
        }

        private static async Task<ExecResult> LaunchSelectedBgiModeAsync(Target target, ActionItem action, string exe,
            string directory, CancellationToken ct)
        {
            var mode = action.LaunchMode;
            bool stop = action.Kind == ActionKind.Restart || action.StopBgiFirst || BgiTaskArguments.StartsTask(action.Arguments);
            var result = await LaunchDesktopBgiAsync(target.Session.Id, target.ExpectedOwnerSid, exe, action.Arguments,
                directory, mode, stop, action.CloseGenshin, action.StopBgiFirst ? action.StopWaitSeconds : 0,
                () => QuickActionPlan.IsAuthorized(target.Authorize) && action.LaunchModeExplicit && action.LaunchMode == mode,
                ct).ConfigureAwait(false);
            if (result.Ok && target.Account.Id != QuickActionPlan.PrimaryId)
                BgiRuntimeStatus.ReportLaunchAccepted(target.Account.Id, target.Session.Id);
            return result;
        }

        private static async Task<ExecResult> LaunchDesktopBgiAsync(int sessionId, string ownerSid, string exe,
            string arguments, string directory, ProgramLaunchMode mode, bool stop, bool closeGame, int waitSeconds,
            Func<bool> authorized, CancellationToken ct)
        {
            if (BgiTaskArguments.HasTaskSwitch(arguments) && !BgiTaskArguments.StartsTask(arguments))
                return ExecResult.Fail("请指定有效的一条龙或配置组参数。");
            var request = SessionProgramDispatch.Prepare(sessionId, ownerSid, exe, arguments, directory, mode);
            if (request == null) return ExecResult.Fail("无法核实目标会话或 BetterGI 程序路径。");
            bool Authorized() => !ct.IsCancellationRequested && authorized() &&
                SessionExplorer.InspectLoggedOn(sessionId) == request.Session;
            if (!Authorized()) return ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage);
            if (stop)
            {
                using var helper = SessionProgramDispatch.OpenHelper(out _, out string failure, SessionProgramDispatch.MinimumFor(request));
                if (helper == null) return ExecResult.Fail(failure);
                var prepared = await BgiTaskPreparer.PrepareAsync(sessionId, exe, true, closeGame,
                    waitSeconds, ct, Authorized).ConfigureAwait(false);
                if (!prepared.Ok) return ExecResult.Fail(prepared.Message);
            }
            else if (BgiTaskPreparer.FindBgiPid(sessionId, exe) is int pid && pid > 0)
            {
                var identity = BrokerSecurity.InspectProcess(pid);
                if (identity.SessionId != sessionId || identity.Sid != ownerSid)
                    return ExecResult.Fail("无法核实已有 BetterGI 的进程归属。");
                if (!string.IsNullOrWhiteSpace(arguments))
                    return ExecResult.Fail("BetterGI 正在运行。要替换当前任务，请选择重启或指定一条龙或配置组。");
                request = request with { ExistingBgiPid = pid };
            }

            var result = await SessionProgramDispatch.RunAsync(request, Authorized, ct).ConfigureAwait(false);
            if (MissingBgiForeground(result))
                return ExecResult.Fail("BetterGI 可能已启动，但未确认窗口取得前台。请查看目标会话。");
            return new ExecResult { Ok = result.Ok, ExitCode = result.Ok ? 0 : 1, Message = result.Message,
                Command = result.DispatchRoute + " → 会话 " + sessionId + " · BetterGI.exe",
                ElapsedMs = result.ElapsedMs, LaunchedPid = result.Ok ? result.Pid : 0 };
        }

        private static Func<bool> CreateDispatchAuthorization(Target target, AppConfig cfg, Func<bool>? authorize,
            bool automation)
        {
            int sessionId = target.Session.Id;
            if (target.Account.Id == QuickActionPlan.PrimaryId)
                return () => QuickActionPlan.IsAuthorized(authorize)
                    && QuickActionPlan.MatchesCurrentPrimarySession(sessionId, target.ExpectedOwnerSid);

            string accountId = target.Account.Id;
            string accountUser = target.Account.UserName;
            int configuredSession = target.Account.SessionId;
            string? configuredHost = target.Account.RdpHost;
            string? configuredLanBinding = target.Account.LanAgentBinding;
            long logonTime = automation || target.IsPrimaryQuickAction ? WtsSessionQuery.ReadIdentity(sessionId)?.LogonTime ?? 0 : 0;
            return () => QuickActionPlan.IsAuthorized(authorize)
                && cfg.Accounts.Count(account => account?.Id == accountId) == 1
                && cfg.Accounts.Any(account => account?.Id == accountId
                    && account.UserName == accountUser && account.SessionId == configuredSession
                    && account.RdpHost == configuredHost && account.LanAgentBinding == configuredLanBinding)
                && (target.IsPrimaryQuickAction
                    ? ReferenceEquals(target.Account, QuickActionPlan.ConfiguredPrimaryAccount(cfg)) &&
                        QuickActionPlan.MatchesCurrentPrimarySession(sessionId, target.ExpectedOwnerSid) &&
                        logonTime != 0 && WtsSessionQuery.ReadIdentity(sessionId)?.LogonTime == logonTime
                    : automation
                    ? logonTime != 0 && WtsSessionQuery.ReadIdentity(sessionId)?.LogonTime == logonTime
                    : AccountScope.Allows(accountUser, cfg) && !QuickActionPlan.IsPhysicalConsoleSession(sessionId))
                && QuickActionPlan.MatchesSessionOwner(sessionId, target.ExpectedOwnerSid);
        }

        private static string? ReadSessionOwnerSid(int sessionId, string configuredUser)
        {
            var (user, domain) = WtsSessionQuery.AccountForSession(sessionId);
            if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(user)
                || !string.Equals(user, SessionService.BareName(configuredUser), StringComparison.OrdinalIgnoreCase))
                return null;
            try
            {
                var owner = (SecurityIdentifier)new NTAccount(domain, user).Translate(typeof(SecurityIdentifier));
                if (configuredUser.Contains('\\'))
                {
                    string qualifiedUser = configuredUser.StartsWith(".\\", StringComparison.Ordinal)
                        ? Environment.MachineName + configuredUser[1..] : configuredUser;
                    var configured = new NTAccount(qualifiedUser).Translate(typeof(SecurityIdentifier));
                    if (!owner.Equals(configured)) return null;
                }
                return owner.Value;
            }
            catch (IdentityNotMappedException) { return null; }
        }

        internal static bool TryGetBgiQueueTask(ActionItem action, out string? oneDragon, out string[] groups)
        {
            oneDragon = null;
            groups = [];
            return !QuickActionPlan.IsBatch(action) && action.Kind == ActionKind.Launch
                && string.Equals(Path.GetFileName(action.ExePath?.Trim().Trim('"')),
                    "BetterGI.exe", StringComparison.OrdinalIgnoreCase)
                && BgiTaskArguments.TryParseNamedTask(action.Arguments, out oneDragon, out groups);
        }

        internal static async Task<ExecResult> SubmitBgiTasksAsync(int sessionId, string exePath,
            string? oneDragon, string[] groups, CancellationToken ct = default)
        {
            if (groups.Length > 1) return ExecResult.Fail("茶包助手接口只支持一个配置组，请重新选择。");
            var submission = oneDragon == null
                ? await BgiQueueDispatcher.SubmitGroupsAsync(sessionId, exePath, groups, BgiQueueMode.Preempt, ct)
                    .ConfigureAwait(false)
                : await BgiQueueDispatcher.SubmitAsync(sessionId, exePath, null, oneDragon, BgiQueueMode.Preempt, ct)
                    .ConfigureAwait(false);
            return new ExecResult { Ok = submission.Ok, Message = submission.Message, OutcomeUnknown = submission.OutcomeUnknown };
        }

        // ── 辅助 ──────────────────────────────────────────────────────────────

        /// <summary>日志 / 界面里一律隐藏密码。</summary>
        public static string MaskPassword(string commandLine)
        {
            if (string.IsNullOrEmpty(commandLine)) return "";
            return System.Text.RegularExpressions.Regex.Replace(commandLine,
                "(-p\\s+)(\"(?:[^\"]*)\"|\\S+)", "$1***");
        }

        /// <summary>从输出里解析出新进程 PID；解析不到返回 -1。</summary>
        public static int ParseStartedPid(string text)
        {
            if (string.IsNullOrEmpty(text)) return -1;
            var m = System.Text.RegularExpressions.Regex.Match(text,
                @"(?:process ID|进程\s*ID|PID)\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int pid) && pid > 0) return pid;
            return -1;
        }



        public static string? TranslateText(string text)
        {
            string msg = (text ?? "").ToLowerInvariant();
            if (msg.Contains("access is denied") || msg.Contains("拒绝访问"))
                return "访问被拒绝：请确认已用「以管理员身份运行」启动 SoulLink，且账号有登录权限。";
            if (msg.Contains("logon failure") || msg.Contains("登录失败") || msg.Contains("1326"))
                return "用户名或密码不正确（登录失败 1326）。";
            if (msg.Contains("could not start pssexesvc") || msg.Contains("无法启动 psexesvc"))
                return "投送通道启动失败：请检查是否以管理员身份运行，以及杀软是否拦截了计划任务。";
            if (msg.Contains("could not start") || msg.Contains("无法启动") || msg.Contains("启动失败"))
            {
                string line = ProcessService.FirstLine(text ?? "");
                return string.IsNullOrEmpty(line) ? "启动失败。" : "启动失败：" + line;
            }
            if (msg.Contains("no process is on the other end"))
                return "目标会话已断开或不可交互。";
            if (msg.Contains("not found") || msg.Contains("找不到"))
                return "目标程序路径不存在，请检查程序路径（目标端视角）。";
            return null;
        }
    }
}
