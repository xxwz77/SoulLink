using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.IO.Pipes;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using SoulLink.Models;

namespace SoulLink.Services
{
    /// <summary>
    /// 宿主侧的注入客户端。
    ///
    /// 链路：SYSTEM 计划任务把 SoulLink.exe --relay 投进目标会话 → 代理连回本机命名管道 →
    /// 宿主发 JSON 指令（move / moverel / click / wheel / windows…）→ 代理在**目标会话内部**
    /// 调 mouse_event / SetCursorPos。
    ///
    /// 为什么不能在宿主直接 injection：输入队列按会话隔离，跨会话的合成输入不会落到目标桌面。
    /// </summary>
    public sealed partial class RelayClient : IDisposable
    {
        private NamedPipeServerStream? _pipe;
        private NamedPipeServerStream? _eventPipe;
        private StreamReader? _reader;
        private StreamWriter? _writer;
        private readonly object _sync = new object();
        private readonly Channel<RelayRequest> _requests = Channel.CreateBounded<RelayRequest>(
            new BoundedChannelOptions(256)
            {
                SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait
            });
        private Task? _sender;
        private readonly struct RelayRequest
        {
            public RelayRequest(object payload, TaskCompletionSource<RelayResponse?> completion, int timeoutMs,
                bool noReply = false, CancellationToken cancellationToken = default, Func<bool>? authorize = null)
            {
                Payload = payload; Completion = completion; TimeoutMs = timeoutMs; NoReply = noReply;
                CancellationToken = cancellationToken;
                Authorize = authorize;
            }
            public object Payload { get; }
            public TaskCompletionSource<RelayResponse?> Completion { get; }
            public int TimeoutMs { get; }
            public bool NoReply { get; }
            public CancellationToken CancellationToken { get; }
            public Func<bool>? Authorize { get; }
        }
        private CancellationTokenSource? _cts;
        private volatile bool _disposed;
        private static long _nextRegistrationGeneration;
        internal long RegistrationGeneration { get; } = Interlocked.Increment(ref _nextRegistrationGeneration);
        private readonly SemaphoreSlim _remoteControlUpdate = new(1, 1);
        private int _remoteControlRevision;

        public string PipeName { get; }
        public int SessionId { get; }
        public string UserName { get; }
        public string? AccountId { get; private set; }
        public bool IsConnected { get; private set; }
        public string AgentInfo { get; private set; } = "";
        public int AgentPid { get; private set; }
        public bool BrokerBacked { get; private set; }
        private bool _guarded;
        private long _guardLogin;
        private string _guardSid = "";

        private Task<BrokerProtocol.Response> RetireGuardAsync() => BrokerProtocol.SendAsync(new()
        {
            Command = "unguard", SessionId = SessionId, LogonTime = _guardLogin,
            OwnerSid = _guardSid, Nonce = DeploymentNonce
        }, 4000);
        internal AgentDeliveryMode? DeliveryMode { get; private set; }
        internal string? DeliveryOwnerSid { get; private set; }
        internal long DeliverySessionLogon => DeliveryMode == AgentDeliveryMode.Manual ? _manualDeliveryLogon : _agentSessionLogon;
        private int _manualDeliveryPeer;
        private long _manualDeliveryLogon;
        private DateTime _manualDeliveryStartedUtc;
        private volatile bool _commandHandshakeComplete;
        internal Version? RunningAgentVersion { get; private set; }
        internal bool RetiringForEngineUpdate { get; private set; }
        internal Func<RelayClient, Task<bool>>? RestoreAfterEngineUpdate { get; set; }
        private DateTime _agentStartedUtc;
        private long _agentSessionLogon;
        internal long AgentSessionLogon => _agentSessionLogon;
        private bool _brokerProgramSupported;
        internal bool SoftwareLookSupported { get; private set; }
        internal bool BgiSessionLaunchSupported { get; private set; }
        internal bool BgiSessionRunAsAdminSupported { get; private set; }
        internal bool RemoteMaskSupported { get; private set; }
        internal bool SupportsStillCapture { get; private set; }
        private bool _supportsRecordingJobs;
        public string DeploymentNonce { get; private set; } = "";
        public int ScreenWidth { get; private set; }
        public int ScreenHeight { get; private set; }

        /// <summary>收到代理连接 / 断开</summary>
        public event Action<RelayClient, bool>? StateChanged;
        public event Action<RelayClient, string>? HotkeyPressed;

        public RelayClient(string userName, int sessionId, string? accountId = null)
        {
            UserName = userName;
            SessionId = sessionId;
            AccountId = accountId;
            // 管道名带随机后缀，避免多实例 / 多会话串线
            PipeName = AppIdentity.RelayPipePrefix + sessionId + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        // ── 投送 ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 用 SYSTEM 通道把代理投进目标会话并等待它连回来。
        /// 免安装：schtasks 建的一次性任务用完即删，不留服务、不留残留。
        /// </summary>
        /// <summary>
        /// 结束指定会话里遗留的注入代理进程（--relay）。
        ///
        /// ★ 为什么需要：同一会话若存在两个代理，它们会用各自的管道争用同一个桌面输入，
        ///   表现为"切到该账号后操作异常/无法自由视角"（实测会话 4 出现过两个）。
        ///   投送前先清掉旧的，保证一个会话只有一个代理。
        ///
        /// 只结束命令行里带 "--relay" 且管道名包含该会话号的进程，
        /// 不会碰主程序，也不会碰其它版本的代理（管道名带身份前缀）。
        /// </summary>
        public static int KillOrphanAgents(int sessionId) => 0;   // 见下方说明：不做命令行匹配

        /// <summary>
        /// 所有仍在线的注入通道（按会话号索引）。
        /// RdpConsole 每次投送成功会登记，断开时移除。
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, RelayClient>
            LiveRegistry = new System.Collections.Concurrent.ConcurrentDictionary<int, RelayClient>();

        private readonly record struct DeliveryBinding(int SessionId, string UserName, string? AccountId, long Generation = 0)
        {
            internal string HistoryKey => AccountId is { Length: > 0 }
                ? "id:" + AccountId : "user:" + SessionService.BareName(UserName);

            internal bool Matches(Account account, int sessionId)
                => SessionId == sessionId
                   && string.Equals(SessionService.BareName(UserName), SessionService.BareName(account.UserName),
                       StringComparison.OrdinalIgnoreCase)
                   && (string.IsNullOrEmpty(AccountId) || string.Equals(AccountId, account.Id, StringComparison.Ordinal));
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeliveryBinding> LatestDelivery
            = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>登记一个在线通道（由 RdpConsole 在投送成功后调用）。</summary>
        public static void Register(int sessionId, RelayClient relay)
            => TryRegister(sessionId, relay);

        internal static bool TryRegister(int sessionId, RelayClient relay)
        {
            if (sessionId <= 0 || relay == null || relay.SessionId != sessionId ||
                !relay.IsConnected || relay._disposed || !relay._commandHandshakeComplete
                || relay.DeliveryMode != App.Config.Settings.DeliveryMode) return false;
            var selected = LiveRegistry.AddOrUpdate(sessionId, relay, (_, existing) =>
                existing.RegistrationGeneration > relay.RegistrationGeneration && existing.IsConnected && !existing._disposed
                    ? existing : relay);
            if (!ReferenceEquals(selected, relay)) return false;
            var binding = new DeliveryBinding(relay.SessionId, relay.UserName, relay.AccountId, relay.RegistrationGeneration);
            LatestDelivery.AddOrUpdate(binding.HistoryKey, binding, (_, previous) =>
                previous.Generation > binding.Generation ? previous : binding);
            AgentDeliveryChannels.Registered(relay);
            if (relay._disposed || !relay.IsConnected || relay.DeliveryMode != App.Config.Settings.DeliveryMode)
            {
                Unregister(sessionId, relay);
                return false;
            }
            _ = relay.UpdateRemoteControlAsync();
            return true;
        }

        /// <summary>注销通道（断开时调用）。</summary>
        public static void Unregister(int sessionId, RelayClient relay)
        {
            if (LiveRegistry.TryRemove(new KeyValuePair<int, RelayClient>(sessionId, relay)))
                AgentSync.RequestRecheck("代理命令通道已断开");
        }

        internal static ICollection<RelayClient> ReadRegistered() => LiveRegistry.Values;

        /// <summary>
        /// 当前本进程里**仍然连着**的通道所在会话号。
        ///
        /// ★ 这是替代「枚举命名管道」的正确做法：
        ///   投送成功时会 Register()、断开时 Unregister()，
        ///   所以这里 O(会话数) 就能拿到答案，不需要遍历系统全部管道。
        ///   实测系统管道数可达 3.5 万，枚举一次要 6.5 秒，
        ///   而本方法耗时约 0。
        ///
        /// ★ 局限：只看本进程。别的 SoulLink 实例（如挂机版）投送的通道
        ///   不在这里 —— 用户明确表示不需要跨版本显示。
        /// </summary>
        public static HashSet<int> GetLiveSessions()
        {
            var set = new HashSet<int>();
            try
            {
                foreach (var kv in LiveRegistry)
                {
                    try
                    {
                        if (kv.Value != null && kv.Value.IsConnected && kv.Key > 0)
                            set.Add(kv.Key);
                    }
                    catch { }
                }
            }
            catch { }
            return set;
        }

        /// <summary>按会话号找在线通道；没有或已断开则返回 null。</summary>
        public static RelayClient? FindBySession(int sessionId)
        {
            if (LiveRegistry.TryGetValue(sessionId, out var r) && r.IsConnected) return r;
            return null;
        }

        /// <summary>
        /// 这条通道此刻是否**真的可用**：IsConnected 且（若记录到 Broker 投送的 AgentPid）代理进程仍存活。
        ///
        /// ★ 2026-11-24 P0-A/P0-B（用户报「界面一片绿，啥也用不了」）：
        ///   IsConnected 是标志位，代理进程被外部杀死后，宿主管道读到断开才翻成 false，
        ///   中间有一拍窗口里标志仍为 true。这里把「进程还活着」也纳入判据，
        ///   与 AgentSync.Inspect 的通道闸门共用，杜绝界面假绿。
        ///   · AgentPid <= 0（手动代理没有 Broker 投送的 PID）→ 只信 IsConnected。
        ///   · 进程对象读不到（已退出/权限）→ 判死。
        /// </summary>
        public bool IsLiveNow()
        {
            if (!IsConnected) return false;
            int pid = AgentPid;
            if (pid <= 0) return true;   // 手动代理：无 PID 可查，只信 IsConnected
            try
            {
                return BgiProcessProbe.IsLiveInSession(pid, SessionId);
            }
            catch { return false; }
        }

        internal static RelayClient? ReadyFor(Account account, int sessionId)
        {
            var relay = FindLiveForAccount(account, sessionId, out _);
            if (relay == null || relay.RetiringForEngineUpdate || !relay.IsDeliveryCommandAvailable()) return null;
            var login = RdpSessionOperation.Inspect(sessionId, requireActualDisconnectedState: true);
            var binding = new AgentReadiness.Binding(relay.DeliveryMode, relay.AccountId, relay.SessionId,
                relay.DeliveryOwnerSid, relay.DeliverySessionLogon);
            return login is { State: "Active" or "Disc" } &&
                binding.Matches(new(App.Config.Settings.DeliveryMode, account.Id, login.Id, login.OwnerSid, login.LogonTime)) &&
                ReferenceEquals(relay, FindLiveBySession(sessionId)) ? relay : null;
        }

        internal bool IsDeliveryCommandAvailable()
        {
            int pid = DeliveryMode == AgentDeliveryMode.Manual ? _manualDeliveryPeer : AgentPid;
            var started = DeliveryMode == AgentDeliveryMode.Manual ? _manualDeliveryStartedUtc : _agentStartedUtc;
            if (!_commandHandshakeComplete || _disposed || !IsConnected ||
                _pipe is not { IsConnected: true } pipe || pid <= 0)
                return false;
            try
            {
                if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) || peer != pid)
                    return false;
                // IsConnected and the cached peer PID can both survive an idle client closing.
                // Inspect the existing asynchronous handle without reading or sending a command.
                if (!PeekNamedPipe(pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero))
                    return false;
                return BgiProcessProbe.IsLiveInSession(pid, SessionId, started.Ticks);
            }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5)
            {
                // The verified command pipe and login still identify the peer if this process lacks
                // permission to read extra process details.
                return !_disposed && IsConnected && pipe.IsConnected;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException
                or IOException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        /// <summary>按会话取「真的活着」的通道；没有或已死则返回 null。</summary>
        public static RelayClient? FindLiveBySession(int sessionId)
        {
            if (LiveRegistry.TryGetValue(sessionId, out var r) && r.IsLiveNow()) return r;
            return null;
        }

        internal static RelayClient? FindLiveForAccount(Account account, int sessionId, out bool delivered)
        {
            delivered = false;
            if (sessionId <= 0 || (account.SessionId != 0 && account.SessionId != sessionId)) return null;
            string expectedUser = SessionService.BareName(account.UserName);
            if (expectedUser.Length == 0) return null;
            var relay = FindLiveBySession(sessionId);
            if (relay != null && !new DeliveryBinding(relay.SessionId, relay.UserName, relay.AccountId).Matches(account, sessionId))
                relay = null;
            bool wasDelivered = relay != null ||
                (LatestDelivery.TryGetValue("id:" + account.Id, out var history) && history.Matches(account, sessionId)) ||
                (LatestDelivery.TryGetValue("user:" + expectedUser, out history) && history.Matches(account, sessionId));
            if (!wasDelivered) return null;
            var (user, domain) = WtsSessionQuery.AccountForSession(sessionId);
            int slash = account.UserName.LastIndexOf('\\');
            string expectedDomain = slash > 0 ? account.UserName[..slash] : Environment.MachineName;
            if (!string.Equals(user, expectedUser, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(domain, expectedDomain, StringComparison.OrdinalIgnoreCase)) return null;
            delivered = true;
            return relay;
        }

        /// <summary>本进程里「真的活着」的通道数（IsConnected + AgentPid 存活）。</summary>
        public static int CountLiveChannels()
        {
            int n = 0;
            try
            {
                foreach (var kv in LiveRegistry)
                {
                    try { if (kv.Value != null && kv.Value.IsLiveNow() && kv.Key > 0) n++; }
                    catch { }
                }
            }
            catch { }
            return n;
        }

        internal static List<RelayClient> ManagedRelays(bool brokerBacked)
        {
            var result = new List<RelayClient>();
            foreach (var relay in LiveRegistry.Values)
                if (relay.BrokerBacked == brokerBacked && relay.RestoreAfterEngineUpdate != null && relay.IsLiveNow()
                    && App.Config.Accounts.Find(account => account.Id == relay.AccountId) is { } account
                    && AccountScope.IsAllowed(account, App.Config))
                    result.Add(relay);
            return result;
        }

        internal async Task<bool> RetireForEngineUpdateAsync()
        {
            bool StillOwned()
            {
                if (_agentStartedUtc == default || _agentSessionLogon == 0 || RestoreAfterEngineUpdate == null
                    || AccountId is not { Length: > 0 } id || !IsLiveNow()
                    || ManualAgentMode.Enabled
                    || App.Config.Settings.UseBrokerChannel != BrokerBacked
                    || WtsSessionQuery.ReadIdentity(SessionId)?.LogonTime != _agentSessionLogon)
                    return false;
                var account = App.Config.Accounts.Find(candidate => candidate.Id == id);
                if (account == null || !AccountScope.IsAllowed(account, App.Config)
                    || !ReferenceEquals(FindLiveForAccount(account, SessionId, out _), this))
                    return false;
                var (user, domain) = WtsSessionQuery.AccountForSession(SessionId);
                try
                {
                    var sid = (System.Security.Principal.SecurityIdentifier)new System.Security.Principal.NTAccount(domain, user)
                        .Translate(typeof(System.Security.Principal.SecurityIdentifier));
                    return MatchesFileDropPeer(sid, out _);
                }
                catch { return false; }
            }

            try
            {
                if (!StillOwned()) return false;
                using var process = Process.GetProcessById(AgentPid);
                if (process.StartTime.ToUniversalTime() != _agentStartedUtc) return false;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                RetiringForEngineUpdate = true;
                if (_guarded)
                {
                    var retired = await RetireGuardAsync().ConfigureAwait(false);
                    if (!retired.Ok) return false;
                    _pipe?.Dispose();
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    return true;
                }
                var exit = await SendAsync(new { Cmd = "exit" }, 3000, timeout.Token, StillOwned).ConfigureAwait(false);
                if (exit?.Ok != true && !process.HasExited) return false;
                // Older agents acknowledge exit and only leave the loop when this authenticated pipe closes.
                if (!process.HasExited) _pipe?.Dispose();
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (IsLiveNow()) RetiringForEngineUpdate = false;
            }
        }

        internal bool RetiredAgentHasExited()
        {
            try
            {
                using var process = Process.GetProcessById(AgentPid);
                return process.HasExited || process.StartTime.ToUniversalTime() != _agentStartedUtc;
            }
            catch (ArgumentException) { return true; }
            catch { return false; }
        }

        /// <summary>
        /// 取进程命令行。用 wmic/powershell 都不稳，这里改用 .NET 自带的方式：
        /// 通过 Process 的 MainModule 只能拿到路径，拿不到参数；
        /// 因此改为从进程名 + 管道名前缀判断，不依赖命令行。
        /// </summary>
        private static int KillAgentsByPipePrefix(string prefix)
        {
            // 由调用方按管道前缀匹配；此处保留占位，实际匹配在 KillOrphanAgents 内完成。
            return 0;
        }

        /// <summary>
        /// 投送注入代理到目标会话。
        /// ★ 不需要密码：走 SYSTEM 计划任务 → WTSQueryUserToken → CreateProcessAsUser，
        ///   由系统直接在该会话的桌面上拉起进程，全程不涉及账号凭据。
        /// </summary>
        public async Task<(bool ok, string message)> DeployAsync(Account account, int timeoutMs = 20000)
        {
            AccountId = account.Id;
            bool useBroker = App.Config.Settings.UseBrokerChannel;
            var mode = useBroker ? AgentDeliveryMode.WindowsService : AgentDeliveryMode.SystemTask;
            var target = ModuleMessaging.RdpTarget.From(account);
            var revision = ManualAgentMode.LocalDeliveryRevision;
            bool CanDeploy() => !RdpSessionOperation.IsDesktopExiting && ManualAgentMode.LocalDeliveryRevision == revision
                && App.Config.Settings.DeliveryMode == mode
                && App.Config.Accounts.Exists(current => ReferenceEquals(current, account))
                && AccountScope.IsAllowed(account, App.Config)
                && AccountScope.UsesLocalDelivery(account)
                && !AccountScope.IsPrimaryUser(account, App.Config)
                && ModuleMessaging.RdpTarget.From(account) == target;
            if (!CanDeploy()) return (false, "本机自动投送的账号或方式已变更。");
            DeliveryMode = mode;
            using var waiting = AgentDeliveryChannels.StartWaiting(this, mode);
            string self = SystemLauncher.ResolveSelfExe();
            if (!File.Exists(self)) return (false, "找不到 SoulLink.exe 本体：" + self);

            // Broker 投送仍由服务解析自己的代理。计划任务投送使用独立代理，
            // 主程序的单文件发布有外置视频依赖，复制主程序无法得到完整代理。
            if (useBroker && AgentSync.InstallingComponents)
                return (false, "引擎组件正在更换，稍后自动重试。");
            string agent = BrokerInstall.AgentExe;
            Version? minimum = AgentSync.RequiredAgentVersion;
            if (!useBroker)
            {
                agent = AgentSync.ScheduledAgentPath;
                minimum = AgentSync.ScheduledAgentMinimum;
                if (EngineComponentVersions.Read(agent, EngineComponentVersions.AgentFile) is not { } installed)
                    return (false, "计划任务代理 SoulLink.Agent.exe 缺失或文件身份无法校验。请使用完整包修复安装，再重新投送。");
                if (minimum != null && installed < minimum)
                    return (false, $"计划任务代理版本 {installed.ToString(3)} 低于最低要求 {minimum.ToString(3)}。请使用完整包更新后重新投送。");
            }
            else
            {
                if (!AgentSync.IsAgentCurrent)
                    return (false, "已安装的注入代理低于最低版本或版本校验失败，请在设置中更新引擎组件。");
                // ★ 诊断：Broker 分支必须留下痕迹，否则失败时完全静默
                //   （用户实测：日志只有"投送成功"，服务端一条 ensure 都没收到）
                LogBus.Info("Broker 投送准备", "会话 " + SessionId
                    + " · self=" + self
                    + " · 服务目录=" + BrokerInstall.Root);
            }

            // ★ 先确认会话在线再建管道：离线会话建出来的代理没人看得到，
            //   Broker 那边也会因为 WTSQueryUserToken 失败给出含糊的报错。
            string? offline = SystemLauncher.DescribeSessionOnline(SessionId, account.UserName);
            if (offline != null)
            {
                // ★ 这是"投送凭空消失"的头号嫌疑：会话判定不在线就静默返回，
                //   而调用方（BeginInputCore）失败时只 Debug，非 verbose 模式下被过滤。
                LogBus.Warn("目标会话不在线，已跳过投送",
                    "会话 " + SessionId + " · 账号 " + account.UserName + " · " + offline);
                return (false, offline);
            }
            var originalBrokerLogin = useBroker
                ? RdpSessionOperation.Inspect(SessionId, requireActualDisconnectedState: true) : null;
            if (useBroker && (originalBrokerLogin == null ||
                originalBrokerLogin.OwnerSid != RdpSessionOperation.ResolveOwner(account.UserName)))
                return (false, "无法核对本次 Windows 登录，已暂缓代理投送。");
            var originalLogin = originalBrokerLogin?.LogonTime ?? WtsSessionQuery.ReadIdentity(SessionId)?.LogonTime;
            System.Security.Principal.SecurityIdentifier? expectedOwner = null;
            if (!useBroker)
            {
                var (user, domain) = WtsSessionQuery.AccountForSession(SessionId);
                try
                {
                    if (user.Length > 0 && domain.Length > 0
                        && string.Equals(user, SessionService.BareName(account.UserName), StringComparison.OrdinalIgnoreCase))
                        expectedOwner = (System.Security.Principal.SecurityIdentifier)new System.Security.Principal.NTAccount(domain, user)
                            .Translate(typeof(System.Security.Principal.SecurityIdentifier));
                }
                catch (System.Security.Principal.IdentityNotMappedException) { }
                if (expectedOwner == null || originalLogin == null ||
                    expectedOwner.Value != RdpSessionOperation.ResolveOwner(account.UserName))
                    return (false, "无法核对目标 Windows 账号与本次登录，已暂缓投送。");
            }

            string deploymentNonce = Guid.NewGuid().ToString("N");
            DeploymentNonce = deploymentNonce;
            _cts = new CancellationTokenSource();

            bool MatchesScheduledPeer() => expectedOwner != null && MatchesFileDropPeer(expectedOwner, out _)
                && WtsSessionQuery.ReadIdentity(SessionId)?.LogonTime == originalLogin;

            // 先把管道建好再投放，避免代理连回来时宿主还没准备好
            var accepted = AcceptAgentAsync(timeoutMs, _cts.Token);
            var events = AcceptEventsAsync(timeoutMs, _cts.Token);

            SystemLauncher.Result launch;
            bool brokerProgramRegistered = false;
            if (!CanDeploy())
            {
                _cts.Cancel();
                return (false, "本机自动投送的账号或方式已变更。");
            }
            if (useBroker)
            {
                var broker = await BrokerProtocol.SendAsync(new BrokerProtocol.Request
                {
                    Command = "ensure", SessionId = SessionId, UserName = account.UserName,
                    PipeName = PipeName, Nonce = deploymentNonce,
                    Guard = true, LogonTime = originalBrokerLogin!.LogonTime, OwnerSid = originalBrokerLogin.OwnerSid,
                    Env = CaptureEnv(account.Id)   // ★ 3.2.8 录制目录；3.3.5 网页直连端口/口令
                }).ConfigureAwait(false);
                launch = new SystemLauncher.Result
                {
                    Ok = broker.Ok, Pid = broker.Pid, Message = broker.Message
                };
                BrokerBacked = broker.Ok;
                _guarded = broker.Ok && broker.Guarded;
                _guardLogin = originalBrokerLogin!.LogonTime;
                _guardSid = originalBrokerLogin.OwnerSid;
                brokerProgramRegistered = broker.ProgramLaunch;
                if (!broker.Ok)
                    LogBus.Warn("Broker 拒绝了投送", "会话 " + SessionId + " · " + broker.Code + "：" + broker.Message);
            }
            else
            {
                launch = await SystemLauncher.LaunchAsync(
                    SessionId, agent, $"--relay {PipeName} --deploy-nonce {deploymentNonce}",
                    interactive: false, bootstrapExe: self,
                    env: CaptureEnv(account.Id), expectedOwnerSid: expectedOwner!.Value).ConfigureAwait(false);
            }

            if (!launch.Ok)
            {
                _cts.Cancel();
                return (false, "投送注入代理失败：" + launch.Message);
            }

            AgentPid = launch.Pid;
            LogBus.Info("注入代理已投送", "会话 " + SessionId + " · PID " + launch.Pid
                + " · " + launch.ElapsedMs + " ms");

            // ★ 立刻通知界面：代理进程已起来，主界面该从"未投送"变为"就绪"。
            //   原来要等 LaunchPage 自己的 3 秒轮询，用户会看到
            //   "能用自由视角、界面却写未投送"的矛盾状态。
            BgiLogWatcher.NotifyChannelStateChanged();

            bool connected = await accepted.ConfigureAwait(false);
            bool eventConnected = await events.ConfigureAwait(false);
            if (!eventConnected) LogBus.Warn("目标热键事件管道未就绪", "会话 " + SessionId);
            if (!connected)
                return (false, "注入代理已启动（PID " + launch.Pid + "）但没有连回宿主管道。"
                    + "可能是目标会话不接受后台进程，或杀软拦截了命名管道。");
            string? verifiedBrokerPeerSid = null;
            if (_guarded && (!eventConnected || _eventPipe == null ||
                !BgiQueuePipe.GetNamedPipeClientProcessId(_eventPipe.SafePipeHandle, out uint eventPeer) ||
                eventPeer != launch.Pid)) return (false, "守护代理事件通道身份校验失败。");
            if (BrokerBacked)
            {
                string? rejected = VerifyAgentPipe(launch.Pid, out verifiedBrokerPeerSid);
                if (rejected != null)
                {
                    LogBus.Error("管理员代理校验未通过", rejected);
                    return (false, rejected);
                }
            }
            else if (!MatchesScheduledPeer())
                return (false, "计划任务代理的进程、账号或登录实例与本次投送不符。");

            // 握手：问一下代理的环境
            var pong = await HandshakeAsync(originalLogin, originalBrokerLogin?.OwnerSid ?? expectedOwner?.Value)
                .ConfigureAwait(false);
            if (pong != null && pong.Ok)
            {
                if (!CanDeploy()) return (false, "本机自动投送的账号或方式已变更。");
                if (pong.SessionId != SessionId || !string.Equals(pong.Nonce, deploymentNonce, StringComparison.Ordinal))
                    return (false, "会话代理的部署认证未通过。");
                if (BrokerBacked && (!pong.Elevated || !pong.DesktopOk))
                    return (false, "管理员代理自检未通过。");
                if (BrokerBacked)
                {
                    var current = RdpSessionOperation.Inspect(SessionId, requireActualDisconnectedState: true);
                    bool? matches = MatchesBrokerDeliveryIdentity(SessionId, originalBrokerLogin, current,
                        RdpSessionOperation.ResolveOwner(account.UserName), verifiedBrokerPeerSid);
                    if (matches != true)
                        return (false, "管理员代理的 Windows 账号、会话或登录身份已变更。");
                    DeliveryOwnerSid = matches == true ? verifiedBrokerPeerSid : null;
                }
                else if (!MatchesScheduledPeer())
                    return (false, "计划任务代理的进程、账号或登录实例已变更。");
                else
                    DeliveryOwnerSid = expectedOwner!.Value;
                using var process = Process.GetProcessById(AgentPid);
                _agentStartedUtc = process.StartTime.ToUniversalTime();
                _agentSessionLogon = originalLogin ?? 0;
                RunningAgentVersion = EngineComponentVersions.ReadAgentInstance(agent, _agentStartedUtc, pong.AppVersion);
                if (!EngineComponentVersions.MeetsMinimum(RunningAgentVersion, minimum))
                {
                    // A desktop update can replace the installed image while the service
                    // keeps its old guard alive. Reattaching to that PID cannot upgrade it.
                    // Only this verified attachment may relinquish its own grant. The
                    // broker compares the login, owner and nonce again under its gate.
                    bool replaced = _guarded && (File.GetCreationTimeUtc(agent) > _agentStartedUtc ||
                        File.GetLastWriteTimeUtc(agent) > _agentStartedUtc);
                    if (_guarded && !AgentSync.InstallingComponents &&
                        AgentReadiness.ShouldReplaceGuard(_guarded, FindLiveBySession(SessionId) != null,
                            RunningAgentVersion, minimum, AgentSync.IsAgentCurrent, replaced) &&
                        !_disposed && CanDeploy() && !process.HasExited && DeploymentNonce == deploymentNonce &&
                        WtsSessionQuery.ReadIdentity(SessionId)?.LogonTime == _guardLogin &&
                        _guardSid == verifiedBrokerPeerSid && MatchesFileDropPeer(
                            new System.Security.Principal.SecurityIdentifier(_guardSid), out var peer) && peer == launch.Pid)
                    {
                        var retired = await RetireGuardAsync().ConfigureAwait(false);
                        ApplicationLog.Write("app", $"stage=agent-version-handoff session={SessionId} pid={launch.Pid} " +
                            $"running={RunningAgentVersion?.ToString(3) ?? "unknown"} required={minimum} retired={retired.Ok}");
                        if (retired.Ok)
                            return (false, "已请求释放旧版守护代理，稍后重新投送并核验新版。");
                    }
                    return (false, "运行中的注入代理版本无法确认或低于最低要求，请在设置中更新引擎组件。");
                }
                AgentInfo = pong.Info;
                ScreenWidth = pong.ScreenWidth;
                ScreenHeight = pong.ScreenHeight;
                _brokerProgramSupported = BrokerBacked && brokerProgramRegistered && pong.ProgramLaunch;
                SoftwareLookSupported = pong.SoftwareLookSupported;
                BgiSessionLaunchSupported = pong.BgiSessionLaunchSupported;
                BgiSessionRunAsAdminSupported = pong.BgiSessionRunAsAdminSupported;
                RemoteMaskSupported = pong.RemoteMaskSupported && deploymentNonce is { Length: 32 };
                SupportsStillCapture = pong.StillCapture;
                AcceptRecordingCapabilities(pong);
                _commandHandshakeComplete = true;
                return (true, "代理就绪 · " + AgentInfo + " · 屏幕 " + ScreenWidth + "x" + ScreenHeight);
            }
            return (false, "代理握手无响应，拒绝标记为就绪");
        }

        /// <summary>
        /// 只建立管道并等待代理连回来，**不投送任何进程**。
        ///
        /// 用于手动代理模式：宿主把管道准备好，用户在目标会话里自己双击代理，
        /// 代理按会话号找到这条管道连上来。
        /// </summary>
        public async Task<(bool ok, string message)> ListenAsync(int timeoutMs = 60000)
        {
            // 通道已就绪就直接复用，不重建
            if (_commandHandshakeComplete && IsConnected) return (true, "通道已就绪");
            DeliveryMode = AgentDeliveryMode.Manual;
            using var waiting = AgentDeliveryChannels.StartWaiting(this, AgentDeliveryMode.Manual);
            var original = RdpSessionOperation.Inspect(SessionId);
            _cts = new CancellationTokenSource();

            var accepted = AcceptAgentAsync(timeoutMs, _cts.Token);
            var events = AcceptEventsAsync(timeoutMs, _cts.Token);

            bool connected = await accepted.ConfigureAwait(false);
            bool eventConnected = await events.ConfigureAwait(false);
            if (!eventConnected) LogBus.Warn("目标热键事件管道未就绪", "会话 " + SessionId);

            if (!connected)
            {
                _cts.Cancel();
                return (false, "等待手动代理超时：请在目标会话里运行 SoulLink.Agent.exe（管道 " + PipeName + "）");
            }

            LogBus.Ok("手动代理已连接", "会话 " + SessionId + " · 管道 " + PipeName);

            // 握手确认身份
            var pong = await HandshakeAsync(original?.LogonTime, original?.OwnerSid).ConfigureAwait(false);
            if (pong != null && pong.Ok)
            {
                if (pong.SessionId != SessionId || original == null ||
                    RdpSessionOperation.Inspect(SessionId) is not { } current ||
                    original.LogonTime != current.LogonTime || original.OwnerSid != current.OwnerSid ||
                    !TryRecordManualDelivery(current))
                    return (false, "手动代理的 Windows 账号、会话或登录身份无法核实。");
                AgentInfo = pong.Info;
                ScreenWidth = pong.ScreenWidth;
                ScreenHeight = pong.ScreenHeight;
                SoftwareLookSupported = pong.SoftwareLookSupported;
                BgiSessionLaunchSupported = pong.BgiSessionLaunchSupported;
                BgiSessionRunAsAdminSupported = pong.BgiSessionRunAsAdminSupported;
                AcceptRecordingCapabilities(pong);
                _commandHandshakeComplete = true;
                return (true, "手动代理就绪 · " + AgentInfo + " · 屏幕 " + ScreenWidth + "x" + ScreenHeight);
            }
            return (false, "手动代理连上了但没有响应握手");
        }

        private bool TryRecordManualDelivery(RdpSessionOperation.Session login)
        {
            try
            {
                if (_pipe is not { IsConnected: true } pipe ||
                    !BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) ||
                    peer == 0 || peer > int.MaxValue) return false;
                using var process = Process.GetProcessById((int)peer);
                if (process.SessionId != SessionId || !ManualPeerOwnsLogin(pipe, (int)peer, login.OwnerSid))
                    return false;
                _manualDeliveryPeer = (int)peer;
                _manualDeliveryLogon = login.LogonTime;
                DeliveryOwnerSid = login.OwnerSid;
                try { _manualDeliveryStartedUtc = process.StartTime.ToUniversalTime(); }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5) { }
                return true;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException
                or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
        }

        private static bool ManualPeerOwnsLogin(NamedPipeServerStream pipe, int pid, string owner)
        {
            try { return BrokerSecurity.InspectProcess(pid).Sid == owner; }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5)
            {
                return RdpSessionOperation.ResolveOwner(pipe.GetImpersonationUserName()) == owner;
            }
        }

        private async Task<bool> AcceptAgentAsync(int timeoutMs, CancellationToken ct)
        {
            try
            {
                var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                _pipe = pipe;

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeoutMs);
                await pipe.WaitForConnectionAsync(timeoutCts.Token).ConfigureAwait(false);
                // ★ 这里不做管理员代理校验：代理可能比 Broker 回包更早连上管道，
                //   此时 AgentPid/BrokerBacked 还没赋值，早年的写法会因此把好代理判成失败。
                //   校验统一放在 DeployAsync 里，等 AgentPid 确定后由 VerifyAgentPipe 完成。

                _reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
                IsConnected = true;
                _sender = Task.Run(ProcessRequestsAsync);
                lock (_sync) Monitor.PulseAll(_sync);
                StateChanged?.Invoke(this, true);
                LogBus.Ok("注入代理已连接", "会话 " + SessionId + " · 管道 " + PipeName);
                return true;
            }
            catch (OperationCanceledException)
            {
                LogBus.Warn("等待注入代理超时", "会话 " + SessionId + " · " + timeoutMs + " ms");
                return false;
            }
            catch (Exception ex)
            {
                LogBus.Error("建立注入管道失败", ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 管理员代理身份校验：连回管道的进程必须就是我们投出去的那个 PID、
        /// 且处于目标会话、令牌已提权且在管理员组。返回 null 表示通过。
        /// </summary>
        internal static bool? MatchesBrokerDeliveryIdentity(int sessionId, RdpSessionOperation.Session? original,
            RdpSessionOperation.Session? current, string? configuredSid, string? peerSid)
        {
            if (string.IsNullOrEmpty(peerSid)) return null;
            if ((configuredSid != null && configuredSid != peerSid) ||
                (original != null && (original.Id != sessionId || original.OwnerSid != peerSid)) ||
                (current != null && (current.Id != sessionId || current.OwnerSid != peerSid)) ||
                (original != null && current != null && original.LogonTime != current.LogonTime))
                return false;
            return configuredSid != null && original is { LogonTime: > 0 } && current is { LogonTime: > 0 }
                ? true : null;
        }

        private string? VerifyAgentPipe(int agentPid, out string? peerSid)
        {
            peerSid = null;
            try
            {
                if (_pipe == null) return "注入管道尚未建立";
                if (!BgiQueuePipe.GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out uint pid))
                    return "无法确认连回管道的进程（错误 " + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + "）";
                if (pid != agentPid) return "连回管道的进程（PID " + pid + "）不是本次投送的代理（PID " + agentPid + "）";
                var identity = BrokerSecurity.InspectProcess(agentPid);
                if (identity.SessionId != SessionId) return "代理落在会话 " + identity.SessionId + "，不是目标会话 " + SessionId;
                if (!identity.Elevated) return "代理未获得提权令牌";
                if (!identity.Administrator) return "代理令牌不在管理员组";
                peerSid = identity.Sid;
                return null;
            }
            catch (Exception ex) { return "校验管理员代理失败：" + ex.Message; }
        }

        internal bool MatchesFileDropPeer(System.Security.Principal.SecurityIdentifier user, out uint processId)
        {
            processId = 0;
            int agentPid = AgentPid;
            var pipe = _pipe;
            if (_disposed || !IsConnected || agentPid <= 0 || pipe == null) return false;
            try
            {
                if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) || peer != agentPid)
                    return false;
                var identity = BrokerSecurity.InspectProcess(agentPid);
                if (identity.SessionId != SessionId || identity.Sid != user.Value) return false;
                processId = peer;
                return true;
            }
            catch { return false; }
        }

        private async Task<bool> AcceptEventsAsync(int timeoutMs, CancellationToken ct)
        {
            try
            {
                var pipe = new NamedPipeServerStream(PipeName + "_Events", PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                _eventPipe = pipe;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(timeoutMs);
                await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        uint logPeer = 0;
                        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                        while (!_disposed)
                        {
                            string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                            if (line == null)
                            {
                                SoulLink.Controls.RdpConsole.Debug("事件管道读到流结束 · 会话 " + SessionId);
                                break;
                            }
                            using var json = JsonDocument.Parse(line);
                            if (json.RootElement.TryGetProperty("Event", out var logEvent) && logEvent.GetString() == "appLog")
                            {
                                if (logPeer == 0) logPeer = VerifyLogPeer(pipe);
                                if (logPeer != 0 && json.RootElement.TryGetProperty("Log", out var log))
                                    SaveAgentLog(log, logPeer);
                                continue;
                            }
                            if (BrokerBacked && json.RootElement.TryGetProperty("Event", out var windowEvent)
                                && windowEvent.GetString() == "programWindow"
                                && json.RootElement.TryGetProperty("Value", out var windowMessage))
                            {
                                LogBus.Info("程序窗口已出现", "会话 " + SessionId + " · " + windowMessage.GetString());
                                continue;
                            }
                            if (json.RootElement.TryGetProperty("Event", out var ev)
                                && string.Equals(ev.GetString(), "hotkey", StringComparison.OrdinalIgnoreCase)
                                && json.RootElement.TryGetProperty("Value", out var value))
                            {
                                string? key = value.GetString();
                                if (!string.IsNullOrEmpty(key))
                                {
                                    // ★ 订阅者数量为 0 时事件会被静默丢弃。
                                    //   这正是"代理侧已命中、宿主毫无反应"的可能成因之一，
                                    //   必须落盘：用 RdpConsole.Debug 而不是 LogBus，
                                    //   后者只进界面不进日志文件，排查时等于没有。
                                    int listeners = HotkeyPressed?.GetInvocationList().Length ?? 0;
                                    LogBus.Info("收到目标会话热键", "会话 " + SessionId + " · " + key);
                                    SoulLink.Controls.RdpConsole.Debug(
                                        "事件管道收到热键 · 会话 " + SessionId + " · " + key + " · 订阅者=" + listeners);
                                    HotkeyPressed?.Invoke(this, key);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!_disposed)
                        {
                            LogBus.Warn("目标热键事件读取结束", ex.Message);
                            SoulLink.Controls.RdpConsole.Debug("事件管道读取异常 · 会话 " + SessionId + " · " + ex.Message);
                        }
                    }
                    finally
                    {
                        if (!_disposed && _commandHandshakeComplete && DeliveryMode != AgentDeliveryMode.Manual &&
                            !IsDeliveryCommandAvailable()) MarkDisconnected();
                    }
                });
                return true;
            }
            catch (Exception ex)
            {
                LogBus.Warn("建立目标热键事件管道失败", ex.Message);
                return false;
            }
        }

        private uint VerifyLogPeer(NamedPipeServerStream events)
        {
            try
            {
                if (_pipe is not { IsConnected: true } commands
                    || !BgiQueuePipe.GetNamedPipeClientProcessId(events.SafePipeHandle, out uint eventPid)
                    || !BgiQueuePipe.GetNamedPipeClientProcessId(commands.SafePipeHandle, out uint commandPid)
                    || eventPid == 0 || eventPid != commandPid || (AgentPid > 0 && eventPid != AgentPid)) return 0;
                using var peer = Process.GetProcessById(checked((int)eventPid));
                return peer.SessionId == SessionId ? eventPid : 0;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                return 0;
            }
        }

        private void SaveAgentLog(JsonElement log, uint peer)
        {
            ApplicationLog.AgentLine? entry;
            try { entry = log.Deserialize<ApplicationLog.AgentLine>(Json); }
            catch (JsonException) { return; }
            if (entry is null || entry.Root is null || entry.Message is null || entry.Component is null
                || !entry.Component.StartsWith("agent-", StringComparison.Ordinal) || entry.Component.Length > 70) return;
            if (string.Equals(entry.Root, ApplicationLog.RootDirectory, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.Root, Path.Combine(BrokerInstall.Root, "LOG"), StringComparison.OrdinalIgnoreCase)) return;
            ApplicationLog.WriteAgentAt(entry.Time, entry.Component, entry.Message, SessionId, peer);
        }

        // ── 指令 ─────────────────────────────────────────────────────────────

        public sealed class RelayResponse
        {
            public int Count { get; set; }
            public bool RecordingJobs { get; set; }
            public bool RecordingV2 { get; set; }
            public bool RecordingNotOwned { get; set; }
            [System.Text.Json.Serialization.JsonInclude]
            internal Guid RecordingKey { get; set; }
            public Relay.RecordingSnapshot? Recording { get; set; }
            public Guid RecordingId { get; set; }
            public bool RecordingPending { get; set; }
            public bool Ok { get; set; }
            public string Message { get; set; } = "";
            public int X { get; set; }
            public int Y { get; set; }
            public int ScreenWidth { get; set; }
            public int ScreenHeight { get; set; }
            public int? WebPort { get; set; }
            public string Info { get; set; } = "";
            public int SessionId { get; set; }
            public bool Elevated { get; set; }
            public bool DesktopOk { get; set; }
            public bool SoftwareLookSupported { get; set; }
            public string Nonce { get; set; } = "";
            public string? AppVersion { get; set; }
            public bool StillCapture { get; set; }
            public uint BgiChildPid { get; set; }
            public bool? BgiForegroundConfirmed { get; set; }
            public long? BgiReadyStartUtcTicks { get; set; }
            public bool ProgramLaunch { get; set; }
            public bool RemoteMaskSupported { get; set; }
            public uint RemoteMaskPid { get; set; }
            public bool BgiSessionLaunchSupported { get; set; }
            public bool BgiSessionRunAsAdminSupported { get; set; }
            public uint BgiHelperPid { get; set; }
            public uint ExplorerPid { get; set; }
            [System.Text.Json.Serialization.JsonInclude]
            internal BrokerProgramProtocol.Reply? ProgramResult { get; set; }
            internal bool AuthorizationDenied { get; set; }
            public List<string> Windows { get; set; } = new List<string>();
        }

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        /// <summary>发一条指令并等待回复。未连接返回 null。</summary>
        public Task<RelayResponse?> SendAsync(object request, int timeoutMs = 4000)
            => SendAsync(request, timeoutMs, CancellationToken.None);

        internal async Task<RelayResponse?> SendAsync(object request, int timeoutMs, CancellationToken ct, Func<bool>? authorize = null)
        {
            if (_disposed || !IsConnected || _cts == null) return null;
            var completion = new TaskCompletionSource<RelayResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new RelayRequest(request, completion, timeoutMs, cancellationToken: ct, authorize: authorize);
            try
            {
                // 队列满时短暂背压，调用方不等待网络响应；不会无限创建读任务。
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(Math.Min(timeoutMs, 150));
                await _requests.Writer.WriteAsync(item, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!ct.IsCancellationRequested)
                    LogBus.Warn("注入队列已满，丢弃控制请求", "会话 " + SessionId);
                return null;
            }
            using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            responseTimeout.CancelAfter(timeoutMs + 250);
            try { return await completion.Task.WaitAsync(responseTimeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return null; }
        }

        /// <summary>
        /// 单向发送：完成管道写入后返回，无需等待代理回复。
        ///
        /// ★ 为什么 moverel 要用它：位移是连续流，等一条 45~64ms 的回复既无意义
        ///   又拉低了有效注入频率（20ms 节流下，串行等待意味着实际最高 ~15Hz）。
        ///   单条 moverel 只等待 WriteLineAsync 把数据写入管道缓冲。
        ///
        /// ★ 语义安全：请求必须带 NoReply=true（代理据此不回写），
        ///   否则代理写的回复会堆在管道里、错位污染下一条指令的回复。
        ///   所以这里强制把 NoReply 塞进 payload，调用方不用记得传。
        ///
        /// ★ 与串行响应的关系：仍走同一单写者队列（SingleWriter=false 但有锁序），
        ///   排在它前面的请求回复会先被读走，之后才轮到它写；它写完后下一轮
        ///   请求照常 write→read，通道不会错位。
        /// </summary>
        public async Task<bool> SendAsyncNoReply(object request, int timeoutMs = 4000,
            CancellationToken cancellationToken = default)
        {
            if (_disposed || !IsConnected || _cts == null || _writer == null) return false;
            var payload = new Dictionary<string, object?>();
            foreach (var p in request.GetType().GetProperties())
                payload[p.Name] = p.GetValue(request);
            payload["NoReply"] = true;

            var completion = new TaskCompletionSource<RelayResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new RelayRequest(payload, completion, timeoutMs,
                noReply: true, cancellationToken: cancellationToken);
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(Math.Min(timeoutMs, 150));
                    await _requests.Writer.WriteAsync(item, timeout.Token).ConfigureAwait(false);
                }
                // 只等管道写入，让上游在阻塞时继续合并位移，避免积压成几百条旧移动。
                return (await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false))?.Ok == true;
            }
            catch (OperationCanceledException)
            {
                if (!cancellationToken.IsCancellationRequested)
                    LogBus.Warn("注入队列已满，丢弃单向请求", "会话 " + SessionId);
                return false;
            }
            catch (ChannelClosedException) { return false; }
        }

        private async Task ProcessRequestsAsync()
        {
            try
            {
                await foreach (var item in _requests.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    if (item.CancellationToken.IsCancellationRequested || _disposed || !IsConnected ||
                        _writer == null || _reader == null)
                    {
                        item.Completion.TrySetResult(null);
                        continue;
                    }
                    try
                    {
                        string payload = JsonSerializer.Serialize(item.Payload, Json);
                        if (!QuickActionPlan.IsAuthorized(item.Authorize))
                        {
                            item.Completion.TrySetResult(new RelayResponse { AuthorizationDenied = true });
                            continue;
                        }
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts!.Token);
                        timeout.CancelAfter(item.TimeoutMs);
                        await _writer.WriteLineAsync(payload.AsMemory(), timeout.Token).ConfigureAwait(false);

                        // ★ NoReply：写出去就完事，不读回复。代理侧约定也不回写，
                        //   否则这里跳读会让下一条指令读到这条的残留回复而错位。
                        if (item.NoReply)
                        {
                            item.Completion.TrySetResult(new RelayResponse { Ok = true });
                            continue;
                        }

                        string? line = await _reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                        if (line == null)
                        {
                            InputTrace.Write("AGENT_GONE", "代理关掉了管道（读回 null）会话=" + SessionId);
                            MarkDisconnected(); item.Completion.TrySetResult(null); break;
                        }
                        item.Completion.TrySetResult(JsonSerializer.Deserialize<RelayResponse>(line, Json));
                    }
                    catch (Exception ex)
                    {
                        InputTrace.Write("AGENT_CMD_FAIL", "指令失败 会话=" + SessionId + " 异常=" + ex.GetType().Name + " " + ex.Message);
                        if (!_disposed) LogBus.Warn("注入指令失败", ex.Message);
                        item.Completion.TrySetResult(null);
                        MarkDisconnected();
                        break;
                    }
                }
            }
            catch (Exception ex) { if (!_disposed) LogBus.Warn("注入发送队列异常", ex.Message); }
            finally
            {
                while (_requests.Reader.TryRead(out var pending)) pending.Completion.TrySetResult(null);
            }
        }

        private void MarkDisconnected()
        {
            if (!IsConnected) return;
            IsConnected = false;
            Unregister(SessionId, this);
            StateChanged?.Invoke(this, false);
        }

        // ── 便捷方法 ─────────────────────────────────────────────────────────

        internal Task<RelayResponse?> BeginFileDropAsync(string endpoint, System.Security.Principal.SecurityIdentifier user,
            int x, int y, CancellationToken ct)
            => SendAsync(new { Cmd = Relay.RdpFileDropProtocol.PreviewCommand, X = x, Y = y,
                DropEndpoint = endpoint, DropUserSid = user.Value, DropSessionId = SessionId }, 4000, ct);

        internal async Task<uint> StartSessionExplorerAsync(Relay.SessionExplorer.LaunchRequest request,
            Func<bool> authorize, CancellationToken ct)
        {
            var reply = await SendAsync(new { Cmd = Relay.SessionExplorer.Command, Explorer = request }, 4000, ct, authorize)
                .ConfigureAwait(false);
            return reply is { Ok: true, Info: Relay.SessionExplorer.Command } ? reply.ExplorerPid : 0;
        }

        internal async Task<uint> StartBgiSessionHelperAsync(Relay.BgiSessionLaunch.Bootstrap request,
            Func<bool> authorize, CancellationToken ct)
        {
            if (!BgiSessionLaunchSupported || (request.RunAsAdmin && !BgiSessionRunAsAdminSupported)) return 0;
            string command = Relay.BgiSessionLaunch.RelayCommand(request.RunAsAdmin);
            var reply = await SendAsync(new { Cmd = command, BgiLaunch = request },
                4000, ct, authorize).ConfigureAwait(false);
            return reply is { Ok: true } && reply.Info == command ? reply.BgiHelperPid : 0;
        }

        internal async Task<uint> StartRemoteMaskAsync(Relay.SessionExplorer.RemoteMaskRequest request,
            Func<bool> authorize, CancellationToken ct)
        {
            if (!RemoteMaskSupported || request.Session.SessionId != SessionId || request.Account != AccountId ||
                request.Session.LogonTime != AgentSessionLogon) return 0;
            var reply = await SendAsync(new { Cmd = Relay.SessionExplorer.RemoteMaskCommand, RemoteMask = request },
                4000, ct, authorize).ConfigureAwait(false);
            return reply is { Ok: true, Info: Relay.SessionExplorer.RemoteMaskCommand } ? reply.RemoteMaskPid : 0;
        }

        public Task<RelayResponse?> MoveAsync(int x, int y)
            => SendAsync(new { Cmd = "move", X = x, Y = y });

        public Task<RelayResponse?> MoveRelAsync(int dx, int dy)
            => SendAsync(new { Cmd = "moverel", Dx = dx, Dy = dy });

        /// <summary>moverel 单向发送：不等待回复（转视角高频位移专用）。</summary>
        public Task<bool> MoveRelNoReplyAsync(int dx, int dy, CancellationToken cancellationToken = default)
            => SendAsyncNoReply(new { Cmd = "moverel", Dx = dx, Dy = dy }, cancellationToken: cancellationToken);

        /// <summary>
        /// 定位 + 点击，**一次往返完成**。
        /// ★ 为什么要合并：RelayClient 的命令是串行请求-响应，
        ///   分成 move + click 两条就要等两个 RTT。
        ///   实测单条 45~64ms，双击 4 条就 200ms+，主观延迟明显。
        ///   协议复用：X/Y 是坐标，Button 是按键，Move=1 表示"先定位再点"。
        /// </summary>
        public Task<RelayResponse?> ClickAtAsync(int x, int y, string button = "left", int count = 1)
            => SendAsync(new { Cmd = "click", X = x, Y = y, Button = button, Count = count, Move = 1 });

        public Task<RelayResponse?> ClickAsync(int x, int y, string button = "left", int count = 1)
            => SendAsync(new { Cmd = "click", X = x, Y = y, Button = button, Count = count });

        public Task<RelayResponse?> DownAsync(string button = "left")
            => SendAsync(new { Cmd = "down", Button = button });

        public Task<RelayResponse?> UpAsync(string button = "left")
            => SendAsync(new { Cmd = "up", Button = button });

        /// <summary>模拟按键（支持 F12 / Ctrl+A 这类组合）。</summary>
        public Task<RelayResponse?> KeyAsync(string keys, int times = 1) =>
            SendAsync(new { Cmd = "key", Button = keys, Count = times });

        public Task<RelayResponse?> WheelAsync(int delta)
            => SendAsync(new { Cmd = "wheel", Delta = delta });

        // 注意：键盘**不走注入**。RDP 原生就带键盘转发，
        // 只要控件拿到焦点即可（见 RdpConsole.GiveKeyboardFocus / GrabFocusOnConnect）。

        public Task<RelayResponse?> ReleaseAllAsync()
            => SendAsync(new { Cmd = "releaseall" }, 250);

        public Task<RelayResponse?> ConfigureHotkeyAsync(string spec, string fullScreen, string exitFullScreen)
            => SendAsync(new { Cmd = "hotkey", Hotkey = spec, FullScreenHotkey = fullScreen, ExitFullScreenHotkey = exitFullScreen });

        public Task<RelayResponse?> CursorAsync() => SendAsync(new { Cmd = "cursor" });
        internal Task<RelayResponse?> InputReadyAsync() => SendAsync(new { Cmd = "inputready" }, 700);
        internal Task<RelayResponse?> ReadCursorForLegacyInputAsync() => SendAsync(new { Cmd = "cursor" }, 700);
        internal Task<RelayResponse?> CheckLegacyCursorAtAsync(int x, int y)
            => SendAsync(new { Cmd = "move", X = x, Y = y }, 700);
        public Task<RelayResponse?> ForegroundAsync() => SendAsync(new { Cmd = "foreground" });

        internal async Task<BrokerProgramProtocol.Reply?> TryLaunchOrdinaryProgramAsync(string ownerSid, string path,
            string arguments, CancellationToken ct, Func<bool>? authorize = null)
        {
            if (!IsConnected || !_brokerProgramSupported || arguments.Length > 24000 || arguments.Contains('\0')) return null;
            ct.ThrowIfCancellationRequested();
            var request = new BrokerProgramProtocol.Request(Guid.NewGuid(), BrokerProgramProtocol.StartCommand,
                SessionId, ownerSid, path, arguments);
            var response = await SendAsync(new { Cmd = "launchProgram", Program = request }, 2500, ct, authorize).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (response?.AuthorizationDenied == true)
                return new BrokerProgramProtocol.Reply(request.Id, BrokerProgramProtocol.Denied, QuickActionPlan.AuthorizationChangedMessage);
            if (response?.ProgramResult is { } result && result.Id == request.Id && result.Code != BrokerProgramProtocol.Unknown)
                return result.CanFallback ? null : result;

            var query = request with { Operation = BrokerProgramProtocol.StatusCommand, ExePath = "", Arguments = "" };
            response = await SendAsync(new { Cmd = "launchProgram", Program = query }, 1000, ct, authorize).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (response?.ProgramResult is { Recorded: true } observed && observed.Id == request.Id && !observed.CanFallback)
                return observed;
            return new BrokerProgramProtocol.Reply(request.Id, BrokerProgramProtocol.Unknown, BrokerProgramProtocol.UnconfirmedMessage);
        }

        // ── 屏幕录制（3.2.8）────────────────────────────────────────────
        //
        //  代理在目标会话内录屏（内存环形缓冲），这里只负责下发参数。
        //  协议字段复用：Count=fps，X=质量，Delta=保留秒数，Button=动作。

        /// <summary>开始/更新录制参数。</summary>
        public Task<RelayResponse?> RecordStartAsync(int fps, int quality, int keepSeconds)
        {
            var account = AccountId;
            return RecordStartAsync(fps, quality, keepSeconds, () => RecordingAllowed(account, null));
        }

        internal Task<RelayResponse?> RecordStartAsync(int fps, int quality, int keepSeconds, Func<bool> authorized)
            => SendAsync(new { Cmd = "record", Button = "start", Count = fps, X = quality, Delta = keepSeconds },
                6000, CancellationToken.None, authorized);

        /// <summary>把编码参数发给本代理；只改代理内快照，不启动/停止视频生命周期。</summary>
        public Task<RelayResponse?> UpdateVideoParametersAsync()
        {
            var s = App.Config?.Settings;
            if (s == null) return Task.FromResult<RelayResponse?>(null);
            return SendAsync(new
            {
                Cmd = "videoParams", VideoBitrateKbps = Math.Clamp(s.VideoBitrateKbps, 500, 500000),
                NvencPreset = Math.Clamp(s.NvencPreset, 1, 7),
                VbvBufferIncreasePercent = Math.Clamp(s.VbvBufferIncreasePercent, 0, 200),
                StreamFps = Math.Clamp(s.StreamFps, 1, 120), RecordFps = Math.Clamp(s.RecordFps, 1, 30)
            });
        }

        public Task<RelayResponse?> UpdateCaptureModeAsync(int mode)
            => SendAsync(new { Cmd = "captureParams", CaptureMode = Math.Clamp(mode, 0, 3) });

        internal bool IsRemoteControlEnabled
            => App.Config?.Settings?.IsRemoteControlEnabledFor(AccountId) == true;

        private sealed record RemoteWebSettings(int Port, string AccountId, string Token, bool AllowNoToken);
        private readonly record struct RemoteControlSettings(bool Enabled, RemoteWebSettings? Web);
        private sealed record RemoteWebIdentity(bool Ok, string? Account, int Session, int Pid, int Port,
            bool RemoteControlEnabled);

        private static readonly HttpClient RemoteWebProbe = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(1)
        })
        {
            Timeout = TimeSpan.FromSeconds(1.5),
            MaxResponseContentBufferSize = 64 * 1024
        };

        private RemoteControlSettings ReadRemoteControlSettings()
        {
            var settings = App.Config?.Settings;
            if (settings == null || AccountId is not { Length: > 0 } accountId ||
                !settings.IsRemoteControlEnabledFor(accountId))
                return new(false, null);

            int port = settings is { WebDirectToAgent: true, IsWebAccessEnabled: true }
                ? ResolveDirectPort(settings, accountId) : 0;
            return new(true, new(port, accountId, port > 0 ? settings.WebPassword ?? "" : "",
                port > 0 && settings.WebAllowNoToken));
        }

        private bool IsRegisteredRemoteControlTarget(int pid)
            => !_disposed && IsConnected && AgentPid == pid &&
                LiveRegistry.TryGetValue(SessionId, out var current) && ReferenceEquals(current, this);

        private async Task UpdateRemoteControlAsync()
        {
            if (_cts is not { } lifetime) return;
            int revision = Interlocked.Increment(ref _remoteControlRevision);
            try
            {
                var ct = lifetime.Token;
                await _remoteControlUpdate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    int pid = AgentPid;
                    var settings = ReadRemoteControlSettings();
                    bool Current() => revision == Volatile.Read(ref _remoteControlRevision) &&
                        IsRegisteredRemoteControlTarget(pid) && ReadRemoteControlSettings() == settings;

                    object command = settings.Web is { } web
                        ? new { Cmd = "remoteControl", Count = 1, RemoteWeb = web }
                        : new { Cmd = "remoteControl", Count = settings.Enabled ? 1 : 0 };

                    string detail = "代理未确认远控设置。";
                    for (int attempt = 0; attempt < 3 && Current(); attempt++)
                    {
                        var result = await SendAsync(command, 4000, ct, Current).ConfigureAwait(false);
                        if (!Current() || result?.AuthorizationDenied == true) return;
                        if (result?.Ok == true)
                        {
                            if (settings.Web == null) return;
                            int port = settings.Web.Port;
                            if (result.WebPort is int acknowledged && acknowledged != port)
                                detail = "代理报告的直连端口不一致。";
                            else if (port == 0)
                                return;
                            else
                            {
                                bool ready = await VerifyRemoteWebAsync(settings.Web, pid, SessionId, ct).ConfigureAwait(false);
                                if (!Current()) return;
                                if (ready) return;
                                detail = "无法确认直连端口的代理身份和远控状态。";
                            }
                        }
                        else
                        {
                            detail = "代理未确认远控设置。";
                        }

                        if (attempt < 2) await Task.Delay(150 << attempt, ct).ConfigureAwait(false);
                    }

                    if (Current())
                        LogBus.Warn("网页远控同步失败", $"会话 {SessionId} · {detail}");
                }
                finally { _remoteControlUpdate.Release(); }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (_disposed) { }
        }

        private static async Task<bool> VerifyRemoteWebAsync(RemoteWebSettings web, int pid, int session,
            CancellationToken cancellationToken)
        {
            if (pid <= 0) return false;
            using var request = new HttpRequestMessage(HttpMethod.Get,
                new UriBuilder("http", "127.0.0.1", web.Port, "/api/info").Uri);
            if (!string.IsNullOrEmpty(web.Token))
                request.Headers.TryAddWithoutValidation(WebDirect.TokenHeader, web.Token);
            try
            {
                using var response = await RemoteWebProbe.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return false;
                var identity = await response.Content.ReadFromJsonAsync<RemoteWebIdentity>(Json, cancellationToken)
                    .ConfigureAwait(false);
                return identity is { Ok: true, RemoteControlEnabled: true } && identity.Port == web.Port &&
                    identity.Session == session && identity.Pid == pid &&
                    string.Equals(identity.Account, web.AccountId, StringComparison.Ordinal);
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException)
            {
                return false;
            }
        }

        public static void PushRemoteControlToConnectedAgents(string accountId)
        {
            foreach (var relay in LiveRegistry.Values)
                if (relay.IsConnected && relay.AccountId == accountId) _ = relay.UpdateRemoteControlAsync();
        }

        internal static void PushWebSettingsToConnectedAgents()
        {
            foreach (var relay in LiveRegistry.Values)
                if (relay.IsConnected && relay.IsRemoteControlEnabled) _ = relay.UpdateRemoteControlAsync();
        }

        public static int PushCaptureModeToConnectedAgents(int mode)
        {
            PrimarySessionRemote.UpdateCaptureMode(mode);
            int count = 0;
            try
            {
                foreach (var account in AccountScope.Accounts(App.Config))
                {
                    int sid = AccountStateCenter.Get(account.Id)?.SessionId ?? 0;
                    var relay = sid > 0 ? FindBySession(sid) : null;
                    if (relay == null || !relay.IsConnected) continue;
                    _ = relay.UpdateCaptureModeAsync(mode);
                    count++;
                }
            }
            catch { }
            return count;
        }

        /// <summary>设置变更后同步给已连接代理；不扫描进程，不触发 RefreshAll。</summary>
        public static int PushVideoParametersToConnectedAgents()
        {
            int count = 0;
            try
            {
                foreach (var account in AccountScope.Accounts(App.Config))
                {
                    int sid = AccountStateCenter.Get(account.Id)?.SessionId ?? 0;
                    var relay = sid > 0 ? FindBySession(sid) : null;
                    if (relay == null || !relay.IsConnected) continue;
                    _ = relay.UpdateVideoParametersAsync();
                    count++;
                }
            }
            catch { }
            return count;
        }

        /// <summary>停止录制。</summary>
        public Task<RelayResponse?> RecordStopAsync() => RecordStopAsync(null);

        internal Task<RelayResponse?> RecordStopAsync(Func<bool>? authorized)
            => SendAsync(new { Cmd = "record", Button = "stop" }, 4000, CancellationToken.None, authorized);

        /// <summary>查询录制状态（帧数、字节数、尺寸）。</summary>
        public Task<RelayResponse?> RecordStatusAsync()
            => SendAsync(new { Cmd = "recordstatus" }, 4000);

        /// <summary>
        /// 投送代理时带上的环境变量。
        /// ★ 3.2.8：代理运行在 Program Files，自己推不出主程序位置，
        ///   录制回放目录必须由投送方显式告知，否则会写到安装目录
        ///   （权限不稳、卸载残留、与"跟程序一个目录"的要求不符）。
        /// </summary>
        /// <summary>
        /// 投送代理时带上的环境变量。
        ///
        /// ★ 代理运行在 Program Files，自己推不出主程序位置，也读不到主程序的
        ///   config.json（那边是另一份 data）。所以所有它需要的东西都从环境变量下发：
        ///
        ///   SOULLINK_CAPTURE_DIR  录像/截图根目录（必须在主程序目录下，别写 C 盘）
        ///   SOULLINK_WEB_PORT     已开启网页远控的直连端口
        ///   SOULLINK_WEB_REMOTE_PORT  网页远控关闭时给支持按账号开关的代理保留的直连端口
        ///   SOULLINK_WEB_TOKEN    网页直连共享口令（默认拒绝空口令）
        ///   SOULLINK_WEB_ALLOW_NO_TOKEN  仅显式允许时才接受空口令（默认 0）
        ///   SOULLINK_ACCOUNT_ID   本代理所属账号 Id（/api/info 回显 + 端口分配依据）
        /// </summary>
        private static Dictionary<string, string> CaptureEnv(string? accountId = null)
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "";
                if (string.IsNullOrWhiteSpace(dir)) return new Dictionary<string, string>();

                var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["SOULLINK_CAPTURE_DIR"] = System.IO.Path.Combine(dir, "capture"),
                    ["SOULLINK_WEB_PORT"] = "0",
                    ["SOULLINK_WEB_REMOTE_PORT"] = "0"
                };
                env[ApplicationLog.AgentRootEnvironmentVariable] = ApplicationLog.RootDirectory;
                env[ApplicationLog.AgentHostEnvironmentVariable] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(accountId))
                    env[SessionStillCapture.AccountEnvironment] = accountId;

                // ── 用户级启动项策略（路径A）：代理在目标会话内写自己的 HKCU ──
                //   开关来自配置 SessionSlimUserPolicyEnabled；1=写禁用，0=删值恢复。
                var s0 = App.Config?.Settings;
                bool remoteControlEnabled = s0?.IsRemoteControlEnabledFor(accountId) == true;
                if (accountId != null && s0?.SessionSlimEdgeAccounts?.TryGetValue(accountId, out bool optedIn) == true)
                    env["SOULLINK_SLIM_EDGE_POLICY"] = s0.SessionSlimUserPolicyEnabled && optedIn ? "1" : "0";

                // ── 抓屏后端（2026-11-22 补）──
                //   ★ 之前漏了这一环：AppSettings.CaptureMode 有字段、SessionRecorder 读环境变量，
                //     但中间没有代码把配置转成环境变量 → WGC 永远用不上（默认 BitLlt）。
                //   0=自动(优先 WGC 失败降级) 1=WGC-Window 2=WGC-Monitor 3=BitLlt
                if (s0 != null)
                {
                    env["SOULLINK_CAPTURE_MODE"] = Math.Clamp(s0.CaptureMode, 0, 3).ToString();
                    env["SOULLINK_REMOTE_CONTROL"] = remoteControlEnabled ? "1" : "0";
                    env["SOULLINK_STREAM_FPS"] = Math.Clamp(s0.StreamFps, 1, 120).ToString();
                    env["SOULLINK_REC_FPS"] = Math.Clamp(s0.RecordFps, 1, 30).ToString();
                    env["SOULLINK_VIDEO_BITRATE"] = Math.Clamp(s0.VideoBitrateKbps, 1000, 500000).ToString();
                    env["SOULLINK_NVENC_PRESET"] = Math.Clamp(s0.NvencPreset, 1, 7).ToString();
                    env["SOULLINK_VBV_INCREASE_PERCENT"] = Math.Clamp(s0.VbvBufferIncreasePercent, 0, 200).ToString();
                }

                // ── 网页直连（User 要求：尽量隔离主客户端）──
                var s = App.Config?.Settings;
                if (s is { WebDirectToAgent: true, IsWebAccessEnabled: true })
                {
                    int port = ResolveDirectPort(s, accountId);
                    if (port > 0)
                    {
                        // 旧代理只识别 SOULLINK_WEB_PORT，也不一定识别网页远控开关。
                        string portKey = remoteControlEnabled ? "SOULLINK_WEB_PORT" : "SOULLINK_WEB_REMOTE_PORT";
                        env[portKey] = port.ToString();
                        env["SOULLINK_WEB_TOKEN"] = s.WebPassword ?? "";
                        env["SOULLINK_WEB_ALLOW_NO_TOKEN"] = s.WebAllowNoToken ? "1" : "0";
                    }
                    // ★ 2026-11-23 诊断：确认环境变量真的组进去了（排查「网页没画面」）
                    try
                    {
                        LogBus.Info("投送环境变量", "账号 " + (accountId ?? "?")
                            + " → 直连端口 " + (port > 0 ? port.ToString() : "未分配")
                            + " · CaptureMode=" + (env.TryGetValue("SOULLINK_CAPTURE_MODE", out var cm) ? cm : "?"));
                    }
                    catch { }
                }
                else
                {
                    try
                    {
                        LogBus.Warn("网页直连未启用", "账号 " + (accountId ?? "?")
                            + " · WebDirectToAgent=" + (s?.WebDirectToAgent.ToString() ?? "?")
                            + " · WebPort=" + (s?.WebPort.ToString() ?? "?"));
                    }
                    catch { }
                }

                return env;
            }
            catch { return new Dictionary<string, string>(); }
        }

        /// <summary>按账号在配置里的序号算直连端口。规则见 Services/WebDirect.cs。</summary>
        private static int ResolveDirectPort(Models.AppSettings s, string? accountId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(accountId)) return 0;
                var accounts = App.Config?.Accounts;
                if (accounts == null) return 0;
                int idx = accounts.FindIndex(a =>
                    string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return 0;
                return Services.WebDirect.PortFor(s.WebPort, idx);
            }
            catch { return 0; }
        }

        /// <summary>
        /// 保存录制到磁盘。
        /// ★ 目录：录制回放\&lt;用户名-昵称&gt;\&lt;时间-触发条件&gt;\
        /// </summary>
        /// <param name="userTag">用户名-昵称</param>
        /// <param name="trigger">触发条件（拼在目录名末尾）</param>
        /// <param name="beforeSeconds">触发前秒数</param>
        /// <param name="afterSeconds">触发后追加秒数（0 = 只存前段）</param>
        public Task<RelayResponse?> SaveRecordingAsync(string userTag, string trigger,
            int beforeSeconds, int afterSeconds)
            => SaveRecordingAsync(userTag, trigger, beforeSeconds, afterSeconds, CancellationToken.None);

        internal async Task<RelayResponse?> SaveRecordingAsync(string userTag, string trigger,
            int beforeSeconds, int afterSeconds, CancellationToken ct, Func<bool>? authorized = null)
        {
            var lifetime = _cts;
            if (_disposed || !IsConnected || lifetime == null) return null;
            var account = AccountId;
            bool SameConnection() => !_disposed && IsConnected && !RetiringForEngineUpdate &&
                ReferenceEquals(_cts, lifetime) && ReferenceEquals(FindBySession(SessionId), this) && AccountId == account;
            bool Allowed() => SameConnection() && RecordingAllowed(account, authorized);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
                string error = RecordingWindowError(beforeSeconds, afterSeconds,
                    Math.Clamp(App.Config.Settings.RecordKeepSeconds, 5, 600), _supportsRecordingJobs);
                if (error.Length != 0) return new() { Message = error };
                deadline.CancelAfter(TimeSpan.FromSeconds(afterSeconds + 70));
                return await RequestRecordingAsync(userTag ?? "", trigger ?? "", beforeSeconds, afterSeconds, SessionId,
                    _supportsRecordingJobs, SendAsync, SameConnection, Allowed, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or ChannelClosedException or OperationCanceledException)
            {
                return new() { Message = ct.IsCancellationRequested ? "保存录像已取消" : "录像通道已关闭或等待回执超时" };
            }
        }

        internal static async Task<RelayResponse?> RequestRecordingAsync(string tag, string trigger, int before, int after,
            int sid, bool jobs, Func<object, int, CancellationToken, Func<bool>?, Task<RelayResponse?>> send,
            Func<bool> sameConnection, Func<bool> allowed, CancellationToken ct)
        {
            var id = Guid.NewGuid();
            var changed = new RelayResponse { Message = "录像目标或登录会话已变更，已取消" };
            if (!allowed()) return changed;
            if (!jobs)
            {
                // A legacy agent computes its cutoff at the end of the wait. Wait on the host
                // so its command channel stays free and ask for the entire elapsed interval.
                if (after > 0) await Task.Delay(TimeSpan.FromSeconds(after), ct).ConfigureAwait(false);
                var legacy = await send(new { Cmd = "save", Button = tag, Hotkey = trigger,
                    X = before + after, Delta = 0 }, 60000, ct, allowed).ConfigureAwait(false);
                return legacy?.AuthorizationDenied == true || !allowed() ? changed : legacy;
            }
            bool pending = true;
            try
            {
                var reply = await send(new { Cmd = "saveStartV1", Button = tag, Hotkey = trigger,
                    X = before, Delta = after, RecordingId = id }, 4000, ct, allowed).ConfigureAwait(false);
                long started = Environment.TickCount64;
                bool exporting = false;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!sameConnection() || reply?.AuthorizationDenied == true) return changed;
                    if (reply == null) return new() { Message = "未收到录像任务回执" };
                    if (!reply.Ok)
                    {
                        if (reply.RecordingId != Guid.Empty && (reply.RecordingId != id || reply.SessionId != sid))
                            return new() { Message = "录像任务回执与请求不符" };
                        pending = false;
                        return allowed() ? reply : changed;
                    }
                    if (reply.RecordingId != id || reply.SessionId != sid)
                        return new() { Message = "录像任务回执与请求不符" };
                    if (!reply.RecordingPending)
                    {
                        pending = false;
                        return allowed() ? reply : changed;
                    }
                    // Only this bounded request waits. A short status query detects interruption
                    // during a long post-roll without holding the serialized sender open.
                    int remaining = (int)Math.Max(0, after * 1000L - (Environment.TickCount64 - started));
                    int delay = exporting ? 250 : Math.Min(remaining, 3000);
                    if (delay > 0) await Task.Delay(delay, ct).ConfigureAwait(false);
                    bool commit = !exporting && Environment.TickCount64 - started >= after * 1000L;
                    reply = await send(new { Cmd = "saveStatusV1", RecordingId = id, ExportRecording = commit },
                        4000, ct, allowed).ConfigureAwait(false);
                    exporting |= commit;
                }
            }
            finally
            {
                if (pending && sameConnection())
                {
                    using var cancel = new CancellationTokenSource(1500);
                    try { await send(new { Cmd = "saveCancelV1", RecordingId = id }, 4000, cancel.Token, sameConnection)
                        .ConfigureAwait(false); }
                    catch (Exception ex) when (ex is ObjectDisposedException or ChannelClosedException or OperationCanceledException) { }
                }
            }
        }

        /// <summary>单张截图（直接落盘，目录规范同录像）。</summary>
        public Task<RelayResponse?> ScreenshotAsync(string userTag, string trigger, int quality = 75)
            => SendAsync(new { Cmd = "shot", Button = userTag ?? "", Hotkey = trigger ?? "", X = quality }, 15000);

        internal async Task<SessionStillCapture.Frame> CaptureStillAsync(string accountId,
            System.Security.Principal.SecurityIdentifier owner, long logonTime, Func<bool> authorized, CancellationToken ct)
        {
            if (AgentPid <= 0 || AgentSessionLogon <= 0)
                throw new InvalidOperationException("当前通道没有可核验的会话代理，请让 SoulLink 重新投送。");
            if (!SupportsStillCapture)
                throw new InvalidOperationException("会话代理仍是旧版，请在 SoulLink 的投送设置中更新代理。");
            bool SameRelay() => string.Equals(AccountId, accountId, StringComparison.Ordinal)
                && AgentSessionLogon == logonTime && IsLiveNow() && ReferenceEquals(FindLiveBySession(SessionId), this)
                && WtsSessionQuery.ReadIdentity(SessionId)?.LogonTime == logonTime
                && MatchesFileDropPeer(owner, out uint pid) && pid == AgentPid;
            bool Allowed() => !ct.IsCancellationRequested && SameRelay() && QuickActionPlan.IsAuthorized(authorized);
            if (!Allowed()) throw new OperationCanceledException("会话或截图授权已变更。");

            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadWrite, System.Security.AccessControl.AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new System.Security.Principal.SecurityIdentifier(
                System.Security.Principal.WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl,
                System.Security.AccessControl.AccessControlType.Deny));
            string endpoint = SessionStillCapture.CreateEndpoint(PipeName);
            using var pipe = NamedPipeServerStreamAcl.Create(endpoint, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(SessionStillCapture.Limit);
            var request = new SessionStillCapture.Request(endpoint, accountId, SessionId, owner.Value, logonTime);
            var started = await SendAsync(new { Cmd = SessionStillCapture.Command, StillCapture = request },
                2000, deadline.Token, Allowed).ConfigureAwait(false);
            if (!Allowed() || started?.AuthorizationDenied == true)
                throw new OperationCanceledException("会话或截图授权已变更。");
            if (started?.Ok != true) throw new InvalidOperationException("目标代理暂时无法受理截图。");
            try
            {
                await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
                if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) || peer != AgentPid)
                    throw new UnauthorizedAccessException("无法核实截图代理。");
                return await SessionStillCapture.ReadFrameAsync(pipe, Allowed, deadline.Token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("目标 Windows 桌面未返回可用截图。请确认会话已解锁。");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException("等待目标代理截图超时。");
            }
        }

        /// <summary>取最近一帧并落盘（实时预览用）。Count=-1 表示最新帧。</summary>
        public Task<RelayResponse?> WriteLatestFrameAsync()
            => SendAsync(new { Cmd = "frame", Count = -1 }, 8000);
        public Task<RelayResponse?> WindowsAsync() => SendAsync(new { Cmd = "windows" });

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekNamedPipe(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,
            IntPtr buffer, uint bufferSize, IntPtr bytesRead, IntPtr bytesAvailable, IntPtr bytesRemaining);

        public void Dispose()
        {
            InputTrace.Write("RL_DISPOSE", "Stop 会话=" + SessionId + " 管道=" + PipeName
                + " IsConnected=" + IsConnected + " AgentPid=" + AgentPid
                + " BrokerBacked=" + BrokerBacked + " 调用方=" + InputTrace.Caller());
            if (_disposed) return;
            _disposed = true;
            Unregister(SessionId, this);
            try { _cts?.Cancel(); } catch { }

            // ★ 管道写出必须是“尽力而为且不阻塞”：代理已经挂掉时对命名管道
            //   WriteLine 会一直等到内核缓冲满才返回，调用线程（界面/重建路径）就会卡住。
            //   这里把两个收尾指令交给后台线程，Dispose 本身立刻返回。
            var writer = _writer;
            bool connected = IsConnected;
            if (writer != null && connected && _commandHandshakeComplete)
            {
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    InputTrace.Write("RL_SEND_EXIT", "向代理发 releaseall+exit 会话=" + SessionId);
                    try { writer.WriteLine(JsonSerializer.Serialize(new { Cmd = "releaseall" })); } catch { }
                    try { writer.WriteLine(JsonSerializer.Serialize(new { Cmd = "exit" })); } catch { }
                });
            }
            _requests.Writer.TryComplete();
            // Disposing the UI connection must not kill a guard that a newer desktop has taken over.
            if (_guarded && !RetiringForEngineUpdate && !RdpSessionOperation.IsDesktopExiting &&
                (!App.Config.Settings.UseBrokerChannel || App.Config.Settings.ManualAgentMode ||
                 !App.Config.Accounts.Exists(a => a.Id == AccountId && AccountScope.UsesLocalDelivery(a) &&
                    AccountScope.IsAllowed(a, App.Config) && a.UserName == UserName)))
                _ = RetireGuardAsync();
            if (!_guarded && BrokerBacked && AgentPid > 0 && !RetiringForEngineUpdate)
            {
                int pid = AgentPid, session = SessionId;
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    string traceCode;
                    try
                    {
                        // Legacy brokers kill their registered agent immediately on "stop".
                        // Let EOF close and flush this connection's recording off the UI thread.
                        if (RecordingShutdownPending)
                        {
                            await Task.Delay(3500).ConfigureAwait(false);
                            using var original = Process.GetProcessById(pid);
                            if (original.HasExited || original.SessionId != session ||
                                original.StartTime.ToUniversalTime() != _agentStartedUtc ||
                                WtsSessionQuery.ReadIdentity(session)?.LogonTime != _agentSessionLogon) return;
                        }
                        var resp = await BrokerProtocol.SendAsync(
                            new BrokerProtocol.Request { Command = "stop", Pid = pid, SessionId = session }, 2000)
                            .ConfigureAwait(false);
                        traceCode = resp == null ? "null" : (resp.Code + " " + resp.Message);
                    }
                    catch (Exception tex) { traceCode = "异常：" + tex.Message; }
                    InputTrace.Write("BROKER_STOP", "请求 stop 会话=" + session + " pid=" + pid + " 返回=" + traceCode);
                });
            }
            try { _eventPipe?.Dispose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            try { _reader?.Dispose(); } catch { }
            try { _writer?.Dispose(); } catch { }
            try { _cts?.Dispose(); } catch { }
            IsConnected = false;

            // ★ 通道断开也要通知：否则主界面会一直显示「通道就绪」，
            //   而实际上代理已经退出（反向的状态不同步，比"晚 3 秒"更误导）。
            BgiLogWatcher.NotifyChannelStateChanged();
        }
    }
}
