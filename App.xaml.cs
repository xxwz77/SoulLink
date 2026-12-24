using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink
{
    public partial class App : Application
    {
        public static AppConfig Config { get; private set; } = new AppConfig();

        /// <summary>
        /// 配置被**外部**修改后触发（目前唯一来源：网页端 /api/settings）。
        ///
        /// ★★ 为什么要有它（2026-11-22 用户反馈）★★
        ///    「我在网页设置之后，应用里没变」
        ///
        ///   网页写的是同一个 App.Config.Settings，但已经打开的控件
        ///   不会自己重读 —— 界面停在旧值上。而"切页才刷新"也不够：
        ///   用户可能就停在这一页不动，永远看不到变化。
        ///
        ///   所以改成**推**：写配置的地方主动喊一声，订阅者自己刷新。
        ///   事件在 UI 线程上抛（调用方负责切线程），订阅者可以直接改控件。
        /// </summary>
        public static event Action? SettingsChanged;

        /// <summary>由修改配置的一方调用，通知界面刷新。</summary>
        public static void NotifySettingsChanged()
        {
            try { SettingsChanged?.Invoke(); } catch { }
        }

        /// <summary>启动阶段面包屑，出问题时第一手线索。</summary>
        public static void Breadcrumb(string step) => ApplicationLog.Write("boot", step);
        public static string[] StartArgs { get; private set; } = Array.Empty<string>();
        internal static LoginStartup? LoginSequence { get; private set; }
        internal static StartupRdpQueue StartupRdp { get; private set; } = new(0);
        public static bool QuietStart { get; private set; }
        /// <summary>启动时要直接打开的页面（--page）. </summary>
        public static string StartupPage { get; private set; } = "";

        private TrayIcon? _tray;
        private Mutex? _instanceMutex;
        private MainWindow? _window;
        private bool _exitRequested;
        private InvokeRequest? _startupRequest;
        private IDisposable? _logMaintenance;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        internal static bool SkipAutomaticEngineSync =>
            Environment.GetEnvironmentVariable("SOULLINK_DEV_SKIP_ENGINE_SYNC") == "1" &&
            File.Exists(Path.Combine(AppContext.BaseDirectory, ".soullink-dev"));

        private static void ConfigureLoginStartup(bool uiOnly)
        {
            var boot = Config.Settings;
            StartupRdp = StartupRdpQueue.ForLaunch(boot.StartupRdpSpacingSeconds, SkipAutomaticEngineSync,
                AppIdentity.Name, Path.GetFileName(Environment.ProcessPath), StartArgs);
            LoginSequence = LoginStartup.Create(StartArgs, uiOnly && boot.CheckUpdatesBeforeAutoConnect,
                boot.StartupUpdateTimeoutSeconds);
        }

        internal static async Task PrepareRdpForBgiAsync(Relay.SessionExplorer.Binding binding, Func<bool>? authorize,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Current is not App app || app.Dispatcher.HasShutdownStarted || binding.SessionId == SessionService.CurrentSessionId ||
                authorize?.Invoke() == false) return;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(9));
            var token = deadline.Token;
            Task Prepare() => app._window?.ConsoleView.PrepareRdpForBgiAsync(binding, token) ?? Task.CompletedTask;
            try
            {
                var wake = app.Dispatcher.CheckAccess() ? Prepare()
                    : app.Dispatcher.InvokeAsync(Prepare, DispatcherPriority.Normal, token).Task.Unwrap();
                await wake.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (!app.Dispatcher.HasShutdownStarted)
                    ApplicationLog.Write("BGI", "启动前未在时限内确认 FreeRDP 画面恢复，继续启动检查", binding.SessionId.ToString());
            }
        }

        private bool _nativeRdpStandalonePreview;
        internal const string ElevatedRestartWaitSwitch = "--wait-for-elevated-restart";

        // External WPF test hosts construct App for its resources. Pumping the dispatcher
        // also raises Startup, but must never launch a second desktop or run migrations.
        private static bool IsResourceHost => System.Reflection.Assembly.GetEntryAssembly() != typeof(App).Assembly;

        protected override async void OnStartup(StartupEventArgs e)
        {
            if (IsResourceHost)
            {
                base.OnStartup(e);
                return;
            }
#if COOP_STANDALONE_CLIENT
            if (IsCoopClient)
            {
                base.OnStartup(e);
                StartCoopClient(e.Args);
                return;
            }
#endif
            if (e.Args is [NativeRdpWorkerSwitch, ..])
            {
                _nativeRdpStandalonePreview = true;
                await RunNativeRdpWorkerStartupAsync(e.Args);
                return;
            }
            if(TryStartNativeStartupQa(e))return;
            if(TryStartMainUiQa(e))return;
            string[] startupArgs = e.Args;
            if (startupArgs is [ElevatedRestartWaitSwitch, var oldPid, var oldStart, .. var launchArgs])
            {
                if (!int.TryParse(oldPid, out int pid) || pid <= 0 ||
                    !long.TryParse(oldStart, out long start) || start <= 0 ||
                    !await WaitForElevatedRestartAsync(pid, start))
                {
                    ApplicationLog.WriteCritical("rdp-native-startup", "stage=elevated-restart result=predecessor-wait-failed");
                    Shutdown(1);
                    return;
                }
                startupArgs = launchArgs;
            }
            var commandArgs = RdpCommand.WithoutIdentity(startupArgs);
            if (commandArgs.Length > 0 && commandArgs[0].Equals(RdpCommand.Verb, StringComparison.OrdinalIgnoreCase))
            {
                Shutdown(await RunRdpCommandLineAsync(commandArgs));
                return;
            }
            RdpCommandHost = commandArgs is [RdpCommand.HostSwitch];
            if(e.Args is ["--native-rdp-dev-endurance" or "--native-rdp-dev-endurance-output" or
                "--native-rdp-dev-endurance-geometry" or "--native-a2-dev-preview" or "--native-a3-dev-preview"])
            {
                _nativeRdpStandalonePreview=true;
                base.OnStartup(e);
#if NATIVE_RDP_STANDALONE_PREVIEWS
                ShutdownMode=ShutdownMode.OnLastWindowClose;
                MainWindow=e.Args[0] switch
                {
                    "--native-a2-dev-preview"=>new AppA2NativePreview(new ConfigStore.FirstPartyA2PreviewCredentials(),
                        new A2ReviewedPreviewModule(()=>A3PinnedNativeBundle.OpenA2(
                            Path.Combine(AppContext.BaseDirectory,"rdp-native-a2-reviewed")))),
                    "--native-a3-dev-preview"=>new AppA3NativePreview(new ConfigStore.FirstPartyA3PreviewCredentials(),
                        Path.Combine(AppContext.BaseDirectory,"rdp-native-a3-reviewed")),
                    _=>OpenNativeEndurancePreview(e.Args[0])
                };
                MainWindow.Show();
#else
                Shutdown(2);
#endif
                return;
            }

            Controls.KeyboardFocusPresentation.Install();
            if (e.Args is ["--bgi-queue", var queuePipe, var queueParent] && int.TryParse(queueParent, out int parentPid))
            {
                Shutdown(await BgiQueueDispatcher.RunInSessionAsync(queuePipe, parentPid));
                return;
            }

            // ★ 名字叫 SoulLink.Agent.exe 的副本是"手动代理"，双击即用：
            //   没有显式参数时自动进入 --agent，用户不需要记参数。
            //   （Broker 安装时会把 SoulLink.exe 复制一份改名为 SoulLink.Agent.exe 并改写清单为 asInvoker）
            if ((e.Args == null || e.Args.Length == 0)
                && Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "")
                    .Equals("SoulLink.Agent", StringComparison.OrdinalIgnoreCase))
            {
                ApplicationLog.ConfigureProcess("agent");
                int agentCode = 1;
                try { agentCode = ManualAgent.Run(Array.Empty<string>()); }
                catch (Exception ex) { ApplicationLog.WriteCritical("crash", ex.ToString()); }
                Shutdown(agentCode);
                return;
            }

            if (e.Args.Length > 0 && e.Args[0].Equals("--broker-setup", StringComparison.OrdinalIgnoreCase))
            {
                new BrokerWindow().Show(); return;
            }
            if (e.Args.Length > 0 && e.Args[0].Equals("--broker", StringComparison.OrdinalIgnoreCase))
            {
                try { await BrokerService.RunAsync(_cts.Token); }
                catch (Exception ex) { BrokerService.Trace("FATAL", ex.ToString()); }
                return;
            }
            // ★ 先分流 relay 模式：目标会话里的注入代理是纯后台进程，
            //   不建托盘、不建窗口、不碰配置，直接把线程交给管道循环。
            //   放在 base.OnStartup 之前，确保没有任何 UI 动作先跑起来。
            // SYSTEM 引导模式：由计划任务以 SYSTEM 拉起，负责把目标程序投进目标会话。
            // 同样必须在任何 UI 动作之前分流。
            if (e.Args != null
                && e.Args.Length >= 1
                && e.Args[0].Equals("--system-run", StringComparison.OrdinalIgnoreCase))
            {
                // The scheduled bootstrap runs as SYSTEM. Keep its own diagnostics under the engine installation.
                ApplicationLog.Configure(BrokerInstall.Root);
                ApplicationLog.ConfigureProcess("system-launcher");
                int code = 1;
                try { code = SystemLauncher.RunBootstrap(e.Args); }
                catch (Exception ex) { ApplicationLog.WriteCritical("crash", ex.ToString()); }
                Shutdown(code);
                return;
            }

            // ★ 手动代理：用户在目标会话里双击启动，自动寻找宿主管道。
            //   与自动投送并存，互不影响；它不走提权、不走服务、不走计划任务。
            if (e.Args != null
                && e.Args.Length >= 1
                && e.Args[0].Equals("--agent", StringComparison.OrdinalIgnoreCase))
            {
                ApplicationLog.ConfigureProcess("agent", useHostRoot: true);
                int code = 1;
                try { code = ManualAgent.Run(e.Args); }
                catch (Exception ex) { ApplicationLog.WriteCritical("crash", ex.ToString()); }
                Shutdown(code);
                return;
            }

            if (e.Args != null
                && e.Args.Length >= 1
                && e.Args[0].Equals("--relay", StringComparison.OrdinalIgnoreCase))
            {
                ApplicationLog.ConfigureProcess("agent", useHostRoot: true);
                try
                {
                    Relay.RelayAgent.Run(e.Args);
                }
                catch (Exception ex) { ApplicationLog.WriteCritical("crash", ex.ToString()); }
                Shutdown(0);
                return;
            }

            if (Environment.ProcessPath is { } executable &&
                AppIdentity.RestoreDefaultPathsAfterUpdate(startupArgs, executable, AppIdentity.LegacyConfigDir))
                Breadcrumb("Restored default configuration paths after update");

            base.OnStartup(e);

            // ★ 用户要求：关闭应用就必须立刻停止所有自动化。
            //   原来没有 OnExit，调度器的后台 Task 会继续跑完一个流程
            //   （用户实测：点了关闭，流程还在执行）。
            Exit += (_, __) =>
            {
                _logMaintenance?.Dispose();
                Services.AccountSessionSlimming.Stop();
                try { Services.AccountStateCenter.Stop(); } catch { }
                try { Services.DesktopPlugins.Shutdown(); } catch { }
                try { Services.RouteRepository.SetEnabled(false); } catch { }
                try { Services.RouteUpdateSchedulerHost.Shutdown(); } catch { }
                // ★ 3.3.45：WebHost.Stop 会一并停掉回环 WebServer 与独立服务子进程，
                //   不留孤儿进程占着对外端口。
                try { Services.WebHost.Stop(); } catch { }
                // ★ 3.3.41 排空运行记录写队列（有界 2 秒），保证最后一次入队不丢。
                try { ExceptionFeedback.Stop(); } catch { }
                try { Services.RunRecordHost.Shutdown(applicationExit: true); } catch { }
            };

            DispatcherUnhandledException += (_, args) =>
            {
                bool quotaError = UiMessageQuotaDiagnostics.TryLog(args.Exception);
                AppendErrorLog("UI", args.Exception);
                if (!quotaError)
                    LogBus.Error("未处理异常：" + args.Exception.Message, args.Exception.StackTrace ?? "");
                args.Handled = true;
            };

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                ApplicationLog.WriteCritical("error", "[AppDomain] " + args.ExceptionObject);
            };

            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                AppendErrorLog("Task", args.Exception);
                args.SetObserved();
            };

            // 后创建的窗口、原生浮层和菜单统一绑定当前主题；不改系统文件选择器与 RDP 内容。
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((_, args) =>
                {
                    if (args.Source is Window window) ThemeManager.ApplyWindow(window);
                }));

            // ★ 自检：把模块目录的实际内容写进 boot.log。
            //   之前多次出现"源码里有、界面没有"，靠猜排查浪费太多时间，
            //   这里直接输出权威结果，一看日志就知道到底注册了哪些。
            try
            {
                var all = Models.FlowNodeCatalog.All();
                var trig = Models.FlowNodeCatalog.ByKind(Models.FlowNodeKind.Trigger);
                var cond = Models.FlowNodeCatalog.ByKind(Models.FlowNodeKind.Condition);
                Breadcrumb("automation-ui: chinese-v2 modules=" + all.Count + " conditions=" + cond.Count
                         + " actions=" + Models.FlowNodeCatalog.ByKind(Models.FlowNodeKind.Action).Count
                         + " daily-finish=" + Models.FlowNodeCatalog.ByKind(Models.FlowNodeKind.Terminate).Count);
                foreach (var d in cond) Breadcrumb("  C " + d.Type + " " + d.Title);

                // ★ 端口布局标记（Bug 2/3 的判定依据）：
                //   "源码改了但看的是旧窗口"反复扯不清，加一行版本标记，
                //   启动后 grep 得到就是新版；grep 不到就说明跑的是旧 exe。
                Breadcrumb("automation-ports: input-top output-bottom; explicit-hint=full-reason click-to-select");

                string err = Models.FlowNodeCatalog.LastAddError;
                if (!string.IsNullOrWhiteSpace(err))
                    foreach (var line in err.Split('\n'))
                        if (line.Trim().Length > 0) Breadcrumb("  ADD-FAIL " + line.Trim());
            }
            catch (Exception ex)
            {
                Breadcrumb("catalog self-check FAILED: " + ex.GetType().Name + " " + ex.Message);
            }
            StartArgs = startupArgs;
            try { Config = ConfigStore.Load(); }
            catch (ConfigReadException ex)
            {
                if (RdpCommandHost)
                {
                    Breadcrumb("RDP 命令宿主无法读取配置");
                    Shutdown(1);
                    return;
                }
                MessageBox.Show("无法读取原配置，已停止启动以保留文件。\n\n" + ex.ConfigPath,
                    "SoulLink 配置读取失败", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
            ExceptionFeedback.Initialize();
            ThemeManager.Apply();

            Breadcrumb("config loaded: " + ConfigStore.ConfigPath);

            // 清理上次被强杀时遗留的投送任务与临时文件（正常退出会自行删除）。
            // ★ t2 启动优化：SweepTasks 同步跑 schtasks.exe /query，实测约 1.3s，挪后台不挡启动。
            if (!RdpCommandHost) _ = Task.Run(() => { try { Services.LaunchSweeper.Sweep(); } catch { } });

            // ★ 2.21.2：启动时按设置清理过期的备份与缓存。
            //   放后台线程：清理 872 MB 级目录可能要几秒，不能挡启动。
            //   只在「用户设了限制」时才动，不限制就完全跳过（避免误删）。
            _ = Task.Run(() =>
            {
                try
                {
                    int keep = Config.Settings.BgiBackupKeep;
                    if (keep > 0)
                    {
                        int n1 = Services.BgiUpdater.PruneBackups(keep);
                        int n2 = Services.RouteUpdater.PruneBackups(keep);
                        if (n1 + n2 > 0)
                            LogBus.Info("启动清理：旧备份", "共清理 " + (n1 + n2) + " 份");
                    }

                    int days = Config.Settings.RouteCacheKeepDays;
                    if (days > 0)
                    {
                        int n3 = Services.RouteUpdater.PruneCache(days);
                        if (n3 > 0)
                            LogBus.Info("启动清理：过期缓存", n3 + " 个文件（超过 " + days + " 天）");
                    }
                }
                catch { }
            });

            var parsed = CommandLine.Parse(RdpCommandHost ? Array.Empty<string>() : StartArgs);
            QuietStart = parsed.WantsQuiet;

            if (parsed.WantsHelp)
            {
                ShowHelp();
                Shutdown(0);
                return;
            }

            bool uiOnly = parsed.Verb.Length == 0 && parsed.Options.Count > 0 &&
                          parsed.Options.Keys.All(k =>
                              k.Equals("autostart", StringComparison.OrdinalIgnoreCase) ||
                              k.Equals("autostart-resume", StringComparison.OrdinalIgnoreCase) ||
                              k.Equals("page", StringComparison.OrdinalIgnoreCase) ||
                              k.Equals("show", StringComparison.OrdinalIgnoreCase) ||
                              k.Equals("quiet", StringComparison.OrdinalIgnoreCase) ||
#if NATIVE_A3_TAB_GFX_DIAGNOSTIC
                              k.Equals(A3TabGraphicsDiagnostic.OptionName, StringComparison.Ordinal) ||
#endif
                              // ★ 纯诊断开关：--verbose-log 只影响日志级别，
                              //   必须仍然启动界面。以前它被当成业务选项，
                              //   进程走命令模式执行完就退出，等于"文档里的开关根本不能用"。
                              k.Equals("verbose-log", StringComparison.OrdinalIgnoreCase));

            ConfigureLoginStartup(uiOnly);
            if (uiOnly && (parsed.Options.ContainsKey("autostart") || parsed.Options.ContainsKey("autostart-resume")))
                ApplicationLog.Write("app", LoginSequence == null
                    ? "startup_update stage=login result=skipped reason=not_enabled"
                    : $"startup_update stage=login result=enabled resume={LoginSequence.Resumed} timeout_s={LoginSequence.Timeout.TotalSeconds:0}");
            else if (Config.Settings.CheckUpdatesBeforeAutoConnect && parsed.Verb.Length == 0 && !RdpCommandHost)
                ApplicationLog.Write("app", "startup_update stage=login result=skipped reason=no_login_marker");
            if (uiOnly)
                StartupPage = parsed.Options.TryGetValue("page", out var pg) ? pg.ToLowerInvariant() : "";

            if (!uiOnly && (parsed.Verb.Length > 0 || parsed.Options.Count > 0))
            {
                var req = CommandLine.ToRequest(parsed);
                req.Quiet = parsed.WantsQuiet || true;

                // 读取 --password-stdin / --passwordfile，避免密码进入命令行
                string? stdinPwd = await ReadPasswordAsync(parsed).ConfigureAwait(true);
                if (!string.IsNullOrEmpty(stdinPwd)) req.Password = stdinPwd;

                bool single = Ipc.TryAcquire();
                if (!single)
                {
                    // 已有实例：把命令发过去，本进程无声退出（无窗口、无弹窗）
                    var resp = await Task.Run(() => Ipc.Send(req, 180000)).ConfigureAwait(true);
                    if (resp != null) WriteCommandLog(req, resp);
                    Shutdown(resp == null ? 1 : resp.Ok ? 0 : 1);
                    return;
                }

                _instanceMutex = Ipc.Owned;
                _startupRequest = req;
            }
            else
            {
                _instanceMutex = Ipc.TryAcquire(requireMutex: RdpCommandHost) ? Ipc.Owned : null;
            }

            // 单实例：没有拿到互斥体说明已经有常驻实例了
            if (_instanceMutex == null)
            {
                if (RdpCommandHost)
                {
                    Shutdown(0);
                    return;
                }
                if (_startupRequest != null)
                {
                    var resp = await Task.Run(() => Ipc.Send(_startupRequest!, 180000)).ConfigureAwait(true);
                    if (resp != null) WriteCommandLog(_startupRequest!, resp);
                    Shutdown(resp == null || resp.Ok ? 0 : 1);
                }
                else
                {
                    if (LoginSequence != null)
                        ApplicationLog.Write("app", "startup_update stage=login result=skipped reason=existing_instance");
                    // 用户又双击了一次图标：让对方把窗口显示出来，本进程安静退出
                    await Task.Run(() => Ipc.Send(new InvokeRequest { Show = true, UiPage = StartupPage }, 8000))
                        .ConfigureAwait(true);
                    Shutdown(0);
                }
                return;
            }

            Breadcrumb("single instance acquired");
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (!RdpCommandHost && _startupRequest == null && Config.PendingAccountHistoryDeletes is { Count: > 0 })
            {
                var pending = Config.PendingAccountHistoryDeletes.ToArray();
                var active = AccountConfigurationRemoval.ActiveHistoryKeys(Config).ToArray();
                var credentials = Config.PendingAccountCredentialDeletes?.ToArray() ?? [];
                var remaining = await Task.Run(() => AccountHistoryDeletion.Apply(AppIdentity.DataDir, pending, active, credentials));
                Config.PendingAccountHistoryDeletes = remaining;
                Config.PendingAccountCredentialDeletes = credentials.Intersect(remaining, StringComparer.OrdinalIgnoreCase).ToList();
                ConfigStore.Save(Config);
            }
            _ = Task.Run(MaintainLogs);
#if NATIVE_RDP_CONNECTION_WORKER
            _ = NativeRdpWorkerProcess.ReclaimAbandonedWorkersAsync();
#endif
            _logMaintenance = TickHub.RegisterBackground("ApplicationLog", 30, MaintainLogs);
            CreateTray();
            Breadcrumb("tray created");
            _ = Ipc.ListenAsync(HandleIpcAsync, _cts.Token);

            if (Config.Settings.DeliveryMode == AgentDeliveryMode.SystemTask)
            {
                if (SystemLauncher.IsElevated) SystemLauncher.EnablePrivileges();
                else LogBus.Warn("SYSTEM 计划任务需要管理员权限", "请从设置页以管理员身份重启 SoulLink。");
            }

            if (RdpCommandHost) return;
            StartManualAgentListeners();

            if (_startupRequest != null)
            {
                // 首次以命令方式启动：执行后退出，不留界面
                var resp = await RequestHandler.HandleAsync(_startupRequest, Config).ConfigureAwait(true);
                WriteCommandLog(_startupRequest!, resp);
                Shutdown(resp.Ok ? 0 : 1);
                return;
            }

            Breadcrumb("showing main window");
            try
            {
                ShowMainWindowCore(Config.Settings.StartInTray && _tray != null && StartupPage.Length == 0);
                Breadcrumb("main window shown: " + (_window?.IsVisible) + " state=" + (_window?.WindowState));

                // 调试用：--page=xxx 直接跳页
                string? page = null;
                foreach (var a in Environment.GetCommandLineArgs())
                    if (a.StartsWith("--page=", StringComparison.OrdinalIgnoreCase))
                    { page = a.Substring(7); break; }
                if (page != null) _window?.NavigateToStartup(page);
            }
            catch (Exception ex)
            {
                AppendErrorLog("ShowMainWindow", ex);
                Breadcrumb("SHOW FAILED: " + ex.GetType().Name + " " + ex.Message);
                MessageBox.Show("界面启动失败：" + ex.Message, "SoulLink", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        internal static void MaintainLogs() => ApplicationLog.Maintain(BrokerInstall.Root);

        private static void StartManualAgentListeners()
        {
            if (!ManualAgentMode.Enabled) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    LogBus.Info("本机手动代理模式已开启", "等待用户在目标本机会话启动代理");
                    var started = await ManualAgentMode.StartForOnlineAccountsAsync().ConfigureAwait(false);
                    if (started.Count > 0)
                        LogBus.Info("已准备等待管道", "会话 " + string.Join("、", started));
                }
                catch (Exception ex) { LogBus.Warn("初始化手动代理模式失败", ex.Message); }
            });
        }

        private static void WriteCommandLog(InvokeRequest req, IpcResponse resp)
        {
            ApplicationLog.Write("command", $"{req.Kind} · {(resp.Ok ? "成功" : "失败")} · exit {resp.ExitCode} · {resp.ElapsedMs} ms");
        }

        /// <summary>
        /// 写一条**普通诊断**日志（不是异常）。
        ///
        /// ★ 为什么需要它：原来有些地方图省事，把正常事件
        ///   （"投送成功 会话19"）包成 new InvalidOperationException(msg)
        ///   丢进 AppendErrorLog，结果 error.log 里全是假的异常记录，
        ///   真出故障时反而找不到。正常事件就该走这里。
        ///
        /// 默认不落盘（保持 error.log 干净），需要时设环境变量
        /// SOULLINK_DIAG_LOG=1 打开，写入当天的诊断日志。
        /// </summary>
        public static void AppendDiagLog(string message)
        {
            if (!DiagLogEnabled) return;
            ApplicationLog.Write("diag", message);
        }

        private static readonly bool DiagLogEnabled = DetectDiagLog();

        private static bool DetectDiagLog()
        {
            try { return Environment.GetEnvironmentVariable("SOULLINK_DIAG_LOG") == "1"; }
            catch { return false; }
        }

        private static readonly Lock ErrorLogGate = new();

        /// <summary>
        /// 相同异常的连续重复抑制：记住上一条的「指纹」，同一指纹在窗口内只写第一条 + 一条计数。
        ///
        /// ★ 为什么不能只靠轮转：轮转只是让文件不无限涨，但**每秒一条完全相同的异常**
        ///   仍然是纯噪声 —— 日志被刷满之后，真正有用的那条第一条反而被埋掉。
        /// ★ 指纹取 source + 异常类型 + Message（**不含 StackTrace**：
        ///   同一个调用点的栈是稳定的，纳入 StackTrace 会让"同一个异常"永远判不重）。
        /// </summary>
        private static string _errorLogLastFingerprint = "";
        private static DateTime _errorLogLastAt = DateTime.MinValue;
        private static int _errorLogSuppressed;   // 上次写盘之后被抑制掉的条数

        /// <summary>同一个指纹在这个窗口内只落一次盘。</summary>
        internal static readonly TimeSpan ErrorLogDedupWindow = TimeSpan.FromSeconds(60);

        /// <summary>
        /// 异常「指纹」：source + 异常类型 + Message。
        ///
        /// ★ **刻意不含 StackTrace**：同一个调用点的栈是稳定的，纳入 StackTrace 会让
        ///   「同一个异常」永远判不重，去重直接失效。
        /// ★ 抽成 internal 纯函数是为了可单测 —— 本类继承 Application，跑测试要拖 WPF，
        ///   而这段判定逻辑不该被 UI 依赖挡住。
        /// </summary>
        internal static string ErrorFingerprint(string source, Exception? ex)
        {
            try
            {
                if (ex == null) return source + "|unknown";
                return source + "|" + ex.GetType().FullName + "|" + (ex.Message ?? "");
            }
            catch { return source + "|?"; }
        }

        /// <summary>
        /// 去重判定（纯函数，可单测）：这次要不要落盘。
        ///
        /// 返回 true = 落盘；false = 抑制（同一指纹在窗口内）。
        /// 调用方负责在 true 分支更新 lastFingerprint / lastAt 并把 suppressed 清零。
        /// </summary>
        internal static bool ShouldWriteError(
            string fingerprint, string lastFingerprint, DateTime lastAtUtc, DateTime nowUtc, TimeSpan window)
        {
            if (!string.Equals(fingerprint, lastFingerprint, StringComparison.Ordinal)) return true;
            return (nowUtc - lastAtUtc) >= window;
        }

        /// <summary>把异常记入当天的错误日志，并合并短时间内重复出现的异常。</summary>
        public static void AppendErrorLog(string source, Exception? ex)
        {
            try
            {
                lock (ErrorLogGate)
                {
                    string fingerprint = ErrorFingerprint(source, ex);
                    var now = DateTime.UtcNow;
                    if (!ShouldWriteError(fingerprint, _errorLogLastFingerprint, _errorLogLastAt, now, ErrorLogDedupWindow))
                    {
                        _errorLogSuppressed++;
                        return;
                    }

                    var message = new StringBuilder().Append('[').Append(source).Append("] ").Append(ex?.ToString() ?? "unknown");
                    if (string.Equals(fingerprint, _errorLogLastFingerprint, StringComparison.Ordinal) && _errorLogSuppressed > 0)
                        message.AppendLine().Append("    （自上次记录以来，另有 ").Append(_errorLogSuppressed).Append(" 条相同异常被抑制）");
                    ApplicationLog.Write("error", message.ToString());

                    _errorLogLastFingerprint = fingerprint;
                    _errorLogLastAt = now;
                    _errorLogSuppressed = 0;
                }
            }
            catch { }
        }

        private static async Task<string?> ReadPasswordAsync(CommandLine.Parsed parsed)
        {
            try
            {
                if (parsed.Options.ContainsKey("password-stdin") || parsed.Options.ContainsKey("pwd-stdin"))
                {
                    string? line = await Task.Run(() => Console.In.ReadLine()).ConfigureAwait(false);
                    return line?.Trim();
                }

                if (parsed.Options.TryGetValue("passwordfile", out var f) ||
                    parsed.Options.TryGetValue("pwdfile", out f))
                {
                    if (File.Exists(f)) return File.ReadAllText(f).Trim();
                }
            }
            catch { }
            return null;
        }

        private void CreateTray()
        {
            _tray = new TrayIcon(string.Equals(AppIdentity.Name, "SoulLink", StringComparison.OrdinalIgnoreCase)
                ? "SoulLink · 跨会话执行器"
                : "SoulLink · 挂机验证版");
            _tray.ShowRequested += () => Dispatcher.Invoke(ShowMainWindow);
            _tray.ExitRequested += () => Dispatcher.Invoke(ExitApp);
            _tray.QuickOpenRequested += () => Dispatcher.Invoke(async () => await RunLastActionAsync());
            LogBus.Published += entry =>
            {
                if (entry.Level == LogLevel.Error && _tray != null)
                    _tray.Balloon("SoulLink", entry.Text, System.Windows.Forms.ToolTipIcon.Warning);
            };
        }

        internal void NotifyWindowsUpdate(string version)
            => _tray?.Balloon("SoulLink 软件更新", $"发现新版本 v{version}，可在版本窗口查看。",
                System.Windows.Forms.ToolTipIcon.Info);

        private async Task RunLastActionAsync()
        {
            if (_exitRequested) return;
            var action = Config.Actions.FirstOrDefault();
            if (action == null) { ShowMainWindow(); return; }
            var r = await ActionService.ExecuteQuickActionAsync(action, Config, bringToForeground: true);
            LogBus.Write(r.Ok ? LogLevel.Ok : LogLevel.Error, r.Message);
            _tray?.Balloon(action.Name, r.Message, r.Ok ? System.Windows.Forms.ToolTipIcon.Info : System.Windows.Forms.ToolTipIcon.Warning);
        }

        private async Task<IpcResponse> HandleIpcAsync(InvokeRequest req, bool sameWindowsUser)
        {
            if (req.RdpOperation != null || req.RdpAccount != null)
                return await HandleRdpCommandAsync(req, sameWindowsUser).ConfigureAwait(false);

            if (req.Show)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    ShowMainWindow();
                    if (!string.IsNullOrEmpty(req.UiPage)) _window?.SelectPage(req.UiPage!);
                });
                if (string.IsNullOrEmpty(req.Action) && string.IsNullOrEmpty(req.Process)
                    && string.IsNullOrEmpty(req.User) && string.IsNullOrEmpty(req.Account))
                    return new IpcResponse { Ok = true, Message = "已唤起界面。" };
            }

            if (!Config.Settings.AllowRemoteInvoke)
                return new IpcResponse { Ok = false, Message = "设置中已禁止命令调用。" };
            await Dispatcher.InvokeAsync(() => { }); // 保证在 UI 线程外安全执行
            return await Task.Run(() => RequestHandler.HandleAsync(req, Config, sameWindowsUser)).ConfigureAwait(false);
        }

        public void ShowMainWindow()
        {
            if (_exitRequested) return;
            bool resumeStartup = RdpCommandHost;
            RdpCommandHost = false;
            ShowMainWindowCore(false);
            if (resumeStartup)
            {
                StartManualAgentListeners();
                StartScheduledAutomation();
                _window?.StartWindowServices();
            }
        }

        private void ShowMainWindowCore(bool startInTray)
        {
            if (_exitRequested) return;
            if (_window == null)
            {
                _window = new MainWindow();
                _window.Closed += (_, __) =>
                {
                    bool toTray = Config.Settings.MinimizeToTray;
                    _window = null;
                    if (!toTray) ExitApp();
                };

                // 老流程没有 CreatedAt：按当前时间补上，
                // 避免"一启动就把当天更早的历史时间点当作补跑目标"。
                // 只在内存里补，下次保存时自然写盘。
                try
                {
                    foreach (var f in Config.Automations ?? new System.Collections.Generic.List<Models.AutomationFlow>())
                        if (f.CreatedAt == null) f.CreatedAt = DateTime.Now;
                }
                catch { }

                // ★ 一次性迁移：旧版 Resolve 会自动把路径写进 BgiPaths，
                //   导致"用户是否显式绑定过"无法判断。2.17.45 起只有 Pin() 能写，
                //   这里对「路径存在 + 该 BGI 正在运行」的账号补一次绑定，
                //   避免升级后所有账号突然变成"未绑定"而不再刷新日志数据。
                try
                {
                    int migrated = BgiPathResolver.MigrateAutoBindings();
                    if (migrated > 0) Breadcrumb("BGI 绑定迁移：" + migrated + " 个账号");
                }
                catch (Exception ex) { LogBus.Error("BGI 绑定迁移失败：" + ex.Message); }

                App.Breadcrumb("ShowMainWindow: constructing services");

                // 启动账号状态中心：每账号一份快照，供触发器/条件/界面统一取数。
                // ★ 必须先于调度器启动，否则第一轮 Tick 会拿不到快照而各自现查。
                try
                {
                    AccountStateCenter.Start(Config);
                    AccountSessionSlimming.Start();
                    BgiDataCenter.StartInventory();
                    Breadcrumb("AccountStateCenter started");
                }
                catch (Exception ex)
                {
                    LogBus.Error("启动账号状态中心失败：" + ex.Message);
                }

                // ★ 3.3.41 数据中心运行记录（SQLite）：重建 open 窗口 + 首次留存清理 + 注册小时级清理拍。
                //   ★ 必须在 BgiLogCenter 开始喂日志之前启动，否则「重启后跨天续跑」会先看到
                //     新文件而没有 DB open 行可继承（start 时刻丢失）。
                //   ★ Start() 内部全在后台线程（EnsureBootedAsync + PurgeOlderThan）且幂等，
                //     不挡界面、不扫日志、不枚举进程、不新建 DispatcherTimer。
                try
                {
                    App.Breadcrumb("RunRecordHost.Start begin");
                    Services.RunRecordHost.Start();
                    Breadcrumb("RunRecordHost started: retention=" + Services.RunRecordHost.RetentionDays + "d");
                }
                catch (Exception ex) { LogBus.Error("启动运行记录宿主失败：" + ex.Message); }

                // 启动进程内自动化流程扫描。
                if (!RdpCommandHost) StartScheduledAutomation();

                // ★ 3.3.45 / t24：网页入口改由 WebHost 统一编排。
                //   · 对外唯一端口 = AppSettings.WebPort（交给独立服务 SoulLink.TaskEdit 独占）；
                //   · 主程序自己只绑回环 http://127.0.0.1:<内部端口>/，当独立服务的上游；
                //   · 页面与 API 的内容一行未改，只是搬了入口。
                // ★ t2 启动优化：WebHost.Apply 内部含 ResolveInternalPort 的 http.sys
                //   HttpListener 探测（实测约 1.1s）+ 独立服务拉起（约 0.2s），合计约 1.3s。
                //   它不参与首帧渲染，挪到后台线程，主窗口可以立刻进入 Show() 首帧。
                App.Breadcrumb("WebHost.Apply begin");
                _ = Task.Run(() =>
                {
                    try
                    {
                        Services.WebHost.Apply(Config?.Settings);
                        Services.WebServer.EnsureLiveRefresh();
                    }
                    catch (Exception ex)
                    {
                        LogBus.Error("启动网页入口失败：" + ex.Message);
                    }
                });
                App.Breadcrumb("WebHost.Apply dispatched");
                Services.LanAgentHost.StartConfigured();
                Services.RouteRepository.SetEnabled(true);
                Services.RemoteLink.StartSaved();
                Services.DesktopPlugins.Start();
                CloudUpdater.StartReleaseNotifications();

            }

            App.Breadcrumb("window.Show begin");
            if (startInTray)
            {
                ShowInTrayAtStartup(_window);
                return;
            }
            if (!_window.IsVisible) _window.Show();
            App.Breadcrumb("window.Show done");
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
            _window.Topmost = true;
            _window.Topmost = false;
            _window.Focus();
            _ = RemovedAccountUpgrade.ReviewAsync(_window, Config);
        }

        private static void ShowInTrayAtStartup(Window window)
        {
            var state = window.WindowState;
            bool activated = window.ShowActivated;
            bool taskbar = window.ShowInTaskbar;
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.WindowState = WindowState.Minimized;
            window.Show();
            window.Hide();
            window.WindowState = state;
            window.ShowInTaskbar = taskbar;
            window.ShowActivated = activated;
        }

        private static void StartScheduledAutomation()
        {
            try
            {
#if NATIVE_A3_TAB_GFX_DIAGNOSTIC
                if (!A3TabGraphicsDiagnostic.IsRenderedCpuTest)
#endif
                    ScheduleRunnerHost.StartOnce(() => Config);
            }
            catch (Exception ex) { LogBus.Error("启动定时调度失败：" + ex.Message); }
        }

        public void ExitApp()
        {
            Dispatcher.VerifyAccess();
            if (_exitRequested) return;
            _exitRequested = true;
            var cancelRdp = RdpSessionOperation.BeginDesktopExit();
            ApplicationLog.Write("rdp-native-startup", "stage=desktop-exit result=started");
            Services.ScheduleRunnerHost.Shutdown();

            // 窗口的 Closing 回调先返回，清理期间保持 Dispatcher 可用。
            _ = Dispatcher.InvokeAsync(() => ExitAppAsync(cancelRdp)).Task.Unwrap();
        }

        private static async Task<bool> WaitForElevatedRestartAsync(int pid, long start)
        {
            if (pid == Environment.ProcessId) return false;
            try
            {
                using var predecessor = Process.GetProcessById(pid);
                _ = predecessor.SafeHandle;
                if (predecessor.HasExited || predecessor.StartTime.ToUniversalTime().Ticks != start ||
                    predecessor.SessionId != SessionService.CurrentSessionId ||
                    !string.Equals(predecessor.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                    return true;

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await predecessor.WaitForExitAsync(timeout.Token);
                return true;
            }
            catch (OperationCanceledException) { return false; }
            // The predecessor might finish during the identity checks. Normal startup still enforces the instance mutex.
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { return true; }
        }

        private async Task ExitAppAsync(Task cancelRdp)
        {
            var windows = Windows.OfType<MainWindow>().ToArray();
            try
            {
                try { _cts.Cancel(); }
                catch (Exception ex) { AppendErrorLog("ExitApp.Cancel", ex); }
                var retirement = Task.WhenAll(windows.Select(window => window.PrepareForExitAsync()).Append(cancelRdp));
                // 独立更新器最多等待主进程 30 秒。专属 Worker Job 在宿主退出时回收剩余子进程。
                try { await retirement.WaitAsync(TimeSpan.FromSeconds(12)); }
                catch (TimeoutException) when (!retirement.IsCompleted)
                {
                    ApplicationLog.WriteCritical("rdp-native-startup", "stage=desktop-exit result=retirement-timeout timeout_ms=12000");
                }
            }
            catch (Exception ex)
            {
                ApplicationLog.WriteCritical("rdp-native-startup", $"stage=desktop-exit result=retirement-failed error={ex.GetType().Name}");
            }
            finally
            {
                foreach (var window in windows)
                {
                    try { window.ForceClose(); }
                    catch (Exception ex) { AppendErrorLog("ExitApp.ForceClose", ex); }
                }
                try { ConfigStore.Save(Config); } catch { }
                // 排空后台保存队列，保证最后一次保存完成后再退出。
                try { ConfigStore.Flush(); } catch { }
                try { _tray?.Dispose(); } catch { }
                try { _instanceMutex?.ReleaseMutex(); } catch { }
                try { _instanceMutex?.Dispose(); } catch { }
                Shutdown(0);
            }
        }

#if NATIVE_RDP_STANDALONE_PREVIEWS
        private static DevRdpEnduranceWindow OpenNativeEndurancePreview(string arg)
        {
            bool geometry=arg=="--native-rdp-dev-endurance-geometry";
            bool output=geometry || arg=="--native-rdp-dev-endurance-output";
            string component=Path.Combine(AppContext.BaseDirectory,
                geometry?"rdp-native-geometry-reviewed":output?"rdp-native-output-reviewed":"rdp-native-sustain-reviewed");
            return new DevRdpEnduranceWindow(
                AppDevSustainRuntime.ForA2(component,new ConfigStore.FirstPartyA2PreviewCredentials(),output,geometry),
                AppDevSustainRuntime.ForA3(component,new ConfigStore.FirstPartyA3PreviewCredentials(),output,geometry),
                coldScope:!output && BoundDevA3.IsInstalledAcceptanceHost?new WindowsDevA3ColdScope():null);
        }
#endif

        protected override void OnExit(ExitEventArgs e)
        {
            if (IsResourceHost)
            {
                base.OnExit(e);
                return;
            }
            if (IsCoopClient)
            {
                StopCoopClient();
                base.OnExit(e);
                return;
            }
            if(IsMainUiQa){ReleaseQaMutex();base.OnExit(e);return;}
            if(_nativeRdpStandalonePreview)
            {
                base.OnExit(e);
                return;
            }

            Services.ScheduleRunnerHost.Shutdown();
            _ = ManualAgentMode.StopAllAsync();
            Services.LanAgentHost.Stop();
            CloudUpdater.StopReleaseNotifications();
            Services.RemoteLink.Stop();
            BgiDataCenter.StopInventory();
            // ★ 兜底：任何路径退出都要把用户的系统设置还原，
            //   绝不能把「指针加速」留在关闭状态（这是污染系统设置）。
            try { Services.PointerAcceleration.ForceRestore(); } catch { }
            // ★ 关键：绝不能把光标约束留在系统里（否则用户鼠标被困在旧矩形内）。
            try { Services.CursorClip.ForceRelease(); } catch { }

            _tray?.Dispose();
            base.OnExit(e);
            ApplicationLog.Flush();
        }

        private static void ShowHelp()
        {
            try
            {
                string path = Path.Combine(Path.GetTempPath(), "soullink-help.txt");
                File.WriteAllText(path, CommandLine.HelpText, new UTF8Encoding(false));
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch { }
        }
    }
}
