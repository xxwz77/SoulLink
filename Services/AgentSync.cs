using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    /// <summary>引擎（跨会话投送 Broker 通道）的 5 态。</summary>
    public enum EngineState
    {
        /// <summary>服务在跑且注入代理版本一致。</summary>
        Ready,
        /// <summary>服务未安装（首次使用）。</summary>
        NotInstalled,
        /// <summary>服务已安装但未运行。</summary>
        NotRunning,
        /// <summary>注入代理缺失或版本不一致。</summary>
        AgentNeedsUpdate,
        ServiceNeedsUpdate,
        ComponentsNeedUpdate,
        /// <summary>
        /// 引擎本身（服务 + 注入代理版本）正常，但**投送通道没有连着**。
        /// ★ 2026-11-24 P0-A：用户实测「界面一片绿，啥也用不了」——服务在跑、agent 版本对、
        ///   但 relay 管道已断/代理进程已死。原 Ready 判据完全不看「通道是否真的连着」。
        ///   此态必须渲染成**非绿**（琥珀），与「就绪」明确区分。
        /// </summary>
        ChannelDown,
        /// <summary>修复失败 / 状态异常。</summary>
        Error
    }

    /// <summary>
    /// 检查已安装的 Broker 与注入代理，并通过独立安装器应用组件更新。
    /// </summary>
    public static class AgentSync
    {
        public const string ServiceName = EngineComponentVersions.BrokerServiceName;
        public const string AgentFileName = "SoulLink.Agent.exe";

        /// <summary>
        /// ★ 2026-11-24 修「投送失败不反馈」：投送链路（RdpConsole 等）失败或手动重试时
        /// 触发，MainWindow 订阅后重新 Inspect 并渲染顶栏——引擎状态不再「只在启动检查一次」。
        /// </summary>
        public static event Action<string>? RecheckRequested;

        /// <summary>请求顶栏重查引擎状态（reason 进 Tooltip/日志）。</summary>
        public static void RequestRecheck(string reason)
        {
            try { RecheckRequested?.Invoke(reason); }
            catch { }
        }

        /// <summary>当前主程序 exe 路径。</summary>
        public static string SelfExe => SystemLauncher.ResolveSelfExe();

        /// <summary>当前主程序 FileVersion（如 "3.3.39.0"）。</summary>
        public static string SelfVersion
        {
            get
            {
                try { return FileVersionInfo.GetVersionInfo(SelfExe).FileVersion ?? ""; }
                catch { return ""; }
            }
        }

        /// <summary>发布包目录里的 agent（主程序同目录，拆分任务产出的独立 exe）。</summary>
        public static string SourceAgent
        {
            get
            {
                try
                {
                    string dir = Path.GetDirectoryName(SelfExe);
                    if (string.IsNullOrEmpty(dir)) dir = AppIdentity.ExeDir;
                    return Path.Combine(dir, AgentFileName);
                }
                catch { return Path.Combine(AppIdentity.ExeDir, AgentFileName); }
            }
        }

        /// <summary>安装目录里的 agent（Broker 固定路径，受 ACL 保护）。</summary>
        public static string TargetAgent => BrokerInstall.AgentExe;

        /// <summary>读某个 exe 的 AgentVersion（三级回退），缺失返回 ""。</summary>
        public static string AgentVersionOf(string path) => BrokerInstall.ReadAgentVersion(path) ?? "";

        /// <summary>
        /// 公开的 agent 判据结果：顶栏「就绪」与 Broker「AGENT_INVALID」必须同源。
        /// t2 / 调用方只读这里的 Passed/Source，禁止自己再算一套版本口径。
        /// </summary>
        public struct AgentVerdict
        {
            public bool Passed;
            public string ServiceVersion;   // 服务本体要求的版本（归一化后），空 = 无标识
            public string AgentVersion;     // 安装目录 agent 版本（归一化后），空 = 无标识
            public string Source;           // 判定依据来源（ValidAgent 内部三级回退命中的那级）
        }

        /// <summary>确认固定目录中的代理 PE 与版本标记一致，并满足升级最低要求。</summary>
        public static bool IsAgentCurrent => EngineComponentVersions.Read(TargetAgent, EngineComponentVersions.AgentFile) is { } installed
            && EngineComponentVersions.ReadMarker(BrokerInstall.VersionFileFor(TargetAgent)) == installed
            && EngineComponentVersions.MeetsMinimum(installed, RequiredAgentVersion);

        private static string SourceBroker => Path.Combine(Path.GetDirectoryName(SourceAgent)!, EngineComponentVersions.BrokerFile);

        internal static Version? RequiredAgentVersion => EngineComponentVersions.Higher(
            EngineComponentVersions.Higher(
                Version.TryParse(BrokerInstall.ReadRequiredAgentVersion(SelfExe), out var host) ? host : null,
                Version.TryParse(BrokerInstall.ReadRequiredAgentVersion(BrokerInstall.ServiceExe), out var service) ? service : null),
            EngineComponentVersions.Read(SourceAgent, EngineComponentVersions.AgentFile));

        internal static string ScheduledAgentPath => BrokerInstall.IsFixedTestPath(SelfExe) ? TargetAgent : SourceAgent;
        internal static Version? ScheduledAgentMinimum => Version.TryParse(BrokerInstall.ReadRequiredAgentVersion(SelfExe),
            out var minimum) ? minimum : null;

        internal static bool InstallingComponents => Volatile.Read(ref _installingComponents) != 0;
        private static int _installingComponents;
        private static readonly ConcurrentDictionary<string, RelayClient> PendingHandoffs = new(StringComparer.Ordinal);

        public static bool RequiresUpdate(EngineState state)
            => state is EngineState.AgentNeedsUpdate or EngineState.ServiceNeedsUpdate or EngineState.ComponentsNeedUpdate;

        /// <summary>最近一次 Inspect 的判据结果（默认 false）。t2 只读，不自行重算。</summary>
        public static AgentVerdict LastVerdict = new AgentVerdict();

        /// <summary>Broker 服务是否已安装；true 时 status 为当前状态。</summary>
        public static bool TryGetServiceStatus(out ServiceControllerStatus status)
        {
            status = ServiceControllerStatus.Stopped;
            try
            {
                using var sc = new ServiceController(ServiceName);
                status = sc.Status;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 自检：给出引擎 5 态 + 说明 + Tooltip（含主程序/agent 版本对比）。
        /// ★ 纯读取，不做任何写入、不弹任何提权。
        /// </summary>
        public static EngineState Inspect(out string detail, out string tooltip)
        {
            string selfVer = SelfVersion;
            string serviceVer = BrokerProtocol.ServerExeVersion();
            string? requiredRaw = BrokerInstall.ReadRequiredAgentVersion(BrokerInstall.ServiceExe);
            string? sourceRequired = BrokerInstall.ReadRequiredAgentVersion(SelfExe);
            if (BrokerProtocol.ParseVersion(sourceRequired) is { } sourceVersion
                && (BrokerProtocol.ParseVersion(requiredRaw) is not { } serviceMinimum || sourceVersion > serviceMinimum))
                requiredRaw = sourceRequired;
            string? agentRaw = BrokerInstall.TryReadAgentVersion(TargetAgent, out string agentSrc);
            string requiredVer = requiredRaw ?? "";
            string agentVer = agentRaw ?? "";
            bool verdict = IsAgentCurrent;
            var offeredBroker = EngineComponentVersions.Read(SourceBroker, EngineComponentVersions.BrokerFile);
            var offeredAgent = EngineComponentVersions.Read(SourceAgent, EngineComponentVersions.AgentFile);
            var installedBroker = EngineComponentVersions.ReadInstalledBroker(BrokerInstall.ServiceExe);
            bool brokerOld = !EngineComponentVersions.IsRegisteredBroker(BrokerInstall.ServiceExe)
                || !EngineComponentVersions.MeetsMinimum(installedBroker,
                    EngineComponentVersions.Higher(EngineComponentVersions.BrokerMinimum, offeredBroker));
            LastVerdict = new AgentVerdict { Passed = verdict && !brokerOld, ServiceVersion = serviceVer, AgentVersion = agentVer, Source = "文件版本/" + agentSrc };
            tooltip = "当前程序 " + (selfVer.Length > 0 ? selfVer : "?")
                    + " · 运行中的服务 " + (serviceVer.Length > 0 ? serviceVer : "未确认")
                    + " / 已安装 " + (installedBroker?.ToString(3) ?? "缺失") + " / 随包 " + (offeredBroker?.ToString(3) ?? "缺失")
                    + " · 注入代理 " + (agentVer.Length > 0 ? agentVer : "缺失") + " / 随包 " + (offeredAgent?.ToString(3) ?? "缺失")
                    + " · 最低代理版本 " + (requiredVer.Length > 0 ? requiredVer : "?");

            if (!TryGetServiceStatus(out var status))
            {
                detail = "首次使用，请安装服务";
                return EngineState.NotInstalled;
            }
            if (status == ServiceControllerStatus.Running)
            {
                if (!brokerOld && serviceVer.Length == 0 && !SystemLauncher.IsElevated)
                {
                    LastVerdict.Passed = false;
                    detail = "Windows 服务正在运行，当前权限无法确认其运行版本。请以管理员身份重新检测。";
                    return EngineState.Error;
                }
                brokerOld |= !Version.TryParse(serviceVer, out var runtimeBroker) || runtimeBroker != installedBroker;
            }
            var minimum = RequiredAgentVersion;
            bool staleRelay = RelayClient.ManagedRelays(brokerBacked: true).Any(
                relay => !EngineComponentVersions.MeetsMinimum(relay.RunningAgentVersion, minimum));
            verdict &= !staleRelay;
            LastVerdict.Passed = verdict && !brokerOld;
            if (brokerOld || !verdict)
            {
                detail = brokerOld && !verdict ? "Windows 服务与注入代理需要更新"
                    : brokerOld ? "Windows 服务需要更新" : "注入代理需要更新";
                if (staleRelay) detail += "。已有账号仍在使用较旧或无法确认版本的代理";
                if (!SystemLauncher.IsElevated) detail += "。请在设置中选择「更新引擎组件」并确认管理员授权。";
                return brokerOld && !verdict ? EngineState.ComponentsNeedUpdate
                    : brokerOld ? EngineState.ServiceNeedsUpdate : EngineState.AgentNeedsUpdate;
            }
            if (status != ServiceControllerStatus.Running)
            {
                detail = "服务已安装，但未运行（" + status + "）";
                return EngineState.NotRunning;
            }
            if (ReadPendingHandoffs(brokerBacked: true, minimum).Count > 0)
            {
                LastVerdict.Passed = false;
                detail = "有账号的新版代理尚未连接，请检查相关会话并重试。";
                return EngineState.AgentNeedsUpdate;
            }

            // ★ P0-A（2026-11-24）：「引擎就绪」必须同时反映「通道是否真的连着」。
            //   判据 = 服务 Running + agent 文件存在 + 版本通过（上面已全过）+ **至少一个已投送账号的 relay 通道 IsConnected**。
            //   · 信号 = RelayClient.GetLiveSessions()：投送成功 Register() 且 IsConnected==true 的会话集合（断开即 Unregister）。
            //   · 没有配置自动投送账号（AutoConnectAccountIds 为空）→ 无从判断通道，仍按 Ready（纯手动场景不算 ChannelDown）。
            //   · 配置了自动投送、但连一个活通道都没有 → ChannelDown（引擎在跑，但通道断了/代理死了）。
            //   纯读取：RelayClient 是进程内静态注册表，O(会话数)、0 子进程、0 命名管道枚举。
            if (HasConfiguredAutoDeploy() && !HasAnyLiveChannel())
            {
                detail = "引擎在跑，但投送通道未建立（代理可能已退出）";
                return EngineState.ChannelDown;
            }

            detail = "就绪";
            return EngineState.Ready;
        }

        internal static EngineState InspectScheduledAgent(out string detail, out string tooltip)
        {
            var version = EngineComponentVersions.Read(ScheduledAgentPath, EngineComponentVersions.AgentFile);
            var minimum = ScheduledAgentMinimum;
            tooltip = "随当前程序投送的代理 " + (version?.ToString(3) ?? "无法确认")
                + " · 最低代理版本 " + (minimum?.ToString(3) ?? "未声明");
            if (!EngineComponentVersions.MeetsMinimum(version, minimum))
            {
                detail = "计划任务代理缺失或低于最低版本，请安装当前版本的完整程序包。";
                return EngineState.AgentNeedsUpdate;
            }
            if (RelayClient.ManagedRelays(brokerBacked: false).Any(relay =>
                    !EngineComponentVersions.MeetsMinimum(relay.RunningAgentVersion, minimum))
                || ReadPendingHandoffs(brokerBacked: false, minimum).Count > 0)
            {
                detail = "已有账号的计划任务代理版本过低或等待重新连接。";
                return EngineState.AgentNeedsUpdate;
            }
            if (HasConfiguredAutoDeploy() && !HasAnyLiveChannel())
            {
                detail = "计划任务代理可投送，账号通道尚未连接。";
                return EngineState.ChannelDown;
            }
            detail = "计划任务代理组件已就绪。";
            return EngineState.Ready;
        }

        internal static Task<(bool ok, string message)> RepairScheduledAgentsAsync() => Task.Run(async () =>
        {
            if (Interlocked.CompareExchange(ref _updating, 1, 0) != 0)
                return (false, "正在处理引擎组件，请稍后重试。");
            try
            {
                string agent = ScheduledAgentPath;
                var minimum = ScheduledAgentMinimum;
                if (!EngineComponentVersions.MeetsMinimum(EngineComponentVersions.Read(agent, EngineComponentVersions.AgentFile), minimum))
                    return (false, "计划任务代理缺失或低于最低版本，请安装当前版本的完整程序包。");
                var retired = ReadPendingHandoffs(brokerBacked: false, minimum);
                bool incomplete = false;
                Volatile.Write(ref _installingComponents, 1);
                try
                {
                    var managed = RelayClient.ManagedRelays(brokerBacked: false);
                    incomplete = !await RetireAgentsAsync(managed, agent, minimum, allManaged: false, retired).ConfigureAwait(false);
                }
                finally
                {
                    Volatile.Write(ref _installingComponents, 0);
                    foreach (var relay in retired)
                        if (!await RestoreAgentAsync(relay).ConfigureAwait(false)) incomplete = true;
                }
                RequestRecheck("计划任务代理交接检查结束");
                return incomplete
                    ? (false, "有账号的计划任务代理尚未换代，请检查会话与当前权限后重试。")
                    : (true, "计划任务代理版本已确认。");
            }
            catch (Exception ex)
            {
                LogBus.Warn("计划任务代理升级失败", ex.GetType().Name);
                return (false, "无法完成计划任务代理换代，请检查会话后重试。");
            }
            finally { Interlocked.Exchange(ref _updating, 0); }
        });

        private static List<RelayClient> ReadPendingHandoffs(bool brokerBacked, Version? minimum)
        {
            var remaining = new List<RelayClient>();
            foreach (var pending in PendingHandoffs)
            {
                var retired = pending.Value;
                if (retired.BrokerBacked != brokerBacked) continue;
                var account = App.Config.Accounts.Find(candidate => candidate.Id == pending.Key);
                if (account == null || !AccountScope.IsAllowed(account, App.Config)
                    || !string.Equals(account.UserName, retired.UserName, StringComparison.OrdinalIgnoreCase)
                    || WtsSessionQuery.ReadIdentity(retired.SessionId) is { } login && login.LogonTime != retired.AgentSessionLogon
                    || RelayClient.FindLiveForAccount(account, retired.SessionId, out _) is { } replacement
                        && !ReferenceEquals(replacement, retired) && replacement.BrokerBacked == brokerBacked
                        && EngineComponentVersions.MeetsMinimum(replacement.RunningAgentVersion, minimum))
                    PendingHandoffs.TryRemove(pending);
                else
                    remaining.Add(retired);
            }
            return remaining;
        }

        /// <summary>是否配置了自动投送账号（AutoConnectAccountIds 非空）。纯读配置。</summary>
        private static bool HasConfiguredAutoDeploy()
        {
            try { return App.Config.Settings.AutoConnectAccountIds?.Count > 0; }
            catch { return false; }
        }

        /// <summary>是否至少有一条「真的活着」的 relay 通道（IsConnected + AgentPid 存活）。纯读进程内注册表。</summary>
        private static bool HasAnyLiveChannel()
        {
            try { return RelayClient.CountLiveChannels() > 0; }
            catch { return false; }
        }

        public static Task<(bool ok, string message)> RepairAsync(bool allowElevation = true)
            => Task.Run(() => UpdateComponentsAsync(allowElevation));

        internal static Task<(bool ok, string message)> InstallBrokerAsync()
            => Task.Run(async () =>
            {
                if (Interlocked.CompareExchange(ref _updating, 1, 0) != 0)
                    return (false, "正在处理引擎组件，请稍后重试。");
                try
                {
                    string exe = SelfExe;
                    string setup = Path.Combine(Path.GetDirectoryName(exe)!, "tools", "SoulLink.BrokerSetup.exe");
                    if (!File.Exists(setup)) return (false, "缺少引擎安装工具，请使用完整程序包。");
                    int exit = await RunInstallerAsync(setup, exe, SystemLauncher.IsElevated, "--install").ConfigureAwait(false);
                    if (exit != 0) return (false, InstallerFailure(exit));
                    var state = Inspect(out string detail, out _);
                    if (state is EngineState.Ready or EngineState.ChannelDown)
                    {
                        RequestRecheck("Broker 已启动并确认运行版本");
                        return (true, "Windows 服务已启动。");
                    }
                    if (state == EngineState.Error && !SystemLauncher.IsElevated
                        && TryGetServiceStatus(out var running) && running == ServiceControllerStatus.Running)
                    {
                        RequestRecheck("安装工具已确认 Windows 服务启动");
                        return (true, "安装工具已确认服务启动。请以管理员身份运行主程序以使用投送。");
                    }
                    return (false, detail);
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    return (false, "已取消管理员授权。");
                }
                catch (Exception ex)
                {
                    LogBus.Warn("引擎安装失败", ex.GetType().Name);
                    return (false, "无法安装或启动引擎组件，请查看安装日志。");
                }
                finally { Interlocked.Exchange(ref _updating, 0); }
            });

        private static int _updating;

        internal static Task<(bool ok, string message)> StartInstalledBrokerAsync()
            => Task.Run(StartInstalledBroker);

        private static (bool ok, string message) StartInstalledBroker()
        {
            if (!SystemLauncher.IsElevated) return (false, "请以管理员身份运行后启动服务。");
            if (Interlocked.CompareExchange(ref _updating, 1, 0) != 0)
                return (false, "正在处理引擎组件，请稍后重试。");

            try
            {
                var state = Inspect(out _, out _);
                if (state is EngineState.Ready or EngineState.ChannelDown) return (true, "Broker 服务已在运行。");
                if (RequiresUpdate(state)) return (false, "请先更新引擎组件，再启动服务。");
                if (state != EngineState.NotRunning || !EngineComponentVersions.IsRegisteredBroker(BrokerInstall.ServiceExe))
                    return (false, "服务未安装或注册路径与安装目录不一致，请检查服务安装情况。");

                using var service = new ServiceController(ServiceName);
                var status = service.Status;
                if (status == ServiceControllerStatus.Running)
                    return BrokerProtocol.CheckServiceVersion(BrokerProtocol.ServerExeVersion()).ok
                        ? (true, "Broker 服务已在运行。")
                        : (false, "服务正在运行，尚无法确认加载版本。请重新检测引擎。");
                if (status == ServiceControllerStatus.Stopped)
                {
                    if (service.StartType == ServiceStartMode.Disabled)
                        return (false, "Broker 服务已被禁用，请在 Windows 服务中核对启动类型。");
                    try { service.Start(); }
                    catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1056 })
                    {
                        // SCM 已接受另一实例的启动请求，等待同一个服务即可。
                    }
                }
                else if (status != ServiceControllerStatus.StartPending)
                {
                    return (false, "Broker 当前状态为 " + status + "，暂不能启动。");
                }
                service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                if (EngineComponentVersions.ReadInstalledBroker(BrokerInstall.ServiceExe) is not { } installed
                    || !WaitForBrokerRuntime(installed))
                    return (false, "服务已启动，尚无法确认加载版本。请查看 Broker 日志后重试。");
                return (true, "Broker 服务已启动。");
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                return (false, "等待 Broker 服务启动超时，请查看 Windows 事件查看器中的系统日志。");
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                var nativeError = (ex as Win32Exception) ?? (ex.InnerException as Win32Exception);
                return (false, "启动 Broker 服务失败：" + (nativeError == null
                    ? ex.Message : $"Windows 错误 {nativeError.NativeErrorCode}，{nativeError.Message}"));
            }
            finally { Interlocked.Exchange(ref _updating, 0); }
        }

        private static async Task<(bool ok, string message)> UpdateComponentsAsync(bool allowElevation)
        {
            if (Interlocked.CompareExchange(ref _updating, 1, 0) != 0)
                return (false, "正在更新引擎组件。");
            try
            {
                var state = Inspect(out _, out _);
                var awaiting = ReadPendingHandoffs(brokerBacked: true, RequiredAgentVersion);
                if (awaiting.Count > 0 && IsAgentCurrent)
                {
                    foreach (var relay in awaiting)
                        await RestoreAgentAsync(relay).ConfigureAwait(false);
                    state = Inspect(out _, out _);
                    if (ReadPendingHandoffs(brokerBacked: true, RequiredAgentVersion).Count > 0)
                        return (false, "有账号的旧代理还未退出或新版尚未接回，请检查对应会话仍在线后重试。");
                }
                if (!RequiresUpdate(state))
                    return state switch
                    {
                        EngineState.Error => (false, "尚无法核验运行中的服务，请以管理员身份重新检测。"),
                        EngineState.NotInstalled => (false, "请先在设置中安装 Windows 服务。"),
                        EngineState.NotRunning => (true, "组件版本符合要求，Windows 服务当前已停止。"),
                        _ => (true, "引擎组件已是最新。")
                    };
                bool elevated = SystemLauncher.IsElevated;
                if (!elevated && !allowElevation) return (false, "需要管理员权限才能更新引擎组件。");
                string exe = SelfExe;
                string setup = Path.Combine(Path.GetDirectoryName(exe)!, "tools", "SoulLink.BrokerSetup.exe");
                if (!File.Exists(setup)) return (false, "缺少引擎更新工具，请使用完整程序包。");
                Volatile.Write(ref _installingComponents, 1);
                int exit;
                var retired = new List<RelayClient>();
                bool handoffIncomplete = false;
                try
                {
                    exit = await RunInstallerAsync(setup, exe, elevated).ConfigureAwait(false);
                    if (exit is 0 or 6)
                    {
                        if (!IsAgentCurrent)
                            return (false, "安装目录中的注入代理仍低于最低版本，请更新主程序或使用完整包。");
                        var managed = RelayClient.ManagedRelays(brokerBacked: true);
                        var running = EngineComponentVersions.RunningInstalledAgents(TargetAgent);
                        var managedPids = managed.Select(relay => relay.AgentPid).ToHashSet();
                        bool restartBroker = exit == 6 && managed.Count > 0
                            && EngineComponentVersions.AllAgentsManaged(running.Keys, managedPids);
                        handoffIncomplete = !await RetireAgentsAsync(managed, TargetAgent, RequiredAgentVersion,
                            allManaged: restartBroker, retired).ConfigureAwait(false);
                        if (restartBroker && !handoffIncomplete)
                            exit = await RunInstallerAsync(setup, exe, elevated).ConfigureAwait(false);
                    }
                }
                finally
                {
                    Volatile.Write(ref _installingComponents, 0);
                    foreach (var relay in retired)
                        if (!await RestoreAgentAsync(relay).ConfigureAwait(false)) handoffIncomplete = true;
                }
                RequestRecheck("引擎组件升级检查结束");
                if (exit != 0) return (false, InstallerFailure(exit));
                if (handoffIncomplete) return (false, "组件已安装，有账号的新版代理尚未确认。请检查对应会话仍在线并重试投送。");
                var afterUpdate = Inspect(out _, out _);
                if (RequiresUpdate(afterUpdate) || afterUpdate is EngineState.Error or EngineState.NotInstalled)
                    return (false, "尚未确认引擎达到要求，请查看安装日志后重试。");
                if (afterUpdate == EngineState.NotRunning)
                    return (true, "组件已更新，Windows 服务当前已停止。");
                return (true, "引擎组件已更新，已确认重新投送的代理版本。");
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, "已取消管理员授权。");
            }
            catch (Exception ex)
            {
                LogBus.Warn("引擎组件更新失败", ex.Message);
                return (false, "暂时无法更新引擎组件，稍后会重试。");
            }
            finally { Interlocked.Exchange(ref _updating, 0); }
        }

        private static async Task<int> RunInstallerAsync(string setup, string exe, bool elevated, string action = "--update")
        {
            var start = new ProcessStartInfo(setup)
            {
                UseShellExecute = true,
                Verb = elevated ? "" : "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            start.ArgumentList.Add(action);
            start.ArgumentList.Add(exe);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动引擎更新工具。");
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }

        private static string InstallerFailure(int exit) => exit switch
        {
            6 => "Windows 服务仍有其他代理、命令正在用，或无法独占确认其维护状态。请在活动通道释放后重试。",
            7 => "代理包的版本标记无效，请重新下载完整程序包。",
            8 => "服务注册路径与受管目录不符，请在 Windows 服务中核对安装。",
            9 => "随包组件低于客户端或现有服务的最低版本，请使用更新的完整程序包。",
            _ => "引擎组件更新失败（退出码 " + exit + "），请查看安装日志后重试。"
        };

        private static async Task<bool> RestoreAgentAsync(RelayClient relay)
        {
            try
            {
                return relay.RestoreAfterEngineUpdate != null
                    && await relay.RestoreAfterEngineUpdate(relay).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogBus.Warn("更新后未能恢复账号通道", "会话 " + relay.SessionId + " · " + ex.GetType().Name);
                return false;
            }
        }

        private static async Task<bool> RetireAgentsAsync(List<RelayClient> managed, string path, Version? minimum,
            bool allManaged, List<RelayClient> retired)
        {
            var running = EngineComponentVersions.RunningInstalledAgents(path);
            var managedPids = managed.Select(relay => relay.AgentPid).ToHashSet();
            bool completed = true;
            foreach (var relay in managed)
            {
                if (!allManaged && EngineComponentVersions.MeetsMinimum(relay.RunningAgentVersion, minimum)) continue;
                if (running.Any(item => !managedPids.Contains(item.Key) && (item.Value == relay.SessionId || item.Value == 0)))
                {
                    completed = false;
                    continue;
                }
                bool exited = await relay.RetireForEngineUpdateAsync().ConfigureAwait(false);
                if (exited || relay.RetiringForEngineUpdate && !relay.IsLiveNow())
                {
                    retired.Add(relay);
                    if (relay.AccountId is { Length: > 0 } id) PendingHandoffs[id] = relay;
                }
                if (!exited) completed = false;
            }
            return completed;
        }

        private static bool WaitForBrokerRuntime(Version installed)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(8))
            {
                if (EngineComponentVersions.ReadRunningBroker(BrokerInstall.ServiceExe) == installed) return true;
                Thread.Sleep(200);
            }
            return false;
        }
    }
}
