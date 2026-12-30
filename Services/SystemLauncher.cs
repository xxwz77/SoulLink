using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    /// <summary>
    /// 跨会话进程投送（SYSTEM 通道，免安装、无外部依赖）。
    ///
    /// 为什么必须走真 SYSTEM（HANDOFF 3.2，实测结论，别再试别的）：
    ///   - 管理员令牌 + WTSQueryUserToken            → 1314（不是 SYSTEM 就不行）
    ///   - 管理员 + 窃取 SYSTEM 令牌 + 冒充           → 1314
    ///   - CreateProcessWithTokenW                    → 假成功，进程落在调用者会话
    ///   - 真 SYSTEM（服务或计划任务）+ CreateProcessAsUser → ✅ 26ms，落点正确
    ///
    /// 所以这里的做法是：
    ///   1. 管理员进程拿到 SeDebugPrivilege，从会话 0 的 winlogon 偷一个 SYSTEM 令牌；
    ///   2. 用 schtasks /ru SYSTEM 拉起"引导进程"（免安装，用完即删，无服务残留）；
    ///   3. 引导进程自己是 SYSTEM，这时 WTSQueryUserToken 才合法，
    ///      再 CreateProcessAsUser 把目标程序投进目标会话的桌面。
    ///
    /// 引导进程就是 SoulLink.exe 自己（--system-run 模式），不需要额外打包任何东西。
    /// </summary>
    public static partial class SystemLauncher
    {
        // ── 公共结果 ─────────────────────────────────────────────────────────

        public sealed class Result
        {
            public bool Ok { get; set; }
            public int Pid { get; set; }
            public string Message { get; set; } = "";
            public long ElapsedMs { get; set; }
            public bool SessionMismatch { get; set; }
            public bool ViaBroker { get; set; }
            public string DispatchRoute { get; set; } = "";
            internal long LaunchFileTime { get; set; }
            internal bool? BgiForegroundConfirmed { get; set; }
            internal bool BgiWindowReady { get; set; }
            internal bool BgiAlreadyRunning { get; set; }

            public static Result Fail(string msg) => new Result { Ok = false, Message = msg };
        }

        /// <summary>投送请求（写进临时 job 文件，交给 SYSTEM 引导进程读）。</summary>
        public sealed class Job
        {
            public int SessionId { get; set; }
            public string ExePath { get; set; } = "";
            public string Arguments { get; set; } = "";
            public string WorkingDir { get; set; } = "";
            /// <summary>true = 在用户交互桌面（winsta0\default）上启动，false = 后台</summary>
            public bool Interactive { get; set; } = true;
            public string ResultPath { get; set; } = "";
            public bool RequireElevated { get; set; } = true;
            public string ExpectedOwnerSid { get; set; } = "";
            public string Nonce { get; set; } = "";
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public bool CaptureLaunchTime { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public long LaunchFileTime { get; set; }

            /// <summary>
            /// 追加给目标进程的环境变量（会覆盖同名项）。
            /// ★ 3.2.8：录制回放要写主程序目录，而代理运行在 Program Files，
            ///   自己推不出主程序位置，必须由投送方显式告知。
            /// </summary>
            public Dictionary<string, string> Env { get; set; } = new();
        }

        // ── 特权 ─────────────────────────────────────────────────────────────

        private static bool _privsReady;

        /// <summary>启用当前进程的特权（管理员才能成功）。</summary>
        public static void EnablePrivileges()
        {
            if (_privsReady) return;
            foreach (var name in new[]
            {
                "SeDebugPrivilege", "SeAssignPrimaryTokenPrivilege",
                "SeIncreaseQuotaPrivilege", "SeTcbPrivilege", "SeBackupPrivilege"
            })
            {
                TryEnable(name);
            }
            _privsReady = true;
        }

        private static void TryEnable(string privilege)
        {
            IntPtr hToken = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out hToken))
                    return;
                if (!LookupPrivilegeValue(null, privilege, out LUID luid)) return;

                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SE_PRIVILEGE_ENABLED
                };
                AdjustTokenPrivileges(hToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
            finally { if (hToken != IntPtr.Zero) CloseHandle(hToken); }
        }

        public static bool IsElevated
        {
            get
            {
                try
                {
                    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out IntPtr h)) return false;
                    try
                    {
                        var elevation = new TOKEN_ELEVATION();
                        int size = Marshal.SizeOf(elevation);
                        IntPtr p = Marshal.AllocHGlobal(size);
                        try
                        {
                            if (GetTokenInformation(h, TOKEN_INFORMATION_CLASS.TokenElevation, p, size, out int ret))
                                return Marshal.PtrToStructure<TOKEN_ELEVATION>(p).TokenIsElevated != 0;
                        }
                        finally { Marshal.FreeHGlobal(p); }
                    }
                    finally { CloseHandle(h); }
                }
                catch { }
                return false;
            }
        }

        // ── 投送 ─────────────────────────────────────────────────────────────

        /// <summary>
#if !SOULLINK_BROKER
        // ★ t16（T7b）：LaunchAsync 是「SYSTEM 计划任务」免安装投送通道（schtasks + AccountScope + BgiStartGuard）。
        //   Broker 服务只走 LaunchAdminAgentFromBroker（服务内 WTSQueryUserToken 直投），不需要这条通道，
        //   且 AccountScope → App.Config(WPF) / BgiStartGuard → BgiTaskPreparer 会把无 UI Broker 拉回 WPF。
        /// 把 exePath 投进 sessionId 对应的用户桌面。全程免安装，用完不留痕。
        /// </summary>
        /// <param name="bootstrapExe">
        /// 承担 SYSTEM 引导身份的 SoulLink.exe 路径。
        /// ★ 必须显式传入：Environment.ProcessPath 在别的宿主（测试程序、命令行工具）里会指向那个程序，
        ///   而不是 SoulLink.exe，导致引导进程根本不是我们的 --system-run 实现。
        /// </param>
        /// <summary>
        /// 投送串行化闸门。
        ///
        /// ★ 必须串行：每次投送都会创建/运行/删除一个 SYSTEM 计划任务，
        ///   多个账号同时投送时 schtasks 会并发操作同一批任务名与临时文件，
        ///   表现为互相阻塞甚至整体卡死（用户实测：多账号自动投送时界面冻住）。
        ///   这里用信号量保证同一时刻只有一个投送在进行。
        /// </summary>
        private static readonly System.Threading.SemaphoreSlim LaunchGate =
            new System.Threading.SemaphoreSlim(1, 1);

        // Installed modules bind to the exact signature of the host they were compiled against.
        public static Task<Result> LaunchAsync(int sessionId, string exePath, string arguments,
            string workingDir, bool interactive, string? bootstrapExe, CancellationToken ct,
            Dictionary<string, string>? env, string expectedOwnerSid)
            => LaunchAsync(sessionId, exePath, arguments, workingDir, interactive, bootstrapExe, ct, env, expectedOwnerSid, false, null);

        public static Task<Result> LaunchAsync(int sessionId, string exePath, string arguments,
            string workingDir, bool interactive, string? bootstrapExe, CancellationToken ct,
            Dictionary<string, string>? env, string expectedOwnerSid, bool bringToForeground)
            => LaunchAsync(sessionId, exePath, arguments, workingDir, interactive, bootstrapExe, ct, env, expectedOwnerSid, bringToForeground, null);

        public static async Task<Result> LaunchAsync(int sessionId, string exePath, string arguments,
            string workingDir = "", bool interactive = true, string? bootstrapExe = null,
            CancellationToken ct = default, Dictionary<string, string>? env = null, string expectedOwnerSid = "",
            bool bringToForeground = false, SoulLink.Models.ProgramLaunchMode? launchMode = null)
            => await LaunchGuardedAsync(sessionId, exePath, arguments, workingDir, interactive, bootstrapExe,
                ct, env, expectedOwnerSid, verifyPrimary: false, authorize: null, bringToForeground, launchMode).ConfigureAwait(false);

        // Keep the compiled entry point used by modules built before the game-restore option.
        internal static Task<Result> LaunchQuickActionAsync(int sessionId, string ownerSid, bool primary,
            string exePath, string arguments, string workingDir, CancellationToken ct, Func<bool>? authorize,
            bool bringToForeground = false, SoulLink.Models.ProgramLaunchMode? launchMode = null)
            => LaunchQuickActionAsync(sessionId, ownerSid, primary, exePath, arguments, workingDir, ct, authorize,
                bringToForeground, launchMode, restoreDragonGame: false);

        internal static Task<Result> LaunchQuickActionAsync(int sessionId, string ownerSid, bool primary,
            string exePath, string arguments, string workingDir, CancellationToken ct, Func<bool>? authorize,
            bool bringToForeground, SoulLink.Models.ProgramLaunchMode? launchMode, bool restoreDragonGame)
            => LaunchGuardedAsync(sessionId, exePath, arguments, workingDir, true, null, ct, null, ownerSid, primary,
                authorize, bringToForeground, launchMode, restoreDragonGame);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> RoleLaunchGates = new();

        internal static Task<Result> LaunchRoleBgiAsync(int sessionId, string ownerSid, string exe, string arguments,
            string directory, bool closeGame, int waitSeconds, Func<bool> authorized, CancellationToken ct,
            Func<Func<bool>, bool>? prepareAfterStop = null)
            => LaunchRoleBgiAsync(sessionId, ownerSid, exe, arguments, directory, closeGame, waitSeconds, authorized, ct,
                replaceExisting: BgiTaskArguments.StartsTask(arguments), prepareAfterStop);

        internal static Task<Result> RestartRoleBgiAsync(int sessionId, string ownerSid, string exe, string arguments,
            string directory, bool closeGame, int waitSeconds, Func<bool> authorized, CancellationToken ct)
            => LaunchRoleBgiAsync(sessionId, ownerSid, exe, arguments, directory, closeGame, waitSeconds, authorized, ct,
                replaceExisting: true);

        private static Task<Result> LaunchRoleBgiAsync(int sessionId, string ownerSid, string exe, string arguments,
            string directory, bool closeGame, int waitSeconds, Func<bool> authorized, CancellationToken ct, bool replaceExisting,
            Func<Func<bool>, bool>? prepareAfterStop = null)
        {
#if COOP_STANDALONE_CLIENT
            return LaunchStandaloneRoleBgiAsync(sessionId, ownerSid, exe, arguments, directory, authorized, ct,
                replaceExisting, closeGame && replaceExisting, waitSeconds, prepareAfterStop);
#else
            if (string.IsNullOrEmpty(ownerSid) || PrepareRoleBgi(sessionId, ownerSid, exe, arguments, directory) is not { } request)
                return Task.FromResult(Result.Fail("角色会话或 BetterGI 路径无效。"));
            return RunRoleBgiAsync(request, authorized, ct, replaceExisting, closeGame && replaceExisting, waitSeconds, prepareAfterStop);
#endif
        }

#if COOP_STANDALONE_CLIENT
        private static async Task<Result> LaunchStandaloneRoleBgiAsync(int sessionId, string ownerSid, string exe, string args,
            string directory, Func<bool> authorized, CancellationToken ct, bool replaceExisting, bool closeGame, int waitSeconds,
            Func<Func<bool>, bool>? prepareAfterStop)
        {
            if (sessionId != SessionService.CurrentSessionId || !authorized() ||
                !SoulLink.Relay.BgiSessionLaunch.TryExecutable(exe, out _))
                return Result.Fail("无法核对当前会话的 BetterGI。");
            var existing = replaceExisting ? null : ExistingBgi(sessionId, ownerSid, exe, args);
            if (existing != null) return existing;
            var guard = await BgiTaskPreparer.PrepareAsync(sessionId, exe, replaceExisting, closeGame, waitSeconds, ct, authorized)
                .ConfigureAwait(false);
            if (!guard.Ok) return Result.Fail(guard.Message);
            if (prepareAfterStop != null && (!replaceExisting || !authorized() || !prepareAfterStop(authorized)))
                return Result.Fail("无法确认写入本次 BetterGI 任务配置，未启动任务。");
            return await Task.Run(() => LaunchCurrentSessionBgi(sessionId, ownerSid, exe, args, directory, authorized, ct), ct)
                .ConfigureAwait(false);
        }

        internal static Result LaunchCurrentSessionBgi(int sessionId, string ownerSid, string exe, string arguments,
            string directory, Func<bool> authorized, CancellationToken ct)
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (sessionId != SessionService.CurrentSessionId || identity.IsSystem || identity.User?.Value != ownerSid ||
                !authorized() || LaunchForeground.CaptureDesktop(sessionId, ownerSid) is not { } desktop)
                return Result.Fail("无法核对当前 BetterGI 的 Windows 登录会话。");
            var info = new ProcessStartInfo(exe, arguments) { WorkingDirectory = directory, UseShellExecute = true };
            ct.ThrowIfCancellationRequested();
            if (!authorized()) return Result.Fail("角色账号或登录会话已变化。");
            using var process = Process.Start(info);
            if (process == null) return Result.Fail("未启动 BetterGI。");
            bool foreground = LaunchForeground.ActivateNewProcess(process, desktop, ct, authorized).Confirmed;
            return new Result
            {
                Ok = foreground, Pid = process.Id, BgiForegroundConfirmed = foreground, DispatchRoute = "当前会话",
                Message = foreground ? "已确认启动 BetterGI。" : "BetterGI 可能已启动，但未确认窗口取得前台。请查看目标会话。"
            };
        }
#endif

        private static SoulLink.Relay.SessionExplorer.BgiRequest? PrepareRoleBgi(int sessionId, string ownerSid,
            string exe, string arguments, string directory) =>
            SessionProgramDispatch.InspectProgram(sessionId, ownerSid, exe, arguments, directory) is { } target &&
            SoulLink.Relay.BgiSessionLaunch.TryExecutable(target.Exe, out _)
                ? new(target.Session, target.Exe, target.Arguments, target.WorkingDirectory, CheckOnly: true)
                : null;

        private static async Task<Result> RunRoleBgiAsync(SoulLink.Relay.SessionExplorer.BgiRequest request,
            Func<bool> authorized, CancellationToken ct, bool replaceExisting, bool closeGame = false, int waitSeconds = 0,
            Func<Func<bool>, bool>? prepareAfterStop = null)
        {
            var binding = request.Session;
            var gate = RoleLaunchGates.GetOrAdd(binding.SessionId, static _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return Result.Fail("该角色正在启动 BetterGI。");
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!authorized() || SoulLink.Relay.SessionExplorer.Inspect(binding.SessionId) != binding)
                    return Result.Fail("角色账号或登录会话已变化。");
                var existing = replaceExisting ? null : ExistingBgi(binding.SessionId, binding.OwnerSid, request.Exe, request.Arguments);
                if (existing is { Ok: false }) return existing;
#if !COOP_STANDALONE_CLIENT
                if (binding.SessionId == SessionService.CurrentSessionId && QuickActionPlan.IsPhysicalConsoleSession(binding.SessionId))
                    return await RunPrimaryRoleBgiAsync(request, existing, authorized, ct, replaceExisting, closeGame,
                        waitSeconds, prepareAfterStop).ConfigureAwait(false);
#endif
                var relay = RelayClient.FindLiveBySession(binding.SessionId);
                if (relay == null) return Result.Fail("角色会话代理未在线。");
                var sid = new System.Security.Principal.SecurityIdentifier(binding.OwnerSid);
                bool Current() => authorized() && relay.AgentSessionLogon == binding.LogonTime &&
                    ReferenceEquals(RelayClient.FindLiveBySession(binding.SessionId), relay) &&
                    SoulLink.Relay.SessionExplorer.Inspect(binding.SessionId) == binding &&
                    relay.MatchesFileDropPeer(sid, out uint pid) && pid == relay.AgentPid;
                if (!Current()) return Result.Fail("角色账号或登录会话已变化。");
                const string command = SoulLink.Relay.SessionExplorer.BgiCommand;
                var ready = await relay.SendAsync(new { Cmd = command, RoleBgi = request }, 5000, ct, Current).ConfigureAwait(false);
                if (ready is not { Ok: true, Info: command })
                    return Result.Fail(string.IsNullOrWhiteSpace(ready?.Message) ? "角色代理无法准备 BetterGI，请检查代理版本和投送状态。" : ready.Message);
                if (replaceExisting)
                    ApplicationLog.Write("BGI", $"角色代理预检通过，开始处理任务或重启请求，程序 {request.Exe}", binding.SessionId.ToString());
                var guard = await BgiTaskPreparer.PrepareAsync(binding.SessionId, request.Exe, replaceExisting, closeGame, waitSeconds, ct, Current).ConfigureAwait(false);
                if (!guard.Ok) return Result.Fail(guard.Message);
                await App.PrepareRdpForBgiAsync(binding, Current, ct).ConfigureAwait(false);
                if (prepareAfterStop != null && (!replaceExisting || !Current() || !prepareAfterStop(Current)))
                    return Result.Fail("无法确认写入本次 BetterGI 任务配置，未启动任务。");
                long requestedUtcTicks = DateTime.UtcNow.Ticks;
                var reply = await relay.SendAsync(new { Cmd = command, RoleBgi = request with
                    { CheckOnly = false, ExistingPid = existing?.Pid ?? 0 } },
                    25000, ct, Current).ConfigureAwait(false);
                var result = RoleBgiLaunchReceipt.Read(reply, existing?.Pid ?? 0, binding.SessionId, binding.OwnerSid,
                    request.Exe, requestedUtcTicks, () => !ct.IsCancellationRequested && Current(), guard.Message);
                if (result.Ok && relay.AccountId is { Length: > 0 } accountId)
                    BgiRuntimeStatus.ReportLaunchAccepted(accountId, binding.SessionId);
                return result;
            }
            finally { gate.Release(); }
        }

#if !COOP_STANDALONE_CLIENT
        private static async Task<Result> RunPrimaryRoleBgiAsync(SoulLink.Relay.SessionExplorer.BgiRequest request,
            Result? existing, Func<bool> authorized, CancellationToken ct, bool replaceExisting, bool closeGame,
            int waitSeconds, Func<Func<bool>, bool>? prepareAfterStop)
        {
            var binding = request.Session;
            var config = App.Config;
            var primary = QuickActionPlan.ResolveCurrentPrimarySession();
            if (primary == null || primary.Id != binding.SessionId || primary.OwnerSid != binding.OwnerSid)
                return Result.Fail("无法核实主会话的 Windows 登录。");
            var accounts = AccountScope.Accounts(config).Where(account => AccountScope.IsPrimaryUser(account, config)
                && QuickActionPlan.CanUseCurrentPrimarySession(account, primary)).Take(2).ToArray();
            if (accounts is not [var account]) return Result.Fail("请先为主会话绑定 BetterGI 路径。");

            bool Current() => !ct.IsCancellationRequested && authorized() && ReferenceEquals(config, App.Config)
                && config.Accounts.Contains(account) && AccountScope.IsAllowed(account, config)
                && AccountScope.IsPrimaryUser(account, config) && QuickActionPlan.CanUseCurrentPrimarySession(account, primary)
                && BgiEditorRuntime.Equal(BgiPathResolver.GetBoundPath(account.UserName), request.Exe)
                && QuickActionPlan.IsPhysicalConsoleSession(binding.SessionId)
                && SoulLink.Relay.SessionExplorer.Inspect(binding.SessionId) == binding;
            if (!Current()) return Result.Fail("主会话、BetterGI 路径绑定或执行权限已变化。");
            if (!IsElevated) return Result.Fail("需要管理员权限才能启动主会话的 BetterGI。");
            if (LaunchForeground.CaptureDesktop(binding.SessionId, binding.OwnerSid, out string diagnostic) is not { } desktop)
                return Result.Fail(diagnostic);
            if (existing != null)
            {
                var foreground = await Task.Run(() => LaunchForeground.ActivateExistingBgi(existing.Pid, request.Exe,
                    desktop, ct, Current), ct).ConfigureAwait(false);
                existing.DispatchRoute = "主会话";
                existing.Ok = foreground.Confirmed;
                existing.BgiForegroundConfirmed = foreground.Confirmed;
                existing.Message = foreground.Confirmed ? "已有 BetterGI 窗口已取得前台，已保留当前任务。"
                    : "未确认已有 BetterGI 窗口取得前台。" + foreground.Diagnostic;
                return existing;
            }

            using var image = File.Open(request.Exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            var guard = await BgiTaskPreparer.PrepareAsync(binding.SessionId, request.Exe, replaceExisting,
                closeGame, waitSeconds, ct, Current).ConfigureAwait(false);
            if (!guard.Ok) return Result.Fail(guard.Message);
            if (prepareAfterStop != null && (!replaceExisting || !Current() || !prepareAfterStop(Current)))
                return Result.Fail("无法确认写入本次 BetterGI 任务配置，未启动任务。");
            await LaunchGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!Current()) return Result.Fail("主会话、BetterGI 路径绑定或执行权限已变化。");
                if (BgiTaskPreparer.HasRunningProcess(binding.SessionId, request.Exe))
                    return Result.Fail("目标会话的 BetterGI 已启动，请核对当前任务。");
                var result = await LaunchCoreAsync(binding.SessionId, request.Exe, request.Arguments,
                    request.WorkingDirectory, true, null, ct, expectedOwnerSid: binding.OwnerSid, authorize: Current)
                    .ConfigureAwait(false);
                result.DispatchRoute = "主会话";
                if (result.Ok) BgiRuntimeStatus.ReportLaunchAccepted(account.Id, binding.SessionId);
                return result;
            }
            finally { LaunchGate.Release(); }
        }
#endif

        private static Result? ExistingBgi(int sessionId, string ownerSid, string exePath, string arguments)
        {
            int pid = BgiTaskPreparer.FindBgiPid(sessionId, exePath);
            if (pid == 0) return null;
            var identity = BrokerSecurity.InspectProcess(pid);
            if (identity.SessionId != sessionId || identity.Sid != ownerSid)
                return Result.Fail("无法核实已有 BetterGI 的进程归属。");
            if (!string.IsNullOrWhiteSpace(arguments))
                return Result.Fail("BetterGI 正在运行。要替换当前任务，请选择重启或指定一条龙或配置组。");
            return new Result { Ok = true, Pid = pid, BgiAlreadyRunning = true,
                Message = $"目标会话的 BetterGI 已在运行（PID {pid}），已保留当前任务。" };
        }

        internal static Task<Result> LaunchSessionWorkerAsync(int sessionId, string ownerSid, bool primary,
            string directory, string endpoint, CancellationToken ct, Func<bool> authorize, SessionWorkerBootstrap worker)
            => LaunchGuardedAsync(sessionId, Path.Combine(directory, CommunityModulePackage.WorkerEntry[7..]),
                $"--session-worker {endpoint} {Environment.ProcessId}", directory, true, null, ct, null, ownerSid,
                primary, authorize, false, null, worker: worker);

        private static async Task<Result> LaunchGuardedAsync(int sessionId, string exePath, string arguments,
            string workingDir, bool interactive, string? bootstrapExe, CancellationToken ct,
            Dictionary<string, string>? env, string expectedOwnerSid, bool verifyPrimary, Func<bool>? authorize,
            bool bringToForeground, SoulLink.Models.ProgramLaunchMode? launchMode, bool restoreDragonGame = false,
            SessionWorkerBootstrap? worker = null)
        {
            if (!verifyPrimary && AccountScope.OnlyAutomationAccounts())
            {
                var sessions = await SessionService.QueryAsync().ConfigureAwait(false);
                var target = sessions.FirstOrDefault(s => s.Id == sessionId);
                if (target != null && !AccountScope.Allows(target.UserName)) return Result.Fail("主用户已被全局挂机账号模式排除");
            }
            ct.ThrowIfCancellationRequested();
            if (authorize?.Invoke() == false) return Result.Fail(QuickActionPlan.AuthorizationChangedMessage);
            if (verifyPrimary && !QuickActionPlan.MatchesCurrentPrimarySession(sessionId, expectedOwnerSid))
                return Result.Fail("无法确认本机主会话，已取消启动。");
            bool redirectedBatch = false;
            if (IsBatchFile(exePath))
            {
                var (user, _) = WtsSessionQuery.AccountForSession(sessionId);
                var batch = BgiBatchLaunch.Resolve(exePath, arguments, user);
                if (batch.Error != null) return Result.Fail(batch.Error);
                if (batch.Route is { } redirect)
                {
                    exePath = redirect.Exe;
                    workingDir = redirect.WorkingDirectory;
                    arguments = redirect.Arguments;
                    redirectedBatch = true;
                    launchMode = SoulLink.Models.ProgramLaunchMode.HiddenBat;
                    var previousAuthorization = authorize;
                    authorize = () => previousAuthorization?.Invoke() != false && redirect.BindingMatches();
                }
            }
            bool isBgi = string.Equals(Path.GetFileName(exePath.Trim().Trim('"')), "BetterGI.exe", StringComparison.OrdinalIgnoreCase);
            if (BgiTaskArguments.HasTaskSwitch(arguments) && (!isBgi || !BgiTaskArguments.StartsTask(arguments)))
                return Result.Fail("BetterGI 任务需要实际的 BetterGI.exe 及有效的一条龙或配置组参数。");
            if (launchMode.HasValue && (!Enum.IsDefined(launchMode.Value) || !interactive || bootstrapExe != null ||
                env is { Count: > 0 })) return Result.Fail("程序启动方式和执行上下文不匹配。");
            var desktopProgram = launchMode.HasValue && !IsBatchFile(exePath)
                ? SessionProgramDispatch.Prepare(sessionId, expectedOwnerSid, exePath, arguments, workingDir, launchMode.Value)
                : null;
            if (launchMode.HasValue && !IsBatchFile(exePath) && desktopProgram == null)
                return Result.Fail("无法确认目标 Windows 桌面或本机程序路径。");
            if (isBgi)
            {
                if (!interactive || env is { Count: > 0 } || bootstrapExe != null)
                    return Result.Fail("BetterGI 需要经过验证的交互桌面启动。");
                if (expectedOwnerSid.Length == 0 && SoulLink.Relay.SessionExplorer.InspectLoggedOn(sessionId) is { } bgiSession)
                    expectedOwnerSid = bgiSession.OwnerSid;
                if (!redirectedBatch && !verifyPrimary && sessionId != SessionService.CurrentSessionId)
                {
                    if (PrepareRoleBgi(sessionId, expectedOwnerSid, exePath, arguments, workingDir) is not { } request)
                        return Result.Fail("角色会话或 BetterGI 路径无效。");
                    return await RunRoleBgiAsync(request with { RestoreDragonGame = restoreDragonGame }, () => authorize?.Invoke() != false, ct,
                        replaceExisting: BgiTaskArguments.StartsTask(arguments)).ConfigureAwait(false);
                }
                if (!BgiTaskArguments.StartsTask(arguments))
                {
                    if (ExistingBgi(sessionId, expectedOwnerSid, exePath, arguments) is { } existing)
                    {
                        if (!existing.Ok) return existing;
                        bool Authorized() => authorize?.Invoke() != false && (!verifyPrimary ||
                            QuickActionPlan.MatchesCurrentPrimarySession(sessionId, expectedOwnerSid));
                        if (desktopProgram != null)
                            return await SessionProgramDispatch.RunAsync(desktopProgram with { ExistingBgiPid = existing.Pid }, Authorized, ct)
                                .ConfigureAwait(false);
                        if (SoulLink.Relay.SessionExplorer.Inspect(sessionId) is not { } binding || binding.OwnerSid != expectedOwnerSid)
                            return Result.Fail("无法核实已有 BetterGI 的目标 Windows 登录会话。");
                        await App.PrepareRdpForBgiAsync(binding, Authorized, ct).ConfigureAwait(false);
                        var currentDesktop = LaunchForeground.CaptureDesktop(sessionId, expectedOwnerSid, out string diagnostic);
                        if (currentDesktop == null) return Result.Fail(diagnostic);
                        var foreground = await Task.Run(() => LaunchForeground.ActivateExistingBgi(existing.Pid,
                            exePath, currentDesktop, ct, Authorized)).ConfigureAwait(false);
                        existing.Ok = foreground.Confirmed;
                        existing.BgiForegroundConfirmed = foreground.Confirmed;
                        existing.Message = foreground.Confirmed ? "已有 BetterGI 窗口已取得前台，已保留当前任务。"
                            : "未确认已有 BetterGI 窗口取得前台。" + foreground.Diagnostic;
                        return existing;
                    }
                }
                else
                {
                    if (desktopProgram != null)
                    {
                        using var helper = SessionProgramDispatch.OpenHelper(out _, out string failure,
                            SessionProgramDispatch.MinimumFor(desktopProgram));
                        if (helper == null) return Result.Fail(failure);
                    }
                    var guard = await BgiStartGuard.BeforeStartAsync(sessionId, exePath, ct, authorize: authorize).ConfigureAwait(false);
                    if (!guard.Ok) return Result.Fail(guard.Message);
                }
            }
            if (desktopProgram != null)
                return await SessionProgramDispatch.RunAsync(desktopProgram, () => authorize?.Invoke() != false &&
                    (!verifyPrimary || QuickActionPlan.MatchesCurrentPrimarySession(sessionId, expectedOwnerSid)), ct).ConfigureAwait(false);
            if (worker == null && IsElevated && interactive && bootstrapExe == null && env is not { Count: > 0 }
                && expectedOwnerSid.Length > 0 && BrokerProgramProtocol.IsOrdinaryExecutable(exePath)
                && string.Equals(workingDir, Path.GetDirectoryName(exePath), StringComparison.OrdinalIgnoreCase)
                && RelayClient.FindBySession(sessionId) is { } relay)
            {
                if (authorize?.Invoke() == false) return Result.Fail(QuickActionPlan.AuthorizationChangedMessage);
                var broker = await relay.TryLaunchOrdinaryProgramAsync(expectedOwnerSid, exePath, arguments, ct, authorize).ConfigureAwait(false);
                if (broker != null)
                    return new Result { Ok = broker.Code == BrokerProgramProtocol.Launched && broker.Pid > 0,
                        Message = broker.Message, Pid = broker.Pid, ElapsedMs = broker.ElapsedMs, ViaBroker = true };
            }

            // The legacy bootstrap returns a creation time captured from its own process handle.
            // The current Broker reply only carries a PID and does not authorize a focus handoff.
            var desktop = !isBgi && bringToForeground && interactive && bootstrapExe == null && env is not { Count: > 0 } &&
                sessionId == SessionService.CurrentSessionId &&
                string.Equals(Path.GetExtension(exePath.Trim().Trim('"')), ".exe", StringComparison.OrdinalIgnoreCase)
                ? LaunchForeground.CaptureDesktop(sessionId, expectedOwnerSid) : null;
            await LaunchGate.WaitAsync(ct).ConfigureAwait(false);
            Result result;
            try
            {
                if (authorize?.Invoke() == false) return Result.Fail(QuickActionPlan.AuthorizationChangedMessage);
                if (verifyPrimary && !QuickActionPlan.MatchesCurrentPrimarySession(sessionId, expectedOwnerSid))
                    return Result.Fail("本机主会话已变化，已取消启动。");
                if (worker != null)
                {
                    bool Current() => authorize?.Invoke() == true && (!verifyPrimary ||
                        QuickActionPlan.MatchesCurrentPrimarySession(sessionId, expectedOwnerSid));
                    return await worker.LaunchAsync(new Job
                    {
                        SessionId = sessionId, ExpectedOwnerSid = expectedOwnerSid,
                        ExePath = exePath, Arguments = arguments, WorkingDir = workingDir,
                        Interactive = true, RequireElevated = true
                    }, Current, ct).ConfigureAwait(false);
                }
                result = await LaunchCoreAsync(sessionId, exePath, arguments, workingDir, interactive, bootstrapExe,
                    ct, env, expectedOwnerSid, authorize, captureLaunchTime: desktop != null).ConfigureAwait(false);
            }
            finally { LaunchGate.Release(); }

            if (result.Ok && result.LaunchFileTime > 0 && desktop != null && !ct.IsCancellationRequested)
                await Task.Run(() => LaunchForeground.Activate(result.Pid, result.LaunchFileTime, desktop, ct, authorize))
                    .ConfigureAwait(false);
            if (launchMode.HasValue && IsBatchFile(exePath)) result.DispatchRoute = "隐藏 BAT";
            return result;
        }

        // Editor preflight runs inside LaunchGate. The legacy guard would clear a newly
        // appeared process without the editor's owner/PID checks, so never use it here.
        private static Task<Result> LaunchEditorBgiAsync(BgiEditorRuntime.Target target, string arguments, CancellationToken ct)
        {
            if (target.SessionId == SessionService.CurrentSessionId)
                return LaunchCoreAsync(target.SessionId, target.Exe, arguments, "", true, null, ct,
                    expectedOwnerSid: target.OwnerSid, authorize: Authorized);
            if (PrepareRoleBgi(target.SessionId, target.OwnerSid, target.Exe, arguments, "") is not { } request)
                return Task.FromResult(Result.Fail("无法核实目标窗口所在的 BetterGI 会话。"));
            bool Authorized()
            {
                if (ct.IsCancellationRequested) return false;
                try { target.RequireUnchanged(); return true; }
                catch (Exception ex) when (ex is EditorFault or IOException or UnauthorizedAccessException) { return false; }
            }
            return RunRoleBgiAsync(request, Authorized, ct, replaceExisting: false);
        }

        internal static async Task<Result> LaunchEditorDragonAsync(BgiEditorRuntime.Target target, string name)
        {
            await LaunchGate.WaitAsync().ConfigureAwait(false);
            try
            {
                target.RequireUnchanged();
                using var running = target.Inspect();
                if (running != null) return Result.Fail("BGI 已运行");
                using var config = target.OpenDragon(name);
                using var image = File.OpenRead(target.Exe);
                return await LaunchEditorBgiAsync(target, "--startOneDragon \"" + name + "\"", default).ConfigureAwait(false);
            }
            finally { LaunchGate.Release(); }
        }

        internal static async Task<Result> LaunchUpdatedBgiTaskAsync(BgiEditorRuntime.Target target,
            bool oneDragon, string name, BgiDragonContinuation? continuation, CancellationToken cancellationToken)
        {
            target.RequireUnchanged();
            using var editorLock = oneDragon ? target.Lock() : null;
            await LaunchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                target.RequireUnchanged();
                using var running = target.Inspect();
                if (running != null) return Result.Fail("BGI 已启动，已跳过任务恢复");
                using var image = File.OpenRead(target.Exe);
                if (continuation == null)
                {
                    using var config = target.OpenNamedUpdateTask(oneDragon, name);
                    string command = oneDragon ? "--startOneDragon" : "--startGroups";
                    return await LaunchEditorBgiAsync(target, command + " \"" + name + "\"", cancellationToken).ConfigureAwait(false);
                }
                if (!oneDragon || !BgiDragonContinuation.SupportsNativeResume(image, cancellationToken))
                    return Result.Fail("无法验证新版 BetterGI 支持一条龙原生续跑");

                string path;
                using (var config = target.OpenDragon(name)) path = config.Name;
                cancellationToken.ThrowIfCancellationRequested();
                return await continuation.LaunchOnceAsync(path,
                    () => LaunchEditorBgiAsync(target, "--startOneDragon \"" + name + "\"", cancellationToken),
                    result => result.Ok || result.Pid > 0, () =>
                {
                    target.RequireUnchanged();
                    using var current = target.Inspect();
                    return current == null;
                }).ConfigureAwait(false);
            }
            finally { LaunchGate.Release(); }
        }

        internal static async Task<bool> RollbackUnconsumedDragonAsync(BgiEditorRuntime.Target target,
            string name, BgiDragonContinuation continuation)
        {
            target.RequireUnchanged();
            using var editorLock = target.Lock();
            await LaunchGate.WaitAsync().ConfigureAwait(false);
            try
            {
                target.RequireUnchanged();
                string path;
                using (var config = target.OpenDragon(name)) path = config.Name;
                return RollbackDragonIfStopped(target, continuation, path);
            }
            finally { LaunchGate.Release(); }
        }

        private static bool RollbackDragonIfStopped(BgiEditorRuntime.Target target,
            BgiDragonContinuation continuation, string path)
        {
            target.RequireUnchanged();
            using var running = target.Inspect();
            return running == null && continuation.TryRollback(path);
        }

        internal static async Task<Result> LaunchBgiQueueHelperAsync(int sessionId, string ownerSid,
            string args, CancellationToken cancellationToken)
        {
            await LaunchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await LaunchCoreAsync(sessionId, ResolveSelfExe(), args, "", false, null,
                    cancellationToken, expectedOwnerSid: ownerSid).ConfigureAwait(false);
            }
            finally { LaunchGate.Release(); }
        }
#endif

        private static async Task<Result> LaunchCoreAsync(int sessionId, string exePath, string arguments,
            string workingDir, bool interactive, string? bootstrapExe, CancellationToken ct,
            Dictionary<string, string>? env = null, string expectedOwnerSid = "", Func<bool>? authorize = null,
            bool captureLaunchTime = false)
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            if (!IsElevated)
                return Result.Fail("需要管理员权限。请右键 SoulLink.exe →「以管理员身份运行」。");

            if (sessionId <= 0)
                return Result.Fail("无效的会话 ID：" + sessionId);

            exePath = (exePath ?? "").Trim().Trim('"');
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                return Result.Fail("目标程序不存在：" + exePath);
            if (IsBatchFile(exePath)) exePath = Path.GetFullPath(exePath);

#if !SOULLINK_BROKER
            LaunchForeground.DesktopSnapshot? bgiDesktop = null;
            if (string.Equals(Path.GetFileName(exePath), "BetterGI.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!interactive || sessionId != SessionService.CurrentSessionId ||
                    !SoulLink.Relay.BgiSessionLaunch.TryExecutable(exePath, out _) ||
                    SoulLink.Relay.SessionExplorer.Inspect(sessionId) is not { } binding || binding.OwnerSid != expectedOwnerSid)
                    return Result.Fail("无法核实 BetterGI 的目标交互桌面。");
                await App.PrepareRdpForBgiAsync(binding, authorize, ct).ConfigureAwait(false);
                if (authorize?.Invoke() == false || SoulLink.Relay.SessionExplorer.Inspect(sessionId) != binding)
                    return Result.Fail("目标 Windows 登录会话已变化。");
                bgiDesktop = LaunchForeground.CaptureDesktop(sessionId, expectedOwnerSid, out string diagnostic);
                if (bgiDesktop == null) return Result.Fail(diagnostic);
                captureLaunchTime = true;
            }
#endif

            // 1) 准备 job 文件
            string stamp = DateTime.Now.ToString("yyyyMMddHHmmssfff") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string dir = Path.Combine(AppIdentity.TempRoot, "jobs");
            Directory.CreateDirectory(dir);

            string jobPath = Path.Combine(dir, "job_" + stamp + ".json");
            string resultPath = Path.Combine(dir, "res_" + stamp + ".json");

            var job = new Job
            {
                SessionId = sessionId,
                ExePath = exePath,
                Arguments = arguments ?? "",
                WorkingDir = string.IsNullOrWhiteSpace(workingDir)
                    ? (Path.GetDirectoryName(exePath) ?? "")
                    : workingDir,
                Interactive = interactive,
                RequireElevated = true,
                ExpectedOwnerSid = expectedOwnerSid,
                ResultPath = resultPath,
                CaptureLaunchTime = captureLaunchTime,
                Env = env ?? new Dictionary<string, string>()
            };

            try
            {
                File.WriteAllText(jobPath,
                    JsonSerializer.Serialize(job, new JsonSerializerOptions { WriteIndented = false }),
                    new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                return Result.Fail("无法写入 job 文件：" + ex.Message);
            }

            // 2) 用一个一次性的计划任务把它拉成 SYSTEM
            string taskName = AppIdentity.TaskPrefix + Guid.NewGuid().ToString("N").Substring(0, 12);
            bool taskCreationAttempted = false;
            try
            {
                // /st 必须给一个"还没到"的时间，否则 schtasks 会拒绝排程。
                // 我们用 /run 手动触发，这个时间只是占位，取 10 分钟后最稳。
                string st = DateTime.Now.AddMinutes(10).ToString("HH:mm");
                string bootCmd;
                try { bootCmd = BuildBootstrapCmd(jobPath, bootstrapExe); }
                catch (Exception ex) { return Result.Fail(ex.Message); }

                ct.ThrowIfCancellationRequested();
                taskCreationAttempted = true;
                var (createOk, createMsg) = await RunToolAsync("schtasks.exe",
                    "/create /tn " + Q(taskName) + " /tr " + Q(bootCmd) +
                    " /sc once /st " + st + " /ru SYSTEM /rl HIGHEST /f", 30000, CancellationToken.None).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                if (!createOk)
                {
                    TryDelete(resultPath);
                    TryDelete(jobPath);
                    return Result.Fail("创建 SYSTEM 计划任务失败：" + Shorten(createMsg));
                }
                if (authorize?.Invoke() == false) return Result.Fail("快捷动作的执行权限已变更。");
                ct.ThrowIfCancellationRequested();
                var (runOk, runMsg) = await RunToolAsync("schtasks.exe",
                    "/run /tn " + Q(taskName), 15000, ct).ConfigureAwait(false);
                if (!runOk)
                {
                    return Result.Fail("启动 SYSTEM 计划任务失败：" + Shorten(runMsg));
                }

                // 3) 等引导进程写回结果
                var deadline = DateTime.UtcNow.AddSeconds(45);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(120, ct).ConfigureAwait(false);
                    if (!File.Exists(resultPath)) continue;

                    Job? res = null;
                    try
                    {
                        // 引导进程可能还在写，读失败就下一轮再试
                        string json = File.ReadAllText(resultPath, Encoding.UTF8);
                        res = JsonSerializer.Deserialize<Job>(json);
                    }
                    catch { continue; }

                    if (res == null) continue;

                    // 约定：Arguments 字段回填 "OK|<pid>|说明"，ExePath 回填错误文本
                    string arg = res.Arguments ?? "";
                    if (arg.StartsWith("OK|", StringComparison.Ordinal))
                    {
                        var parts = arg.Split('|');
                        int pid = parts.Length > 1 && int.TryParse(parts[1], out int p) ? p : 0;
                        string note = parts.Length > 2 ? parts[2] : "";
                        bool ok = true;
                        bool? foreground = null;
#if !SOULLINK_BROKER
                        if (bgiDesktop != null)
                        {
                            ok = res.LaunchFileTime > 0 && await Task.Run(() => LaunchForeground.ActivateBgi(pid,
                                res.LaunchFileTime, bgiDesktop, ct, authorize)).ConfigureAwait(false);
                            foreground = ok;
                            note = ok ? SoulLink.Relay.SessionProgramLaunch.BgiForegroundSuccess
                                : SoulLink.Relay.SessionProgramLaunch.BgiForegroundFailure;
                            ApplicationLog.Write("BGI", $"SYSTEM 启动 PID {pid} · 前台确认 {ok}", sessionId.ToString());
                        }
#endif
                        sw.Stop();
                        return new Result { Ok = ok, Pid = pid, Message = note, ElapsedMs = sw.ElapsedMilliseconds,
                            LaunchFileTime = captureLaunchTime ? res.LaunchFileTime : 0, BgiForegroundConfirmed = foreground };
                    }

                    sw.Stop();
                    return new Result
                    {
                        Ok = false,
                        Message = string.IsNullOrWhiteSpace(res.ExePath) ? "SYSTEM 引导进程报告失败（无详情）" : res.ExePath,
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                }

                sw.Stop();
                return new Result
                {
                    Ok = false,
                    Message = "等待 SYSTEM 引导进程超时（45 秒）。可能是杀软拦截了计划任务，或 schtasks 被策略限制。",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
            finally
            {
                if (taskCreationAttempted)
                {
                    try
                    {
                        await RunToolAsync("schtasks.exe", "/delete /tn " + Q(taskName) + " /f", 10000, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch { }
                }
                TryDelete(resultPath);
                TryDelete(jobPath);
            }
        }

        /// <summary>引导命令行：无 UAC 清单的宿主 --system-run &lt;job 文件&gt;</summary>
        private static string BuildBootstrapCmd(string jobPath, string? bootstrapExe)
        {
            string self = !string.IsNullOrWhiteSpace(bootstrapExe)
                ? bootstrapExe!
                : ResolveSelfExe();

            if (string.IsNullOrEmpty(self) || !File.Exists(self))
                throw new InvalidOperationException("找不到 SoulLink.exe 本体，无法建立 SYSTEM 引导：" + self);

            // 引导进程就是本程序：它以 SYSTEM 身份运行，只需要 WTSQueryUserToken，
            // 不会触发 UAC。真正会被 740 拦住的是它随后用普通用户令牌启动的子进程，
            // 所以那个子进程必须使用不带管理员清单的代理本体（见 ProxyHost）。
            return Q(self) + " --system-run " + Q(jobPath);
        }

        /// <summary>
        /// 生成/复用不含 requireAdministrator 清单的引导宿主。
        /// 引导进程只做 WTSQueryUserToken + CreateProcessAsUser，本来就以 SYSTEM 运行，
        /// 不需要也不会触发 UAC。
        /// </summary>
        private static string EnsureBootstrapHost(string self)
        {
            try
            {
                string name = Path.GetFileNameWithoutExtension(self) + ".bootstraphost.exe";
                string dir = Path.Combine(AppIdentity.TempRoot, "boot");
                Directory.CreateDirectory(dir);
                string host = Path.Combine(dir, name);

                var src = new FileInfo(self);
                var dst = new FileInfo(host);
                if (dst.Exists && dst.Length == src.Length && dst.LastWriteTimeUtc >= src.LastWriteTimeUtc)
                    return host;

                // 换掉嵌入清单：把 requestedExecutionLevel 改成 asInvoker。
                string manifestPath = Path.Combine(dir, "bootstraphost.manifest");
                File.WriteAllText(manifestPath, BootstrapManifest, new UTF8Encoding(false));

                if (dst.Exists) { try { dst.IsReadOnly = false; dst.Delete(); } catch { } }

                string mt = FindMtExe();
                if (mt.Length > 0)
                {
                    var psi = new ProcessStartInfo(mt,
                        "-nologo -manifest " + Q(manifestPath) + " -outputresource:" + Q(host) + ";#1 " + Q(self))
                    { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                    using var p = Process.Start(psi);
                    p?.StandardOutput.ReadToEnd();
                    p?.StandardError.ReadToEnd();
                    p?.WaitForExit(30000);
                }

                if (!File.Exists(host) || new FileInfo(host).Length != src.Length)
                {
                    File.Copy(self, host, true);
                    // 没有 mt.exe 时直接改 PE 内嵌清单；失败则不能用作 SYSTEM 引导（会 740）。
                    if (!ManifestPatcher.MakeAsInvoker(host)) throw new InvalidOperationException("引导宿主清单改写失败");
                }
                return host;
            }
            catch
            {
                return self;
            }
        }

        private static string FindMtExe()
        {
            try
            {
                // Windows SDK 的 mt.exe 不一定装了；找不到就退回复制（复制后仍是原清单）
                string[] roots =
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10", "bin"),
                };
                foreach (var root in roots)
                {
                    if (!Directory.Exists(root)) continue;
                    var hit = Directory.GetFiles(root, "mt.exe", SearchOption.AllDirectories)
                        .OrderByDescending(f => f).FirstOrDefault();
                    if (!string.IsNullOrEmpty(hit) && File.Exists(hit)) return hit;
                }
            }
            catch { }
            return "";
        }

        private static readonly string BootstrapManifest = string.Join(Environment.NewLine, new[]
        {
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
            "<assembly manifestVersion=\"1.0\" xmlns=\"urn:schemas-microsoft-com:asm.v1\">",
            "  <assemblyIdentity version=\"1.0.0.0\" name=\"SoulLink.bootstrap\" />",
            "  <trustInfo xmlns=\"urn:schemas-microsoft-com:asm.v2\">",
            "    <security>",
            "      <requestedPrivileges xmlns=\"urn:schemas-microsoft-com:asm.v3\">",
            "        <requestedExecutionLevel level=\"asInvoker\" uiAccess=\"false\" />",
            "      </requestedPrivileges>",
            "    </security>",
            "  </trustInfo>",
            "</assembly>"
        });

        /// <summary>
        /// 定位自身 exe：优先当前进程。
        /// ★ 不能只认 "SoulLink" 前缀：挂机验证版叫 SoulLink-Stable.exe，
        ///   写死前缀会退回错误的 exe，导致 SYSTEM 引导进程身份错乱。
        /// </summary>
        public static string ResolveSelfExe()
        {
            string path = Environment.ProcessPath ?? "";
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                string file = Path.GetFileNameWithoutExtension(path);
                // 认当前身份名，也兼容任何 SoulLink* 变体
                if (string.Equals(file, AppIdentity.Name, StringComparison.OrdinalIgnoreCase) ||
                    file.StartsWith("SoulLink", StringComparison.OrdinalIgnoreCase))
                    return path;
            }

            // 被别的宿主（测试程序）调用时，退回当前身份对应的产物位置
            string baseDir = AppContext.BaseDirectory;
            string candidate = Path.Combine(baseDir, AppIdentity.Name + ".exe");
            if (File.Exists(candidate)) return candidate;

            try
            {
                var self = Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (File.Exists(self)) return self;
            }
            catch { }

            return path;
        }

        public static Result LaunchAdminAgentFromBroker(int sessionId, string pipeName, string nonce,
            Dictionary<string, string>? env = null) => LaunchAdminAgentFromBroker(sessionId, pipeName, nonce, env, null);

        internal static Result LaunchAdminAgentFromBroker(int sessionId, string pipeName, string nonce,
            Dictionary<string, string>? env, string? guardOwner)
        {
            string exe = BrokerInstall.ServiceExe, agent = BrokerInstall.AgentExe;
            if (!IsElevated || !BrokerInstall.IsFixedTestPath(ResolveSelfExe()) || !BrokerInstall.ValidAgent(exe, agent)) return Result.Fail("Broker 身份或固定代理路径无效");
            if (BrokerSecurity.InspectProcess(Environment.ProcessId).Sid != "S-1-5-18") return Result.Fail("Broker 不是 LocalSystem");

            // WTSQueryUserToken / SetTokenInformation(TokenSessionId) 都需要 SeTcbPrivilege，
            // 服务启动的 SYSTEM 令牌里这些特权默认是关闭的，这里显式打开再投送。
            EnablePrivileges();

            // ★ 必须把代理参数带全：--relay <管道> 决定代理连回哪条管道，
            //   --require-elevated + --deploy-nonce 决定代理是否做管理员/会话/桌面自检。
            //   以前这里没有带参数，代理就以宿主模式启动、根本不连管道，
            //   即使认证通过也只会"启动了但没连回来"。
            if (!BrokerProtocol.ValidPipeName(pipeName)) return Result.Fail("代理管道名不合法：" + pipeName);
            string arguments = "--relay " + pipeName + (guardOwner == null ? "" : " --guard-v1");
            if (!string.IsNullOrWhiteSpace(nonce)) arguments = BrokerArguments.AddElevated(arguments, nonce);

            var job = new Job
            {
                SessionId = sessionId,
                ExePath = agent,
                Arguments = arguments,
                ExpectedOwnerSid = guardOwner ?? "",
                RequireElevated = true,
                Nonce = nonce,
                WorkingDir = BrokerInstall.Root,
                Interactive = false,
                Env = env ?? new Dictionary<string, string>()
            };
            var r = LaunchAsUser(job); return new Result { Ok = r.ok, Pid = r.pid, Message = r.message };
        }

        /// <summary>Only the Broker's registered-agent endpoint calls this with an authenticated request.</summary>
        internal static BrokerProgramProtocol.Reply LaunchOrdinaryProgramFromBroker(BrokerProgramProtocol.Request request)
        {
            using var current = Process.GetCurrentProcess();
            if (current.SessionId != 0 || BrokerSecurity.InspectProcess(current.Id).Sid != BrokerSecurity.SystemSid
                || !BrokerInstall.IsFixedTestPath(ResolveSelfExe()) || !BrokerProgramProtocol.IsValidRequest(request)
                || request.Operation != BrokerProgramProtocol.StartCommand)
                return new(request.Id, BrokerProgramProtocol.Denied, "普通程序启动请求未经授权。");

            var elapsed = Stopwatch.StartNew();
            EnablePrivileges();
            if (!WTSQueryUserToken((uint)request.SessionId, out IntPtr token))
                return new(request.Id, BrokerProgramProtocol.Denied, "目标会话已注销或无法取得登录令牌。");
            IntPtr env = IntPtr.Zero, command = IntPtr.Zero, workDir = IntPtr.Zero, desktop = IntPtr.Zero;
            try
            {
                if (BrokerSecurity.ReadUserSid(token) != request.OwnerSid || request.OwnerSid == BrokerSecurity.SystemSid
                    || !GetTokenInformation(token, TokenSessionId, out int tokenSession, sizeof(int), out _)
                    || tokenSession != request.SessionId)
                    return new(request.Id, BrokerProgramProtocol.Denied, "目标会话的登录用户已变化。");
                if (BrokerSecurity.TokenElevation(token))
                    return new(request.Id, BrokerProgramProtocol.Legacy, "目标会话没有可用的未提权登录令牌。");
                if (!CreateEnvironmentBlock(out env, token, false))
                    return new(request.Id, BrokerProgramProtocol.Denied, "无法创建目标账号的环境。");

                var args = string.IsNullOrWhiteSpace(request.Arguments) ? "" : " " + request.Arguments.Trim();
                command = Marshal.StringToHGlobalUni(QuoteArg(request.ExePath) + args);
                workDir = Marshal.StringToHGlobalUni(Path.GetDirectoryName(request.ExePath));
                desktop = Marshal.StringToHGlobalUni(@"winsta0\default");
                var startup = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = desktop };

                // Resolve the image and working directory with the target user's file permissions.
                if (!ImpersonateLoggedOnUser(token))
                    return new(request.Id, BrokerProgramProtocol.Denied, "无法以目标用户访问程序文件。");
                PROCESS_INFORMATION process;
                int error = 0;
                try
                {
                    if (!CreateProcessAsUser(token, request.ExePath, command, IntPtr.Zero, IntPtr.Zero, false,
                        CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_CONSOLE, env, workDir, ref startup, out process))
                        error = Marshal.GetLastWin32Error();
                }
                finally
                {
                    if (!RevertToSelf()) Environment.FailFast("Broker could not revert target-user impersonation.");
                }
                if (error == 740)
                    return new(request.Id, BrokerProgramProtocol.Legacy, "目标程序要求提升权限。");
                if (error != 0)
                    return new(request.Id, BrokerProgramProtocol.Denied, "目标用户无法启动此程序（Windows " + error + "）。");
                if (process.dwProcessId <= 0)
                    return new(request.Id, BrokerProgramProtocol.Unknown, BrokerProgramProtocol.UnconfirmedMessage);

                CloseHandle(process.hThread);
                CloseHandle(process.hProcess);
                return new(request.Id, BrokerProgramProtocol.Launched, "已由 Broker 启动程序。", process.dwProcessId, elapsed.ElapsedMilliseconds);
            }
            finally
            {
                CloseHandle(token);
                if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
                if (command != IntPtr.Zero) Marshal.FreeHGlobal(command);
                if (workDir != IntPtr.Zero) Marshal.FreeHGlobal(workDir);
                if (desktop != IntPtr.Zero) Marshal.FreeHGlobal(desktop);
            }
        }

        /// <summary>
        /// 目标会话是否在线：返回 null 表示 Active 且用户匹配；否则返回可直接展示的失败原因。
        ///
        /// ★ 语义以 Windows 会话状态为准（WTSQuerySessionInformation）：
        ///   A2/A3 断开（Disc）时不应该投送——代理会落在没人看的桌面上。
        ///   查询本身失败时按“在线”处理，避免把平台差异当成离线而误拒。
        /// </summary>
        public static string? DescribeSessionOnline(int sessionId, string userName)
        {
            if (sessionId <= 0) return "无效的目标会话";
            string expected = SessionService.BareName(userName ?? "");
            int state = WtsSessionState(sessionId);
            string hookUser = WtsUserName(sessionId);
            string stateText = state switch
            {
                WTS_ACTIVE => "在线",
                WTS_CONNECTED => "已连接但未登录",
                WTS_IDLE => "空闲",
                3 => "正在连接",
                WTS_DISCONNECTED => "断开",
                5 => "正在初始化",
                6 => "正在注销",
                _ => "状态 " + state
            };

            if (state < 0)
            {
                // WTS 查询失败（少见）：退回 query user，不因为查询问题一刀切拒绝。
                var listed = SessionService.QueryAsync().GetAwaiter().GetResult().FirstOrDefault(s => s.Id == sessionId);
                if (listed == null) return "会话 " + sessionId + " 不存在或已注销，需要先登录该账号";
                if (string.Equals(listed.State, "Active", StringComparison.OrdinalIgnoreCase)) return null;
                return "会话 " + sessionId + " 当前不在线（" + listed.State + "），需要先连上才能投送";
            }
            if (state == WTS_DISCONNECTED) return "会话 " + sessionId + " 已断开（Disc），需要先用 RDP 连上才能投送";
            if (state != WTS_ACTIVE && state != WTS_CONNECTED) return "会话 " + sessionId + " 当前" + stateText + "，需要在线才能投送";
            if (hookUser.Length > 0 && expected.Length > 0
                && !string.Equals(SessionService.BareName(hookUser), expected, StringComparison.OrdinalIgnoreCase))
                return "会话 " + sessionId + " 当前登录用户是 " + hookUser + "，不是 " + expected;
            return null;
        }

        private const int WTS_ACTIVE = 0;
        private const int WTS_CONNECTED = 1;
        private const int WTS_IDLE = 2;
        private const int WTS_DISCONNECTED = 4;
        private const int WTS_INFO_STATE = 8;
        private const int WTS_INFO_USERNAME = 5;

        private static int WtsSessionState(int sessionId)
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTS_INFO_STATE, out buffer, out int bytes) || buffer == IntPtr.Zero)
                    return -1;
                return Marshal.ReadInt32(buffer);
            }
            catch { return -1; }
            finally { if (buffer != IntPtr.Zero) WTSFreeMemory(buffer); }
        }

        private static string WtsUserName(int sessionId)
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTS_INFO_USERNAME, out buffer, out int bytes) || buffer == IntPtr.Zero)
                    return "";
                return Marshal.PtrToStringUni(buffer) ?? "";
            }
            catch { return ""; }
            finally { if (buffer != IntPtr.Zero) WTSFreeMemory(buffer); }
        }

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);
        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr memory);

        // ── 引导进程（以 SYSTEM 运行） ───────────────────────────────────────

        /// <summary>
        /// 由计划任务以 SYSTEM 启动。此时代码运行在 SYSTEM 令牌下，
        /// WTSQueryUserToken 才合法，也才能 CreateProcessAsUser 到别人的会话。
        /// </summary>
        public static int RunBootstrap(string[] args)
        {
            // args[0] = --system-run, args[1] = job 文件
            if (args.Length < 2) return 2;

            string jobPath = args[1];
            Job? job = null;
            try
            {
                job = JsonSerializer.Deserialize<Job>(File.ReadAllText(jobPath, Encoding.UTF8));
            }
            catch (Exception ex)
            {
                // 读不到 job 就没法知道 ResultPath，只能写给附近一个固定名字，方便排查
                string fallback = Path.Combine(Path.GetDirectoryName(jobPath) ?? Path.GetTempPath(),
                    "res_" + Path.GetFileNameWithoutExtension(jobPath) + ".fail.json");
                WriteResult(fallback, "读取 job 失败：" + ex.Message, -1);
                return 3;
            }
            if (job == null) return 4;

            try
            {
                var (ok, pid, message) = LaunchAsUser(job);
                WriteResult(job.ResultPath, ok ? ("OK|" + pid + "|" + message) : message, pid,
                    ok ? job.LaunchFileTime : 0);
                return ok ? 0 : 5;
            }
            catch (Exception ex)
            {
                WriteResult(job.ResultPath, "SYSTEM 引导异常：" + ex.Message, -1);
                return 6;
            }
        }

        private static void WriteResult(string path, string payload, int pid, long launchFileTime = 0)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                // 复用 Job 结构传结果：Arguments = 状态串，ExePath = 错误文本
                var res = new Job();
                if (payload.StartsWith("OK|", StringComparison.Ordinal)) res.Arguments = payload;
                else res.ExePath = payload;
                res.SessionId = pid;
                res.LaunchFileTime = launchFileTime;

                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(res), new UTF8Encoding(false));
                try { File.Move(tmp, path, true); } catch { File.Copy(tmp, path, true); }
            }
            catch { }
        }

        /// <summary>
        /// 取该用户令牌的“提权副本”。
        /// · UAC 关闭：登录令牌本身已是完整管理员令牌，直接返回 0（沿用原令牌）。
        /// · UAC 开启：登录令牌是 TokenElevationTypeLimited，用 TokenLinkedToken 取管理员令牌。
        /// 取不到（例如该用户不是管理员）返回 0，调用方按标准令牌继续，不报错。
        /// </summary>
        private static IntPtr TryGetElevatedToken(IntPtr token)
        {
            try
            {
                int size = Marshal.SizeOf<int>();
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenElevationType, buf, size, out _))
                        return IntPtr.Zero;
                    int type = Marshal.ReadInt32(buf);
                    // TokenElevationTypeLimited=3 才查询 linked elevated token。
                    if (type != 3) return IntPtr.Zero;
                }
                finally { Marshal.FreeHGlobal(buf); }

                if (!GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenLinkedToken,
                        out IntPtr linked, IntPtr.Size, out _)) return IntPtr.Zero;
                return linked;
            }
            catch { return IntPtr.Zero; }
        }

        /// <summary>
        /// 在已有的 ENVIRONMENT_BLOCK 上追加/覆盖变量。
        /// 环境块格式：一串 "NAME=VALUE\0"，以双 \0 结尾。
        /// </summary>
        private static IntPtr MergeEnvironment(IntPtr src, Dictionary<string, string> extra)
        {
            var items = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (src != IntPtr.Zero)
                {
                    IntPtr p = src;
                    while (true)
                    {
                        string? s = Marshal.PtrToStringUni(p);
                        if (string.IsNullOrEmpty(s)) break;
                        int eq = s.IndexOf('=');
                        if (eq > 0) items[s.Substring(0, eq)] = s.Substring(eq + 1);
                        p = IntPtr.Add(p, (s.Length + 1) * 2);
                    }
                }
            }
            catch { }

            foreach (var kv in extra) items[kv.Key] = kv.Value;

            var sb = new System.Text.StringBuilder();
            foreach (var kv in items) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
            sb.Append('\0');

            // 转成 UTF-16 双零结尾的块
            string block = sb.ToString();
            IntPtr mem = Marshal.AllocHGlobal((block.Length + 1) * 2);
            var chars = block.ToCharArray();
            Marshal.Copy(chars, 0, mem, chars.Length);
            Marshal.WriteInt16(mem, chars.Length * 2, 0);

            if (src != IntPtr.Zero) { try { DestroyEnvironmentBlock(src); } catch { } }
            return mem;
        }

        /// <summary>核心：以目标会话用户身份创建进程。</summary>
        private static (bool ok, int pid, string message) LaunchAsUser(Job job)
        {
            IntPtr userToken = IntPtr.Zero;
            IntPtr primary = IntPtr.Zero;
            IntPtr env = IntPtr.Zero;
            IntPtr cmdLine = IntPtr.Zero;
            IntPtr workDir = IntPtr.Zero;
            IntPtr desktop = IntPtr.Zero;

            try
            {
                // ① 拿目标会话的用户令牌 —— 只有 SYSTEM 调用才会成功
                if (!WTSQueryUserToken((uint)job.SessionId, out userToken))
                {
                    int err = Marshal.GetLastWin32Error();
                    return (false, 0,
                        "WTSQueryUserToken 失败（错误 " + err + "）。会话 " + job.SessionId + " 可能没有已登录的用户。");
                }

                // ② 优先取“提权令牌”：UAC 开启时，登录令牌是标准令牌，
                //    它的 linked token 才是管理员令牌。这样即使 UAC 开着，
                //    启动的目标程序也能拿到管理员权限。
                // ★ 只有 UAC 开启时才有 linked token。EnableLUA=0 的机器上，
                //   会话令牌本身已是完整管理员令牌（ElevationTypeDefault），
                //   以前要求"必须拿到 linked token"会把每次投送都拒掉。
                //   现在改为：拿得到 linked token 就用它，拿不到就校验登录令牌本身；
                //   校验不通过仍然拒绝，管理员强制要求没有放宽。
                IntPtr elevated = TryGetElevatedToken(userToken);
                IntPtr source = elevated != IntPtr.Zero ? elevated : userToken;
                if (job.RequireElevated)
                {
                    var sourceInfo = BrokerSecurity.InspectToken(source);
                    if (!sourceInfo.Elevated || !sourceInfo.Administrator)
                    {
                        if (elevated != IntPtr.Zero) CloseHandle(elevated);
                        return (false, 0, "目标会话令牌不具备管理员权限（" + sourceInfo.User
                            + " elevated=" + sourceInfo.Elevated + " admin=" + sourceInfo.Administrator
                            + "）；已拒绝启动，未降级。");
                    }
                }

                if (!DuplicateTokenEx(source, TOKEN_ALL_ACCESS, IntPtr.Zero,
                        SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation, TOKEN_TYPE.TokenPrimary, out primary))
                {
                    int dupErr = Marshal.GetLastWin32Error();
                    if (elevated != IntPtr.Zero) CloseHandle(elevated);
                    return (false, 0, "DuplicateTokenEx 失败（错误 " + dupErr + "）。");
                }
                if (elevated != IntPtr.Zero) CloseHandle(elevated);
                if (job.RequireElevated)
                {
                    var primaryInfo = BrokerSecurity.InspectToken(primary);
                    if (job.ExpectedOwnerSid.Length > 0 && primaryInfo.Sid != job.ExpectedOwnerSid)
                        return (false, 0, "目标会话用户已改变");
                    if (!primaryInfo.Elevated || !primaryInfo.Administrator) return (false, 0, "目标程序令牌未通过管理员校验");
                }
                if (job.RequireElevated)
                {
                    int sid = job.SessionId;
                    if (!SetTokenInformation(primary, TokenSessionId, ref sid, sizeof(int))) return (false, 0, "无法固定目标会话");
                }

                // ③ 用户环境变量（不建的话会继承 SYSTEM 的 PATH / TEMP，程序可能找不到依赖）
                if (!CreateEnvironmentBlock(out env, primary, false)) return (false, 0, "无法创建用户环境");

                // ★ 3.2.8：把调用方指定的环境变量并进去（如录制回放目录）。
                //   CreateEnvironmentBlock 只给用户默认环境，需要额外追加。
                bool batch = IsBatchFile(job.ExePath);
                if (batch)
                {
                    // cmd expands the quoted variable once, including when the file name itself contains a percent sign.
                    job.Env["SOULLINK_BATCH_FILE"] = job.ExePath;
                }
                if (job.Env.Count > 0)
                {
                    try { env = MergeEnvironment(env, job.Env); }
                    catch when (!batch) { /* 代理会回退到自己推导路径 */ }
                }

                // ④ 组装命令行
                string? interpreter = batch ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : null;
                string args = string.IsNullOrWhiteSpace(job.Arguments) ? "" : " " + job.Arguments.Trim();
                string cmd = batch
                    ? QuoteArg(interpreter!) + " /d /v:off /s /c \"\"%SOULLINK_BATCH_FILE%\"" + args + "\""
                    : QuoteArg(job.ExePath) + args;

                cmdLine = Marshal.StringToHGlobalUni(cmd);
                if (!string.IsNullOrWhiteSpace(job.WorkingDir)) workDir = Marshal.StringToHGlobalUni(job.WorkingDir);
                desktop = Marshal.StringToHGlobalUni(@"winsta0\default");

                var si = new STARTUPINFO();
                si.cb = Marshal.SizeOf<STARTUPINFO>();
                // 交互式：让程序显示在目标用户桌面上；否则不给桌面
                si.lpDesktop = desktop;

                var flags = CREATE_UNICODE_ENVIRONMENT;
                // Hide the interpreter's console without setting SW_HIDE, which could also hide a GUI it starts.
                if (batch) flags |= CREATE_NO_WINDOW | CREATE_SUSPENDED;
                else if (job.Interactive) flags |= CREATE_NEW_CONSOLE;

                bool ok = CreateProcessAsUser(primary,
                    interpreter, cmdLine,
                    IntPtr.Zero, IntPtr.Zero,
                    false,
                    flags,
                    env,
                    workDir,
                    ref si,
                    out PROCESS_INFORMATION pi);

                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    string hint = err switch
                    {
                        1314 => "（1314 = 缺少权限，说明当前不是真 SYSTEM）",
                        5 => "（拒绝访问）",
                        2 => "（找不到文件）",
                        267 => "（目标路径无效）",
                        _ => ""
                    };
                    return (false, 0, "CreateProcessAsUser 失败，错误 " + err + hint);
                }

                int newPid = pi.dwProcessId;
                try
                {
                    if (job.RequireElevated)
                    {
                        try
                        {
                            var target = BrokerSecurity.InspectProcess(newPid);
                            if (target.SessionId != job.SessionId || !target.Elevated || !target.Administrator ||
                                job.ExpectedOwnerSid.Length > 0 && target.Sid != job.ExpectedOwnerSid)
                            {
                                TerminateProcess(pi.hProcess, 5);
                                return (false, newPid, "目标程序未通过管理员、会话或身份校验，已终止。");
                            }
                        }
                        catch (Exception ex)
                        {
                            TerminateProcess(pi.hProcess, 5);
                            return (false, newPid, "目标程序身份校验失败，已终止：" + ex.Message);
                        }
                    }
                    if (job.CaptureLaunchTime && job.Interactive && job.RequireElevated && !batch &&
                        GetProcessTimes(pi.hProcess, out long launchFileTime, out _, out _, out _))
                        job.LaunchFileTime = launchFileTime;
                    // 短脚本可能立即退出，先完成进程身份校验再运行。
                    if (batch && ResumeThread(pi.hThread) == uint.MaxValue)
                    {
                        int error = Marshal.GetLastWin32Error();
                        TerminateProcess(pi.hProcess, 5);
                        return (false, newPid, "无法运行批处理文件，错误 " + error);
                    }
                }
                finally
                {
                    CloseHandle(pi.hThread);
                    CloseHandle(pi.hProcess);
                }

                // ⑤ 复核落点：进程真的在目标会话里吗？
                try
                {
                    using var p = Process.GetProcessById(newPid);
                    if (p.SessionId != job.SessionId)
                    {
                        return (true, newPid,
                            "已启动 PID " + newPid + "，但落点是会话 " + p.SessionId +
                            "，不是目标会话 " + job.SessionId);
                    }
                    return (true, newPid, "已投送到会话 " + job.SessionId + "，PID " + newPid);
                }
                catch
                {
                    return (true, newPid, "已投送 PID " + newPid);
                }
            }
            finally
            {
                if (userToken != IntPtr.Zero) CloseHandle(userToken);
                if (primary != IntPtr.Zero) CloseHandle(primary);
                if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
                if (cmdLine != IntPtr.Zero) Marshal.FreeHGlobal(cmdLine);
                if (workDir != IntPtr.Zero) Marshal.FreeHGlobal(workDir);
                if (desktop != IntPtr.Zero) Marshal.FreeHGlobal(desktop);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);

        // ── 结束进程（管理员 + SeDebugPrivilege 即可跨会话） ─────────────────

        public static (bool ok, string message) Kill(int pid)
        {
            EnablePrivileges();
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill(true);
                p.WaitForExit(5000);
                return (true, "已结束 PID " + pid + "（会话 " + p.SessionId + "）");
            }
            catch (ArgumentException)
            {
                return (false, "进程 " + pid + " 不存在");
            }
            catch (Exception ex)
            {
                return (false, "结束 PID " + pid + " 失败：" + ex.Message);
            }
        }

        // ── 小工具 ───────────────────────────────────────────────────────────

        private static async Task<(bool ok, string message)> RunToolAsync(string exe, string args, int timeoutMs,
            CancellationToken ct)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = ConsoleEncoding(),
                    StandardErrorEncoding = ConsoleEncoding()
                };
                using var p = new Process { StartInfo = psi };
                p.Start();
                var outTask = p.StandardOutput.ReadToEndAsync(ct);
                var errTask = p.StandardError.ReadToEndAsync(ct);
                var waitTask = p.WaitForExitAsync(ct);
                var done = await Task.WhenAny(waitTask, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
                if (done != waitTask)
                {
                    try { p.Kill(true); } catch { }
                    return (false, "执行超时：" + exe);
                }
                string o = (await outTask.ConfigureAwait(false)).Trim();
                string e = (await errTask.ConfigureAwait(false)).Trim();
                bool ok = p.ExitCode == 0;
                return (ok, string.IsNullOrWhiteSpace(e) ? o : (o + " " + e).Trim());
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// 控制台工具（query user / tasklist 等）的输出编码。
        ///
        /// ★ 必须用**系统 ANSI/OEM 代码页**解码，不能用 Encoding.Default：
        ///   .NET Core 里 Encoding.Default 恒为 UTF-8，而中文系统的 query user
        ///   输出是 GBK(936)。实测错配后状态字段变成乱码（“运行中” → “������”），
        ///   NormalizeState 无法识别 → 所有会话被丢弃 → 会话号变成 0
        ///   → 注入代理投送失败「无效的会话 ID：0」（用户实测）。
        ///
        /// 取值顺序：GetACP（ANSI 代码页，最可靠）→ OEMCodePage → 936 兜底。
        /// </summary>
        public static System.Text.Encoding ConsoleEncoding()
        {
            try { System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance); }
            catch { }

            foreach (int cp in new[] { GetACP(), 936 })
            {
                try
                {
                    if (cp <= 0) continue;
                    // 只接受 ANSI/OEM 代码页（936/1252/932...），排除 65001
                    if (cp == 65001) continue;
                    return System.Text.Encoding.GetEncoding(cp);
                }
                catch { }
            }
            try { return System.Text.Encoding.GetEncoding(936); } catch { }
            return System.Text.Encoding.UTF8;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern int GetACP();

        private static string Q(string s) => "\"" + (s ?? "").Replace("\"", "\\\"") + "\"";

        private static string QuoteArg(string s) => "\"" + (s ?? "").Trim('"') + "\"";

        internal static bool IsBatchFile(string? path)
        {
            string? extension = Path.GetExtension(path?.Trim().Trim('"'));
            return string.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".cmd", StringComparison.OrdinalIgnoreCase);
        }

        private static string Shorten(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "（无输出）";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > 260 ? s.Substring(0, 260) + "…" : s;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        // ── Win32 ────────────────────────────────────────────────────────────

        private const uint TOKEN_QUERY = 0x0008;
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_ALL_ACCESS = 0xF01FF;
        private const uint SE_PRIVILEGE_ENABLED = 0x0002;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x0400;
        private const uint CREATE_NEW_CONSOLE = 0x0010;
        private const uint CREATE_SUSPENDED = 0x0004;
        private const uint CREATE_NO_WINDOW = 0x08000000;

        private enum SECURITY_IMPERSONATION_LEVEL { SecurityAnonymous, SecurityIdentification, SecurityImpersonation, SecurityDelegation }
        private enum TOKEN_TYPE { TokenPrimary = 1, TokenImpersonation = 2 }
        private enum TOKEN_INFORMATION_CLASS { TokenElevation = 20, TokenElevationType = 18, TokenLinkedToken = 19 }
        private const TOKEN_INFORMATION_CLASS TokenSessionId = (TOKEN_INFORMATION_CLASS)12;

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, TOKEN_INFORMATION_CLASS cls, out IntPtr info, int len, out int ret);

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_ELEVATION { public int TokenIsElevated; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public string lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr hProcess, uint access, out IntPtr hToken);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool LookupPrivilegeValue(string? system, string name, out LUID luid);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr hToken, bool disableAll, ref TOKEN_PRIVILEGES newState,
            int bufferLength, IntPtr prevState, IntPtr returnLength);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr hToken, TOKEN_INFORMATION_CLASS cls, IntPtr info,
            int length, out int retLength);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(IntPtr hExisting, uint access, IntPtr attrs,
            SECURITY_IMPERSONATION_LEVEL level, TOKEN_TYPE type, out IntPtr phNewToken);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessAsUser(IntPtr hToken, string? appName, IntPtr cmdLine,
            IntPtr procAttrs, IntPtr threadAttrs, bool inherit, uint flags, IntPtr env, IntPtr currentDir,
            ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool DestroyEnvironmentBlock(IntPtr env);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetTokenInformation(IntPtr token, TOKEN_INFORMATION_CLASS cls, ref int value, int length);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, TOKEN_INFORMATION_CLASS cls, out int info, int size, out int returned);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool ImpersonateLoggedOnUser(IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool RevertToSelf();
        [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);
    }
}
