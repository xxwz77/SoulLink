using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Relay;
using System.Threading;
using System.Runtime.CompilerServices;

namespace SoulLink.Services
{
    /// <summary>PLC 扫描引擎的系统适配器：读取触点、调用 OUT。布尔运算见 Models/PlcLogic.cs。</summary>
    public static class FlowRunner
    {
        public static event Action<AutomationFlow>? Scanned;

        /// <summary>
        /// 正在等待注入通道（动作标题, 提示文字）。提示文字为空 = 等待结束。
        ///
        /// ★ 用户要求"标黄灯，保持提示"：等待期间灯要显示为黄（等待中），
        ///   而不是红色失败。界面订阅这个事件更新流程的等待态。
        /// </summary>
        public static event Action<string, string>? ReportChannelWait;
        public static DateTime? LastScanAt { get; private set; }
        private static readonly HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Lock Sync = new();
        private static readonly ConditionalWeakTable<AutomationFlow, PreparedFlow> Prepared = new();
        internal static event Action<AutomationFlow>? ManualScanCompleted;

        private sealed class PreparedFlow
        {
            private sealed class NodeDefinition(FlowNode node)
            {
                private readonly string _id = node.Id;
                private readonly FlowNodeKind _kind = node.Kind;
                private readonly FlowNodeType _type = node.Type;
                private readonly FlowLogicOp _logic = node.Logic;
                private readonly bool _negated = node.Negated;
                private readonly FlowBranchMode _branch = node.BranchMode;
                private readonly int _boundary = node.DayBoundaryHour;
                private readonly KeyValuePair<string, string>[] _params = node.Params.ToArray();
                private readonly FlowNode _node = node;

                public bool Matches(FlowNode other)
                {
                    if (!ReferenceEquals(_node, other) || _id != other.Id || _kind != other.Kind ||
                        _type != other.Type || _logic != other.Logic || _negated != other.Negated ||
                        _branch != other.BranchMode || _boundary != other.DayBoundaryHour ||
                        other.Params?.Count != _params.Length) return false;
                    foreach (var pair in _params)
                        if (!other.Params.TryGetValue(pair.Key, out var value) || value != pair.Value) return false;
                    return true;
                }
            }

            private readonly NodeDefinition[] _nodes;
            private readonly (string From, string To, string Branch)[] _edges;
            public string? ValidationError { get; }
            public PlcExecutionGraph? Graph { get; }
            public bool HasEnvironmentRules { get; }
            public bool UsesChannel { get; }

            public AutomationFlow Components { get; }
            private readonly string _id, _account;

            public PreparedFlow(AutomationFlow flow)
            {
                _id = flow.Id;
                _account = flow.AccountId;
                Components = App.IsCoopClient ? flow : FlowValidator.ScheduledComponents(flow);
                var report = FlowValidator.ValidateStructure(Components, migrated: true);
                if (report.HasError) ValidationError = report.ToText();
                else if (App.IsCoopClient && !CoopMainOnlinePlan.IsStandaloneSupported(flow))
                    ValidationError = CoopMainOnlinePlan.StandaloneUnsupported;
                else
                {
                    Graph = new PlcExecutionGraph(Components, flow);
                    if (Components != flow)
                        LogBus.Warn("自动化「" + flow.DisplayName + "」仅暂停失去角色绑定的联机分支",
                            "其余独立分支按原账号运行。请在联机狗粮中核对并恢复每日安排。");
                }
                HasEnvironmentRules = Components.Nodes.Any(FlowValidator.HasEnvironmentRules);
                UsesChannel = UsesInjection(Components);
                _nodes = flow.Nodes.Select(node => new NodeDefinition(node)).ToArray();
                _edges = flow.Edges.Select(edge => (edge.From, edge.To, edge.Branch)).ToArray();
            }

            public bool Matches(AutomationFlow flow)
            {
                if (_id != flow.Id || _account != flow.AccountId || flow.Nodes.Count != _nodes.Length || flow.Edges.Count != _edges.Length) return false;
                for (int i = 0; i < _nodes.Length; i++) if (!_nodes[i].Matches(flow.Nodes[i])) return false;
                for (int i = 0; i < _edges.Length; i++)
                {
                    var edge = flow.Edges[i];
                    if (_edges[i] != (edge.From, edge.To, edge.Branch)) return false;
                }
                return true;
            }
        }

        internal static AutomationFlow[] SnapshotScheduleFlows(AppConfig cfg, AutomationFlow[] previous)
        {
            lock (Sync)
            {
                var flows = cfg.Automations;
                if (flows == null || flows.Count == 0) return Array.Empty<AutomationFlow>();
                if (App.IsCoopClient)
                {
                    var plans = flows.Where(CoopMainOnlineRuntime.IsGenerated).ToArray();
                    return plans.SequenceEqual(previous) ? previous : plans;
                }
                if (flows.Count != previous.Length) return flows.ToArray();
                for (int i = 0; i < previous.Length; i++)
                    if (!ReferenceEquals(flows[i], previous[i])) return flows.ToArray();
                return previous;
            }
        }

        internal static AutomationFlow? FindSavedFlow(AppConfig cfg, string id)
        {
            lock (Sync) return cfg.Automations.SingleOrDefault(flow => flow.Id == id);
        }

        /// <summary>
        /// 会话操作执行桥（3.3.49）。
        /// ★ 由 UI 层（MainWindow/ConsolePage）在启动时注册，把「登录/注销/重连」
        ///   的动作转发给真正掌握 RDP 控件与画面页的 ConsolePage 执行。
        ///   授权桥传递原账号对象，避免异步切到 UI 后按用户名误选另一条配置。
        ///   未注册时（例如纯测试环境）返回「当前环境不支持会话操作」。
        /// </summary>
        public static Func<string, SessionOpKind, int, Task<(bool ok, string msg)>>? SessionOpBridge;
        internal static Func<Account, SessionOpKind, int, Func<bool>, Task<(bool ok, string msg)>>? AuthorizedSessionOpBridge;

        public enum SessionOpKind { Login = 0, Logoff = 1, Reconnect = 2 }

        public sealed class RunResult
        {
            public bool Triggered;
            public bool Passed;
            internal bool OutcomeUnknown;
            public string Message = "";
            public List<string> Steps = new();
            public Dictionary<string, bool> ContactLit { get; } = new(StringComparer.OrdinalIgnoreCase);
            internal FlowScanSchedule? NextScan;
            internal string? ValidationError;
        }

        internal static bool TryEditIdleFlow(string id, Action edit)
        {
            lock (Sync)
            {
                if (Running.Contains(id)) return false;
                edit();
                return true;
            }
        }

        internal static Task SetAutomaticRunAsync(AppConfig config, string flowId, string accountId, bool enabled) => Task.Run(() =>
        {
            lock (Sync)
            {
                if (!ReferenceEquals(config, App.Config)) throw new InvalidOperationException("当前配置已变更，请刷新自动化任务。");
                var flow = config.Automations.SingleOrDefault(item => item.Id == flowId && item.AccountId == accountId)
                    ?? throw new InvalidOperationException("对应的自动化任务已删除或改绑。");
                if ((flow.Enabled && !flow.Paused) == enabled) return;
                var previous = (flow.Enabled, flow.Paused, flow.PauseReason, flow.CoopSoloRetry);
                flow.ToggleAutomaticRun();
                flow.CoopSoloRetry = null;
                if (enabled) flow.PauseReason = "";
                try { ConfigStore.SaveConfirmed(config); }
                catch
                {
                    (flow.Enabled, flow.Paused, flow.PauseReason, flow.CoopSoloRetry) = previous;
                    flow.ResetScheduleScan();
                    ConfigStore.NotifyConfigurationChanged(config);
                    throw;
                }
            }
        });

        // Reserve only edited flows while the writer flushes. Other schedules keep running.
        internal static async Task<bool> SaveEditAsync(AppConfig cfg, string id, IEnumerable<string> sources, Action edit)
        {
            var ids = sources.Append(id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Action rollback;
            lock (Sync)
            {
                if (ids.Any(Running.Contains)) return false;
                var before = cfg.Automations.Select((flow, index) => (flow, index, flow.Paused, flow.PauseReason))
                    .Where(row => ids.Contains(row.flow.Id)).ToArray();
                rollback = () =>
                {
                    cfg.Automations.RemoveAll(flow => ids.Contains(flow.Id));
                    foreach (var row in before)
                    {
                        row.flow.Paused = row.Paused;
                        row.flow.PauseReason = row.PauseReason;
                        cfg.Automations.Insert(Math.Min(row.index, cfg.Automations.Count), row.flow);
                    }
                };
                try { edit(); }
                catch { rollback(); throw; }
                Running.UnionWith(ids);
            }
            try { await ConfigStore.SaveConfirmedAsync(cfg); }
            catch
            {
                lock (Sync) rollback();
                ConfigStore.NotifyConfigurationChanged(cfg);
                throw;
            }
            finally { lock (Sync) Running.ExceptWith(ids); }
            return true;
        }

        internal static bool TryEditIdleFlows(IEnumerable<string> ids, Action edit)
        {
            lock (Sync)
            {
                if (ids.Any(Running.Contains)) return false;
                edit();
                return true;
            }
        }

        internal static async Task<bool> ResolvePendingActionAsync(AppConfig cfg, AutomationFlow flow, string nodeId,
            FlowActionResult pending, bool executed)
        {
            FlowActionResult? previous;
            lock (Sync)
            {
                if (!cfg.Automations.Contains(flow) || !Running.Add(flow.Id)) return false;
                flow.ActionResults.TryGetValue(nodeId, out previous);
                if (!FlowRunLifecycle.ResolvePendingAction(flow, nodeId, pending, executed))
                {
                    Running.Remove(flow.Id);
                    return false;
                }
            }

            try
            {
                await ConfigStore.SaveConfirmedAsync(cfg).ConfigureAwait(false);
                if (!executed && PlcLogic.ConnectedPaths(flow).TryGetValue(nodeId, out var failedPath))
                    await DesktopRecording.FinishPathAsync(flow, failedPath, failed: true).ConfigureAwait(false);
                return true;
            }
            catch
            {
                flow.RunningActions[nodeId] = pending;
                if (previous == null) flow.ActionResults.Remove(nodeId);
                else flow.ActionResults[nodeId] = previous;
                throw;
            }
            finally
            {
                lock (Sync) Running.Remove(flow.Id);
            }
        }

        public static Task<RunResult> RunAsync(AutomationFlow flow, int sessionId, AppConfig cfg,
            bool manual = false, bool allowDisabledManual = false, bool bringToForeground = false)
            => RunCoreAsync(flow, sessionId, cfg, manual, allowDisabledManual, scheduled: false, null, false, bringToForeground);

        internal static Task<RunResult> RunScheduledAsync(AutomationFlow flow, int sessionId, AppConfig cfg,
            DateTime? scheduleSample, bool clockChanged)
            => RunCoreAsync(flow, sessionId, cfg, manual: false, allowDisabledManual: false, scheduled: true, scheduleSample,
                clockChanged, bringToForeground: true);

        private static async Task<RunResult> RunCoreAsync(AutomationFlow flow, int sessionId, AppConfig cfg,
            bool manual, bool allowDisabledManual, bool scheduled, DateTime? scheduleSample, bool clockChanged,
            bool bringToForeground)
        {
            lock (Sync)
            {
                if (!cfg.Automations.Contains(flow)) return new RunResult { Message = "流程已更新或删除，本次扫描已跳过" };
                if (!Running.Add(flow.Id)) return new RunResult { Message = "流程正在扫描，已跳过本次重入" };
            }
            try
            {
                if (bringToForeground && sessionId != SessionService.CurrentSessionId &&
                    IsConfiguredPrimaryTarget(flow.AccountId, cfg))
                    sessionId = PrimaryTargetSessionId(flow.AccountId, cfg);

                // ★★ 这里**不**按 AccountScope 拦截。★★
                //
                //   「仅管理挂机账号」的语义是「界面只显示挂机账号、不把主用户当投送目标」，
                //   不是「禁止主用户运行自动化」。
                //
                //   用户原话：「不能停啊，它是主控」
                //   —— 主用户是操作者自己的桌面，它的自动化恰恰是最常用的控制入口，
                //      拦掉等于把主控废了（而且定时触发会静默失败，极难发现）。
                //
                //   真正需要拦的是「把主用户的桌面当挂机目标去投送」，
                //   那在 SystemLauncher / ActionService 的启动路径上已经拦了。
                flow.EnsurePlcModel();
                if (flow.MigrationNotes.Count > 0)
                    LogBus.Warn("自动化「" + flow.DisplayName + "」已升级流程格式", string.Join("\n", flow.MigrationNotes));
                if (ScheduleRunnerHost.IsShuttingDown) return new RunResult { Message = "应用正在退出，已跳过扫描" };
                if (clockChanged) flow.ResetScheduleScan();
                if (manual)
                {
                    var validation = FlowValidator.ValidateStructure(flow, migrated: true);
                    if (validation.HasError) return Invalid(validation.ToText(), TimeSpan.Zero);
                    if (App.IsCoopClient && !CoopMainOnlinePlan.IsStandaloneSupported(flow))
                        return Invalid(CoopMainOnlinePlan.StandaloneUnsupported, TimeSpan.Zero);
                }
                bool coopPlan = CoopMainOnlineRuntime.IsGenerated(flow);
                if ((coopPlan && !CoopMainOnlineRuntime.FlowAvailable(flow)) ||
                    (CoopAlternateOnlinePlan.IsGenerated(flow) && !CoopMainOnlineRuntime.AlternateFlowAvailable(flow)))
                    return new RunResult
                    {
                        Message = "联机狗粮模块或自动化角色绑定不可用。",
                        NextScan = scheduled ? new FlowScanSchedule(DateTime.Now.AddSeconds(15), Wake: FlowWake.Accounts) : null,
                    };

                PlcExecutionGraph? graph = null;
                bool usesChannel = false;
                if (!manual)
                {
                    var prepared = Prepared.GetValue(flow, static item => new PreparedFlow(item));
                    if (!prepared.Matches(flow))
                    {
                        Prepared.Remove(flow);
                        prepared = Prepared.GetValue(flow, static item => new PreparedFlow(item));
                    }
                    if (prepared.ValidationError is { } structureError)
                        return Invalid(structureError, retry: TimeSpan.FromSeconds(5));
                    if (prepared.HasEnvironmentRules)
                    {
                        var environment = FlowValidator.ValidateEnvironment(prepared.Components, cfg);
                        if (environment.HasError) return Invalid(environment.ToText(), retry: TimeSpan.FromSeconds(1));
                    }
                    graph = prepared.Graph;
                    usesChannel = prepared.UsesChannel;
                }
                DateTime time = DateTime.Now;

                // ★★ 2.17.33：通道门控 —— 先建立通道，**再做条件判断** ★★
                //
                //   用户实测反馈："运行条件没用跟随，运行条件应该在建立通道后进行判断。
                //   现在是运行条件先判断，通道完成立刻执行。"
                //
                //   原来是先 ScanAsync（条件判定 + 动作执行），通道没就绪才在
                //   RunInputAsync 里等 —— 这等于：
                //     · 条件用的是**通道建立之前**的采样值；
                //     · 通道一就绪就立刻把"当时判定通过"的动作补发出去。
                //   对「定时·间隔」这种脉冲型触点尤其致命：间隔到点的脉冲
                //   在通道还没好时就已经点亮并锁存（SatisfiedContacts / ContactPulseAt），
                //   通道建好后立刻补执行一次 —— 这次执行并不代表"现在条件满足"。
                //
                //   正确语义：本流程要用到注入通道时，**先确保通道就绪**，
                //   再在通道就绪的**当前时刻**重新判定条件；
                //   判定不通过就什么都不做（不许补发）。
                //
                //   注意：只对"真的要用通道"的流程做门控（见 UsesInjection），
                //   纯本地动作（等待/启动进程/关 BGI 等）不该被通道阻塞。
                if (usesChannel)
                {
                    // Channel gating uses actual scans only; a virtual sample cannot replay an old input.
                    scheduleSample = null;
                    var gate = await EnsureChannelBeforeScanAsync(flow, graph!.Ordered, sessionId, cfg, bringToForeground).ConfigureAwait(false);
                    if (!gate.Ready)
                    {
                        // 通道还没好：**本轮不判定条件、不执行动作**，
                        // 只把等待态挂到流程上让界面显示黄灯 + 提示。
                        flow.EnsurePlcModel();
                        var skipped = new RunResult
                        {
                            Message = gate.Message,
                            NextScan = scheduled ? new FlowScanSchedule(FlowScanSchedule.NextSecond(DateTime.Now), Wake: FlowWake.Accounts) : null
                        };
                        LastScanAt = DateTime.Now;
                        return skipped;
                    }
                    // ★ 通道刚建立：必须重新取时间，让条件在"通道就绪之后"判定。
                    time = DateTime.Now;
                }

                var previousScheduleScan = !manual && flow.Enabled && !flow.Paused ? flow.RecordScheduleScan(time) : null;
                if (scheduleSample.HasValue && (!previousScheduleScan.HasValue || scheduleSample.Value > previousScheduleScan.Value))
                    previousScheduleScan = scheduleSample;
                var watchAccounts = scheduled && !usesChannel && graph != null ? WatchAccountInputs(graph, flow, cfg) : null;
                string stateBefore = System.Text.Json.JsonSerializer.Serialize(flow);
                if (flow.Enabled && !flow.Paused)
                {
                    await CoopMainOnlineRuntime.ReconcileJoinsAsync(flow, cfg, n => TargetAccountId(n, flow.AccountId, cfg),
                        n => (graph == null || graph.Find(n.Id) == n) && cfg.Automations.Contains(flow) && flow.Nodes.Contains(n) && flow.Enabled && !flow.Paused &&
                            !ScheduleRunnerHost.IsShuttingDown, time).ConfigureAwait(false);
                    if (coopPlan && !CoopMainOnlinePlan.PrepareRound(flow, time, previousScheduleScan))
                        return new RunResult
                        {
                            Message = "上一轮联机动作结果待确认，已保留执行记录，暂不重复启动。",
                            NextScan = scheduled ? new FlowScanSchedule(time.AddSeconds(15), Wake: FlowWake.Accounts) : null
                        };
                    if (CoopAlternateOnlinePlan.IsGenerated(flow))
                        CoopAlternateOnlinePlan.StartNextRound(flow, time, previousScheduleScan);
                }
                var notificationAccounts = (graph?.Ordered ?? flow.Nodes).Where(SendsRawLog)
                    .Select(node => TargetAccountId(node, flow.AccountId, cfg)).Where(id => id.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                DateTime? retryAt = null;
                if (scheduled && coopPlan && flow.CoopSoloRetry is { } retry &&
                    flow.FindNode(CoopMainOnlinePlan.Schedule) is { } timer &&
                    retry.Next(flow, timer, time) is { } requested && requested <= time)
                {
                    if (retry.Current(flow)) retryAt = requested;
                    else flow.CoopSoloRetry = null;
                }
                var r = await PlcScanEngine.ScanWithCausesAsync(flow,
                    n => retryAt is { } at && n.Id == CoopMainOnlinePlan.Schedule
                        ? Task.FromResult(new PlcSignal(true) { ScheduleDay = at.Date, TriggerAt = at })
                        : ReadContactAsync(n, flow, sessionId, cfg, manual, time, mutable: true, previousScheduleScan,
                        retainOriginal: notificationAccounts.Length > 0),
                    (n, cause) => WriteOutputAsync(n, flow, sessionId, cfg, cause, bringToForeground, manual, scheduled), notificationAccounts.Length > 0, manual,
                    now: time, checkpoint: _ =>
                    {
                        if (!cfg.Automations.Contains(flow)) throw new InvalidOperationException("流程已删除，不能保存本次执行检查点。");
                        return ConfigStore.SaveConfirmedAsync(cfg);
                    },
                    allowDisabledManual: allowDisabledManual,
                    snapshotAtTrigger: notificationAccounts.Length == 0 ? null :
                        at => CaptureNotificationLogs(notificationAccounts, flow.AccountId, sessionId, at), graph: graph,
                    delayClock: static () => DateTime.Now,
                    pathFinished: (path, failed) => DesktopRecording.FinishPathAsync(flow, path, failed)).ConfigureAwait(false);
                string stateAfter = System.Text.Json.JsonSerializer.Serialize(flow);
                if (stateBefore != stateAfter && cfg.Automations.Contains(flow)) ConfigStore.Save(cfg);
                LastScanAt = DateTime.Now;
                // An injection channel can disconnect independently of the account/log snapshot.
                if (scheduled && graph != null)
                    r.NextScan = !usesChannel
                        ? FlowScanSchedule.AfterScan(flow, graph, time, r.Triggered, watchAccounts)
                        : new FlowScanSchedule(FlowScanSchedule.NextSecond(time), Wake: FlowWake.Accounts | FlowWake.Logs,
                            HoldEventsUntil: r.Triggered ? FlowScanSchedule.NextSecond(time) : null);
                Scanned?.Invoke(flow);
                if (manual && cfg.Automations.Contains(flow)) ConfigStore.Save(cfg);
                return r;
            }
            catch
            {
                if (scheduled && flow.CoopSoloRetry is { } receipt)
                {
                    flow.CoopSoloRetry = null;
                    // A failed pre-launch checkpoint rolls back the action but leaves its
                    // clock contact latched. Do not let that latch bypass the spent slot.
                    const string schedule = CoopMainOnlinePlan.Schedule;
                    if (receipt.RetryAt != null && flow.SatisfiedContacts.Contains(schedule) &&
                        flow.ContactPulseAt.GetValueOrDefault(schedule) != receipt.AttemptAt &&
                        flow.RunningActions.Count == 0 && flow.ActionResults.Count == 0 &&
                        PlcLogic.ConnectedPaths(flow).TryGetValue(schedule, out var path))
                        FlowRunLifecycle.ClearPath(flow, path);
                }
                // A failed checkpoint can end the scan before the normal path callback.
                await DesktopRecording.FinishPathAsync(flow, null, failed: true).ConfigureAwait(false);
                throw;
            }
            finally
            {
                lock (Sync) Running.Remove(flow.Id);
                if (manual) ManualScanCompleted?.Invoke(flow);
            }

            RunResult Invalid(string error, TimeSpan retry) => new()
            {
                ValidationError = error,
                Message = "流程结构不完整，无法运行\n" + error,
                NextScan = scheduled ? new FlowScanSchedule(DateTime.Now.Add(retry), Wake: FlowWake.Accounts | FlowWake.Logs) : null
            };
        }

        private readonly record struct AccountContactValue(string? User, bool HasSession, int SessionId, string? SessionState,
            bool BgiRunning, DogfoodEndingRoute Route);

        private static Func<bool>? WatchAccountInputs(PlcExecutionGraph graph, AutomationFlow flow, AppConfig cfg)
        {
            if (!graph.Contacts.Any(node => FlowScanSchedule.IsAccountContact(node.Type))) return null;
            string defaultAccount = flow.AccountId;
            var accounts = graph.Contacts.Where(node => FlowScanSchedule.IsAccountContact(node.Type))
                .Select(node => node.Get("user").Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(requested =>
                {
                    string bare = requested.Length == 0 ? "" : SessionService.BareName(requested);
                    string id = bare.Length == 0 ? defaultAccount : FindExactAccount(cfg, bare);
                    string user = UserOf(id, cfg);
                    return (bare, id, user, value: Read(id, user));
                }).ToArray();
            return () =>
            {
                if (flow.AccountId != defaultAccount) return true;
                foreach (var (bare, id, user, value) in accounts)
                {
                    if (bare.Length != 0 && FindExactAccount(cfg, bare) != id) return true;
                    if (Read(id, user) != value) return true;
                }
                return false;
            };

            static AccountContactValue Read(string id, string user)
            {
                var state = AccountStateCenter.Get(id) ?? AccountStateCenter.GetByUser(user);
                return state == null ? default : new(state.UserName, state.HasSession, state.SessionId,
                    state.SessionState, state.BgiRunning, state.DogfoodRoute);
            }
        }

        /// <summary>
        /// 本流程是否**真的要用注入通道**（模拟按键 / 鼠标移动 / 点击 / 滚轮）。
        ///
        /// ★ 只有这类动作才需要通道门控；纯本地动作（等待、启动进程、关 BGI、
        ///   启动一条龙……）不该因为通道没建好就整体卡住。
        /// </summary>
        private static bool UsesInjection(AutomationFlow flow)
        {
            foreach (var n in flow.Nodes)
            {
                if (n.Kind != FlowNodeKind.Action) continue;
                if (n.Type == FlowNodeType.ActKeyPress || n.Type == FlowNodeType.ActMouseMove
                    || n.Type == FlowNodeType.ActMouseClick || n.Type == FlowNodeType.ActMouseWheel)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 扫描前确保目标会话的注入通道就绪。
        ///
        /// 返回 Ready=false 表示"本轮跳过条件判定"：调用方**不得**执行任何动作，
        /// 只把等待态挂到流程上（界面黄灯 + 提示）。
        /// </summary>
        private static async Task<(bool Ready, string Message)> EnsureChannelBeforeScanAsync(
            AutomationFlow flow, IReadOnlyList<FlowNode> nodes, int flowSessionId, AppConfig cfg, bool allowLocalInput)
        {
            // 找本流程里第一个注入类动作，取它的真实目标会话号（可能指定了别的账号）。
            FlowNode? target = null;
            foreach (var n in nodes)
            {
                if (n.Kind != FlowNodeKind.Action) continue;
                if (n.Type == FlowNodeType.ActKeyPress || n.Type == FlowNodeType.ActMouseMove
                    || n.Type == FlowNodeType.ActMouseClick || n.Type == FlowNodeType.ActMouseWheel)
                { target = n; break; }
            }
            if (target == null) return (true, "");

            string accountId = TargetAccountId(target, flow.AccountId, cfg);
            if (IsConfiguredPrimaryTarget(accountId, cfg))
            {
                int primarySid = allowLocalInput ? PrimaryTargetSessionId(accountId, cfg) : 0;
                var selected = FlowActionBinding.ResolveTarget(target, flow.AccountId, cfg, out _);
                bool ready = primarySid > 0 && selected?.Id == accountId && AgentSecurity.InputDesktopReady(primarySid);
                flow.WaitingChannel = ready ? "" : "等待已解锁的本机主会话输入桌面…";
                if (!ready) flow.ResetScheduleScan();
                return (ready, flow.WaitingChannel);
            }
            var state = AccountStateCenter.Get(accountId) ?? AccountStateCenter.GetByUser(
                cfg.Accounts.FirstOrDefault(a => a.Id == accountId)?.UserName ?? "");
            int sid = TargetSessionId(target, flow.AccountId, flowSessionId, cfg);
            if (sid <= 0) sid = state?.SessionId ?? 0;

            // ★★ 会话不存在 ≠ 可以放行 ★★
            //
            //   实测（2026-11-20 17:16）：A2 的会话号取不到时这里直接 return(true)，
            //   于是条件照样判定、动作照样执行 → "目标账号没有会话" 失败，
            //   拦不住"先判定条件、通道完成再补执行"的问题。
            //   没有会话就说明**通道不可能就绪**，必须挡住，
            //   并且给出明确原因（而不是让动作层报一句听不懂的"没有会话"）。
            if (sid <= 0)
            {
                flow.ResetScheduleScan();
                string who = cfg.Accounts.FirstOrDefault(a => a.Id == accountId)?.UserName ?? accountId;
                flow.WaitingChannel = "等待「" + who + "」的会话上线 / 通道建立…";
                bool hasSession = state != null && state.HasSession;
                return (false, hasSession
                    ? "目标账号的会话号尚未就绪，本轮不判定条件（不会补发）"
                    : "目标账号当前没有登录会话，本轮不判定条件（不会补发）");
            }

            var relay = RelayClient.FindBySession(sid);
            if (relay != null && relay.IsConnected)
            {
                flow.WaitingChannel = "";
                return (true, "");
            }

            flow.ResetScheduleScan();
            flow.WaitingChannel = "等待注入通道建立（会话 " + sid + "）…";
            FlowRunner.ReportChannelWait?.Invoke(target.Title, "等待注入通道建立…");
            LogBus.Info("等待注入通道（门控）",
                "「" + flow.DisplayName + "」本轮先不判定条件，等会话 " + sid + " 的通道就绪");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ChannelWaitMs)
            {
                if (ScheduleRunnerHost.IsShuttingDown)
                {
                    flow.WaitingChannel = "";
                    return (false, "应用正在退出，已取消等待通道");
                }
                await Task.Delay(250).ConfigureAwait(false);
                relay = RelayClient.FindBySession(sid);
                if (relay != null && relay.IsConnected)
                {
                    flow.WaitingChannel = "";
                    FlowRunner.ReportChannelWait?.Invoke(target.Title, "");
                    LogBus.Info("通道已就绪（门控）",
                        "「" + flow.DisplayName + "」等待 " + sw.ElapsedMilliseconds + "ms 后开始判定条件");
                    return (true, "");
                }
            }

            flow.WaitingChannel = "";
            FlowRunner.ReportChannelWait?.Invoke(target.Title, "");
            return (false,
                "等待注入通道超时（" + (ChannelWaitMs / 1000) + " 秒）：会话 " + sid
                + " 仍未建立通道，本轮不判定条件（不会补发）");
        }

        internal static Task<PlcSignal> ReadPreviewContactAsync(FlowNode n, AutomationFlow flow, int sessionId, AppConfig cfg, DateTime time)
            => ReadContactAsync(n, flow, sessionId, cfg, false, time, mutable: false);

        private static async Task<PlcSignal> ReadContactAsync(FlowNode n, AutomationFlow flow, int flowSessionId,
            AppConfig cfg, bool manual, DateTime time, bool mutable, DateTime? previousScheduleScan = null,
            bool retainOriginal = false)
        {
            string accountId = TargetAccountId(n, flow.AccountId, cfg);
            int sid = TargetSessionId(n, flow.AccountId, flowSessionId, cfg);
            string user = UserOf(accountId, cfg);
            if (n.Get("user").Length > 0 && accountId.Length == 0) return new PlcSignal(false,false);
            var state = AccountStateCenter.Get(accountId) ?? AccountStateCenter.GetByUser(user);
            if (state == null && n.Type != FlowNodeType.TrigSchedule && n.Type != FlowNodeType.TrigInterval && n.Type != FlowNodeType.TrigManual && n.Type != FlowNodeType.TrigLogMatch && n.Type != FlowNodeType.CondTimeRange && n.Type != FlowNodeType.CondCompare && n.Type != FlowNodeType.CondLastResult && n.Type != FlowNodeType.CondChoice)
                return new PlcSignal(false,false);
            var now = time;
            switch (n.Type)
            {
                case FlowNodeType.TrigSchedule:
                    return PlcSchedule.Sample(flow, n, now, previousScheduleScan);
                case FlowNodeType.TrigInterval:
                {
                    int seconds = Math.Max(1, n.GetInt("intervalSeconds", 600));
                    bool canAdvance = mutable && flow.RunDayKey.Length > 0;
                    DateTime triggerAt = now;
                    if (flow.ContactPulseAt.TryGetValue(n.Id, out var last))
                    {
                        double elapsed = (now - last).TotalSeconds;
                        if (elapsed < seconds) return false;
                        int catchUp = n.GetInt("catchUpSeconds", 0);
                        if (catchUp > 0 && elapsed - seconds > catchUp)
                        {
                            if (canAdvance)
                            {
                                int restart = Math.Clamp(n.GetInt("restartSeconds", seconds), 1, seconds);
                                flow.ContactPulseAt[n.Id] = now.AddSeconds(restart - seconds);
                            }
                            return false;
                        }
                        triggerAt = last.AddSeconds(seconds);
                    }
                    if (canAdvance) flow.ContactPulseAt[n.Id] = now;
                    return new PlcSignal(true) { TriggerAt = triggerAt };
                }
                case FlowNodeType.TrigManual: return manual;
                case FlowNodeType.TrigSessionOnline:
                    return state?.HasSession == true && !string.Equals(state.SessionState, "Disc", StringComparison.OrdinalIgnoreCase);
                case FlowNodeType.TrigBgiIdle:
                    return state?.BgiRunning == true && (now - state.BgiLogWrite).TotalSeconds >= n.GetInt("idleSeconds", 300);
                case FlowNodeType.TrigScriptGroup:
                case FlowNodeType.CondScriptGroupState:
                    if (state is not { Bound: true } || !string.Equals(accountId, state.AccountId, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(user, state.UserName, StringComparison.OrdinalIgnoreCase))
                        return new PlcSignal(false, false);
                    return await ReadGroupContactAsync(n, state, now).ConfigureAwait(false);
                case FlowNodeType.TrigDogfoodRoute:
                case FlowNodeType.CondDogfoodRoute:
                {
                    // ★ 狗粮保持 04:00 业务日（用户确认），数据直接从 AccountState 取。
                    var route = CoopMainOnlineRuntime.IsGenerated(flow)
                        ? CoopMainOnlineRuntime.Route(flow, now) : state?.DogfoodRoute ?? DogfoodEndingRoute.Unknown;
                    return route != DogfoodEndingRoute.Unknown && (route == DogfoodEndingRoute.EndingA) == n.GetBool("expectA", false);
                }
                case FlowNodeType.CondBgiTaskCompleted:
                    return CoopMainOnlineRuntime.ReadCompletion(flow, n, BgiExeOf(accountId, cfg), mutable);
                case FlowNodeType.CondCoopLogAfterBulk:
                    return CoopMainOnlineRuntime.ReadJoinLog(flow, n, now, mutable);
                case FlowNodeType.CondCoopHostFinished:
                    return CoopMainOnlineRuntime.ReadHostedRideCompletion(flow);
                case FlowNodeType.CondCoopHostFailed:
                    return CoopMainOnlineRuntime.ReadHostedRideFailure(flow, mutable);
                case FlowNodeType.CondBgiRunning: return state != null && (state.BgiRunning == n.GetBool("expect", true));
                case FlowNodeType.CondBgiActive: return state?.BgiRunning == true && (now - state.BgiLogWrite).TotalSeconds <= n.GetInt("withinSeconds", 120);
                case FlowNodeType.CondGenshinRunning:
                    if (state == null) return false;
                    return ProcessOwnerSnapshot.Exists("YuanShen", user, sid) == n.GetBool("expect", true);
                case FlowNodeType.CondChoice: return true;
                case FlowNodeType.CondTimeRange:
                {
                    if (!TimeSpan.TryParse(n.Get("from", "00:00"), out var from) || !TimeSpan.TryParse(n.Get("to", "23:59"), out var to)) return false;
                    return from <= to ? now.TimeOfDay >= from && now.TimeOfDay <= to : now.TimeOfDay >= from || now.TimeOfDay <= to;
                }
                case FlowNodeType.TrigLogMatch:
                {
                    var tail = BgiLogCenter.ReadAutomationTail(accountId, user, refresh: mutable);
                    if (tail == null) return false;
                    FlowLogSource? source = tail.Source == null ? null : new(tail.AccountId,
                        AccountStateCenter.Get(tail.AccountId)?.SessionId ?? sid, tail.Source);
                    bool changed = !flow.LogTriggers.TryGetValue(n.Id, out var latch) || latch.Cursor != tail.LastSeq || latch.Source != source;
                    var refs = changed ? new LogLineRef[tail.Lines.Count] : Array.Empty<LogLineRef>();
                    for (int i = 0; i < refs.Length; i++)
                    {
                        var line = tail.Lines[i];
                        refs[i] = new LogLineRef(line.Seq, line.At, line.Level, line.Text, retainOriginal ? line.Original : null);
                    }
                    return LogLatch.Scan(flow, n, refs, tail.LastSeq, DateTime.Now, mutable, source);
                }
                case FlowNodeType.CondLogContains:
                case FlowNodeType.CondLogMissing:
                {
                    // ★ 统一从 BgiLogCenter 的尾窗取原文（唯一保留原文的地方）。
                    //   未绑定 BGI 路径 → 没有数据 → 条件不满足（编辑器里已不列出这类账号）。
                    // ★ 2026-11-26：直接读 BgiLogCenter 的版本缓存快照（约 1 秒新鲜度），
                    //   不再读 AccountState 里 30 秒才同步一次的副本。详见 LiveLog。
                    var live = LiveLog(accountId, user);
                    int within = Math.Max(1, n.GetInt("withinSeconds", 120));
                    string text = live?.TailText ?? state?.RecentLog ?? "";
                    if (text.Length == 0 || !PlcLogMatcher.ValidPattern(n.Get("pattern"), n.GetBool("isRegex", false))) return new PlcSignal(false,false);
                    bool hit = PlcLogMatcher.Contains(text, n.Get("pattern"), n.GetBool("isRegex", false), n.Get("level"), within, now);
                    return n.Type == FlowNodeType.CondLogMissing ? !hit : hit;
                }
                case FlowNodeType.CondLogHasError:
                {
                    string text = LiveLog(accountId, user)?.TailText ?? state?.RecentLog ?? "";
                    return PlcLogMatcher.HasError(text, Math.Max(1, n.GetInt("withinSeconds", 300)), now);
                }
                case FlowNodeType.CondProcessExists:
                {
                    string p = n.Get("process").Trim(); if (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) p = p[..^4];
                    bool exists = ProcessOwnerSnapshot.Exists(p, user);
                    return exists != n.Get("expect", "存在").Equals("不存在", StringComparison.OrdinalIgnoreCase);
                }
                case FlowNodeType.CondBgiLiveState:
                {
                    bool running = state?.BgiRunning == true;
                    bool output = running && (now - state!.BgiLogWrite).TotalMinutes <= Math.Max(1,n.GetInt("idleMinutes",5));
                    return n.Get("expect", "running") switch { "running" => output, "idle" => running && !output, "stopped" => !running, _ => false };
                }
                case FlowNodeType.CondSessionState:
                {
                    if (state == null || !state.HasSession) return n.Get("expect", "active") == "none";
                    bool active = !string.Equals(state.SessionState, "Disc", StringComparison.OrdinalIgnoreCase);
                    return n.Get("expect", "active") == "active" ? active : n.Get("expect") == "disc" ? !active : false;
                }
                case FlowNodeType.CondWindowForeground:
                {
                    if (sid <= 0) return false;
                    var relay = RelayClient.FindBySession(sid); if (relay == null) return false;
                    var response = await relay.ForegroundAsync().ConfigureAwait(false);
                    return response?.Ok == true && (n.Get("title").Length == 0 || (response.Message ?? "").Contains(n.Get("title"), StringComparison.OrdinalIgnoreCase));
                }
                case FlowNodeType.CondLastResult:
                {
                    var last = PreviousAction(flow, n);
                    if (last == null) return false;
                    return n.Get("expect", "ok") == "any" || (n.Get("expect") == "ok") == last.Ok;
                }
                case FlowNodeType.CondCompare:
                {
                    string left = n.Get("left", "now"); double lv;
                    if (left == "now" || left == "nowTime") lv = now.Hour * 60 + now.Minute;
                    else if (left == "lastElapsed") { var last = PreviousAction(flow, n); if (last == null) return false; lv = last.ElapsedSeconds; }
                    else if (!double.TryParse(left, out lv)) return false;
                    double rv; if (left == "now" || left == "nowTime") { if (!TryParseTime(n.Get("right"), out rv)) return false; }
                    else if (!double.TryParse(n.Get("right"), out rv)) return false;
                    return n.Get("op", ">") switch { ">" => lv > rv, ">=" => lv >= rv, "<" => lv < rv, "<=" => lv <= rv, "==" => Math.Abs(lv-rv)<.0001, "!=" => Math.Abs(lv-rv)>=.0001, _ => false };
                }
                default: return false;
            }
        }

        /// <summary>
        /// 自动化读取 BGI 日志派生数据的**唯一入口**（尾窗 / 行序号 / 配置组状态）。
        ///
        /// ★ 2026-11-26 修「自动化拿不到第一时间数据」：
        ///   原来读 AccountState.RecentLog / LogTail / Groups —— 那是 AccountStateCenter
        ///   在刷新轮里从快照**拷过去**的副本，空闲时 30 秒才刷一次（IdleRefreshMs），
        ///   于是 5 秒时间窗的「日志包含」基本永远看不到新行。
        ///
        ///   现在直接取 BgiLogCenter.Snapshot：
        ///     · 不读文件、不解析 —— 日志仍只由数据中心单遍流式消费一次；
        ///     · 快照按 Version 缓存，日志没变时返回同一个对象（一次字典查找）；
        ///     · 数据中心 1 秒合并一次，所以新鲜度约 1 秒。
        ///   未绑定 / 尚未扫描时返回 null，调用方回退到 AccountState。
        /// </summary>
        private static BgiLogSnapshot? LiveLog(string accountId, string user)
        {
            try
            {
                return BgiLogCenter.Snapshot(accountId)
                    ?? (user.Length > 0 ? BgiLogCenter.SnapshotByUser(user) : null);
            }
            catch { return null; }
        }

        private static async Task<PlcSignal> ReadGroupContactAsync(FlowNode n, AccountState state, DateTime now)
        {
            string expect = n.Get("expect", "finished");
            string name = n.Get("group").Trim().Trim('"').Trim();
            if (name.Length == 0 || expect is not ("never" or "running" or "finished" or "done" or "failed"))
                return new PlcSignal(false, false);
            var run = await BgiLogCenter.ReadContactGroupAsync(state, name, now).ConfigureAwait(false);
            if (run == null) return new PlcSignal(false, false);
            bool matches = expect switch
            {
                "never" => run.State == ScriptGroupState.Never,
                "running" => run.State == ScriptGroupState.Running,
                "finished" or "done" => run.State == ScriptGroupState.Finished,
                _ => run.CountsAsFailure,
            };
            return new PlcSignal(matches) { ObservedGroupState = run.State.ToString() };
        }

        private static FlowActionResult? PreviousAction(AutomationFlow flow, FlowNode contact)
        {
            foreach (var id in flow.SourcesOf(contact.Id))
            {
                var source = flow.FindNode(id);
                if (source != null && flow.ActionResults.TryGetValue(source.Id, out var direct)) return direct;
            }
            return null; // 多上游时没有唯一“上一步”，禁止任选一个结果污染支路。
        }

        private static async Task<FlowActionResult> WriteOutputAsync(FlowNode n, AutomationFlow flow, int sid, AppConfig cfg,
            FlowTriggerCause cause, bool bringToForeground, bool manual, bool scheduled)
        {
            var ct = ScheduleRunnerHost.ShutdownCts.Token;
            ct.ThrowIfCancellationRequested();
            bool Allowed() => !ct.IsCancellationRequested && cfg.Automations.Contains(flow) && flow.Nodes.Contains(n)
                && (manual || flow.Enabled && !flow.Paused);
            if (!Allowed()) return new FlowActionResult { Ok = false, Message = "流程已停用或更改，动作已取消。" };
            if (FlowNodeCatalog.IsSystemCommand(n.Type) && (!bringToForeground || App.IsCoopClient))
                return new FlowActionResult { Message = "请从电脑端或本机自动化调度执行 Shell 和电源选项。" };
            if (n.Type == FlowNodeType.ActModuleAction)
            {
                if (!bringToForeground)
                    return new FlowActionResult { Message = "请从电脑端或自动化调度执行桌面模块动作。" };
                var target = FlowActionBinding.ResolveTarget(n, flow.AccountId, cfg, out string error);
                if (target == null) return new FlowActionResult { Message = error };
                bool Authorized() => Allowed() && ReferenceEquals(App.Config, cfg) &&
                    ReferenceEquals(FlowActionBinding.ResolveTarget(n, flow.AccountId, cfg, out _), target);
                return await FlowModuleActions.RunAsync(n, target.Id, Authorized, ct).ConfigureAwait(false);
            }
            bool runsShortcut = n.Type == FlowNodeType.ActRunAction;
            string account = runsShortcut ? flow.AccountId : TargetAccountId(n, flow.AccountId, cfg);
            int targetSid = runsShortcut ? sid : TargetSessionId(n, flow.AccountId, sid, cfg);
            if (n.Type == FlowNodeType.ActCoopWaitRoomJoin)
                return await CoopMainOnlineRuntime.JoinAsync(flow, n, account, Allowed, manual: manual).ConfigureAwait(false);
            if (n.Type == FlowNodeType.ActCoopFinish)
                return new FlowActionResult
                {
                    Ok = n.Id == CoopMainOnlinePlan.RunAfterHostedRide ? CoopMainOnlineRuntime.ReadHostedRideCompletion(flow).Value :
                        CoopMainOnlineRuntime.IsGenerated(flow) && CoopMainOnlineRuntime.Route(flow, DateTime.Now) == DogfoodEndingRoute.EndingB,
                    Message = n.Id == CoopMainOnlinePlan.RunAfterHostedRide ? "本车正常结束。" : "B 线本轮处理结束。",
                };
            if (CoopMainOnlineRuntime.IsGenerated(flow) && CoopMainOnlinePlan.IsTask(n))
                return await CoopMainOnlineRuntime.RunTaskAsync(flow, n, sid, cfg, Allowed, scheduled).ConfigureAwait(false);
            Func<bool> authorize = Allowed;
            if (FlowNodeCatalog.IsRecording(n.Type) || FlowNodeCatalog.IsSystemCommand(n.Type) ||
                n.Type is FlowNodeType.ActCoopWaitRoomOffline or FlowNodeType.ActSessionLogin or FlowNodeType.ActSessionLogoff or FlowNodeType.ActSessionReconnect
                or FlowNodeType.ActStartBgi or FlowNodeType.ActStopBgi or FlowNodeType.ActStartOneDragon or FlowNodeType.ActStartGroups
                or FlowNodeType.ActCloseGenshin or FlowNodeType.ActLaunchProcess or FlowNodeType.ActKillProcess)
            {
                var target = FlowActionBinding.ResolveTarget(n, flow.AccountId, cfg, out string error);
                if (target == null) return new FlowActionResult { Ok = false, Message = error };
                account = target.Id;
                targetSid = bringToForeground && IsConfiguredPrimaryTarget(account, cfg)
                    ? PrimaryTargetSessionId(account, cfg)
                    : account == flow.AccountId ? sid : AccountStateCenter.Get(account)?.SessionId ?? 0;
                authorize = () => Allowed() && ReferenceEquals(FlowActionBinding.ResolveTarget(n, flow.AccountId, cfg, out _), target);
            }
            if (!bringToForeground && IsConfiguredPrimaryTarget(account, cfg))
                return new FlowActionResult { Ok = false, Message = "主会话的动作需要从本机桌面或自动化调度执行。" };
            if (n.Type == FlowNodeType.ActCoopWaitRoomOffline)
                return await CoopMainOnlineRuntime.OfflineWaitingAsync(flow, n, account, authorize).ConfigureAwait(false);
            IReadOnlyList<string>? rawLines = SendsRawLog(n)
                ? NotificationLogLines(account, targetSid, cause) : null;
            var outcome = await RunActionAsync(n, account, targetSid, cfg, flow, rawLines, bringToForeground, ct, authorize)
                .ConfigureAwait(false);
            return new FlowActionResult { Ok = outcome.Ok, Message = outcome.Message, OutcomeUnknown = outcome.OutcomeUnknown };
        }

        private static bool SendsRawLog(FlowNode n) => n.Type == FlowNodeType.ActSendThirdPartyNotification &&
            n.GetBool(FlowNodeCatalog.NotificationRawLogKey, true);

        private static FlowTimedLogSnapshot[] CaptureNotificationLogs(string[] accounts, string flowAccount, int flowSid, DateTime at)
        {
            var snapshots = new FlowTimedLogSnapshot[accounts.Length];
            for (int i = 0; i < accounts.Length; i++)
            {
                string id = accounts[i];
                int sid = AccountStateCenter.Get(id)?.SessionId ?? (id == flowAccount ? flowSid : 0);
                var tail = TryReadNotificationTail(id, refresh: true);
                snapshots[i] = tail == null ? new(new FlowLogSource(id, sid, null), []) : tail.Capture(at, sid);
            }
            return snapshots;
        }

        private static IReadOnlyList<string> NotificationLogLines(string account, int targetSid, FlowTriggerCause cause)
        {
            if (account.Length == 0 || (cause.HasLogTrigger ? cause.Logs.Count == 0 : cause.TriggerTimes.Count == 0)) return [];
            var tail = TryReadNotificationTail(account, refresh: !cause.HasLogTrigger);
            return tail?.LinesForCause(account, AccountStateCenter.Get(account)?.SessionId ?? targetSid, cause) ?? [];
        }

        private static BgiLogTail? TryReadNotificationTail(string account, bool refresh)
        {
            try { return BgiLogCenter.ReadAutomationTail(account, "", refresh); }
            catch (Exception ex)
            {
                App.AppendErrorLog("FlowRunner.NotificationLog", ex);
                return null;
            }
        }

        private static bool TryParseTime(string s, out double minutes)
        {
            minutes = 0;
            if (!TimeSpan.TryParse(s, out var t)) return false;
            minutes = t.TotalMinutes; return true;
        }


        // ── 执行器 ──────────────────────────────────────────────────

        private static ProgramLaunchMode? ReadLaunchMode(FlowNode node) => FlowNodeCatalog.ReadLaunchMode(node) switch
        {
            FlowNodeCatalog.LaunchModeChildProcess => ProgramLaunchMode.ChildProcess,
            FlowNodeCatalog.LaunchModeExplorer => ProgramLaunchMode.Explorer,
            FlowNodeCatalog.LaunchModeHiddenBat => ProgramLaunchMode.HiddenBat,
            _ => null
        };

        private readonly record struct ActionOutcome(bool Ok, string Message, bool OutcomeUnknown = false)
        {
            public static implicit operator ActionOutcome((bool Ok, string Message) result) => new(result.Ok, result.Message);
        }

        private static async Task<ActionOutcome> RunActionAsync(FlowNode a, string accountId, int sessionId, AppConfig cfg,
            AutomationFlow flow, IReadOnlyList<string>? rawLines, bool bringToForeground, CancellationToken ct, Func<bool> allowed)
        {
            try
            {
                bool MayLaunch() => allowed() && AccountScope.Allows(UserOf(accountId, cfg), cfg);
                if (!allowed()) return (false, "流程或目标账号已更改，动作已取消。");
                if (LanAgentHost.IsPaired(accountId) && a.Type is not (FlowNodeType.ActRunAction or FlowNodeType.ActDelay or FlowNodeType.ActSendThirdPartyNotification))
                    return (false, "该目标位于局域网设备上，请选用已配对账号的快捷动作。");
                switch (a.Type)
                {
                    case FlowNodeType.ActSendThirdPartyNotification:
                        return await FlowNotificationDispatcher.SendAsync(accountId, a, rawLines ?? Array.Empty<string>()).ConfigureAwait(false);
                    case FlowNodeType.ActSessionLogin:
                    case FlowNodeType.ActSessionLogoff:
                    case FlowNodeType.ActSessionReconnect:
                    {
                        // ★ 3.3.49：会话操作。目标账号取「节点 user 优先，否则流程账号」。
                        var bridge = AuthorizedSessionOpBridge;
                        if (bridge == null) return (false, "会话操作未就绪（控制台未注册）");
                        var target = cfg.Accounts.SingleOrDefault(account => account?.Id == accountId);
                        if (target == null) return (false, "找不到目标会话账号。");
                        string user = target.UserName;
                        var backend = target.RdpBackend;
                        var address = ModuleMessaging.RdpTarget.From(target);
                        var credential = target.PasswordCipher;
                        var actionType = a.Type;
                        var kind = actionType switch
                        {
                            FlowNodeType.ActSessionLogin => SessionOpKind.Login,
                            FlowNodeType.ActSessionLogoff => SessionOpKind.Logoff,
                            _ => SessionOpKind.Reconnect,
                        };
                        int wait = a.Type == FlowNodeType.ActSessionLogin ? a.GetInt("waitSeconds", 0) : 0;
                        string bareUser = SessionService.BareName(user);
                        bool SelectedSession() => allowed() && ReferenceEquals(App.Config, cfg) && a.Type == actionType &&
                            target.RdpBackend == backend && ModuleMessaging.RdpTarget.From(target) == address &&
                            target.PasswordCipher == credential && bareUser.Length > 0 &&
                            cfg.Accounts.Count(account => account != null && string.Equals(SessionService.BareName(account.UserName),
                                bareUser, StringComparison.OrdinalIgnoreCase)) == 1;
                        var res = await bridge(target, kind, wait, SelectedSession)
                            .ConfigureAwait(false);
                        return (res.ok, res.msg);
                    }
                    case FlowNodeType.ActRunAction:
                    {
                        var act = FlowActionBinding.Resolve(a, accountId, cfg, out _, out string error);
                        if (act == null) return (false, error);
                        var r = await ActionService.ExecuteAutomationActionAsync(act, cfg, ct,
                            bringToForeground: bringToForeground, authorize: () => allowed() &&
                                ReferenceEquals(FlowActionBinding.Resolve(a, flow.AccountId, cfg, out _, out _), act),
                            allowConfiguredPrimary: bringToForeground).ConfigureAwait(false);
                        return new ActionOutcome(r.Ok, r.Message, r.OutcomeUnknown);
                    }
                    case FlowNodeType.ActStopBgi:
                    {
                        if (BindLocalSession(accountId, sessionId, cfg, allowed, out _) is not { } ownsSession)
                            return (false, "无法核实本机的目标 Windows 用户和会话。");
                        string configuredExe = BgiExeOf(accountId, cfg);
                        if (!SoulLink.Relay.BgiSessionLaunch.TryExecutable(configuredExe, out string exe))
                            return (false, "停止 BetterGI 需要当前账号已绑定的程序路径。");
                        var p = await BgiStartGuard.BeforeStartAsync(sessionId, exe, ct, authorize: () => ownsSession() &&
                            string.Equals(BgiExeOf(accountId, cfg), configuredExe, StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
                        return (p.Ok, p.Message);
                    }
                    case FlowNodeType.ActStartBgi:
                    {
                        if (ReadLaunchMode(a) is not { } launchMode) return (false, "程序启动方式无效。");
                        if (BindLocalSession(accountId, sessionId, cfg, allowed, out string ownerSid) is not { } ownsSession)
                            return (false, "无法核实本机的目标 Windows 用户和会话。");
                        string exe = BgiExeOf(accountId, cfg);
                        if (!File.Exists(exe)) return (false, "找不到 BetterGI.exe");
                        if (!SoulLink.Relay.BgiSessionLaunch.TryExecutable(exe, out _)) return (false, "当前账号绑定的程序不是有效的 BetterGI.exe。");
                        var r = await ActionService.LaunchFlowProgramAsync(accountId, sessionId, ownerSid, exe, a.Get("args"), "", ct,
                            () => ownsSession() && MayLaunch(), bringToForeground, launchMode).ConfigureAwait(false);
                        return (r.Ok, r.Message);
                    }
                    case FlowNodeType.ActStartOneDragon:
                    case FlowNodeType.ActStartGroups:
                    {
                        string exe = BgiExeOf(accountId, cfg);
                        if (!File.Exists(exe)) return (false, "找不到 BetterGI.exe");
                        if (BindLocalSession(accountId, sessionId, cfg, allowed, out string ownerSid) is not { } ownsSession)
                            return (false, "无法核实本机的目标 Windows 用户和会话。");
                        if (CoopMainOnlineRuntime.BlockingRide(accountId, a.Title) is { } blocked) return (false, blocked);
                        string mode = a.Get(FlowNodeCatalog.BgiQueueModeKey, FlowNodeCatalog.BgiQueueOff);
                        if (mode != FlowNodeCatalog.BgiQueueOff)
                        {
                            if (!FlowNodeCatalog.IsBgiAssistantEnabled(mode)) return (false, "茶包助手接口设置无效");
                            bool oneDragon = a.Type == FlowNodeType.ActStartOneDragon;
                            string taskName = a.Get(oneDragon ? "name" : "groups").Trim().Trim('"');
                            if (string.IsNullOrWhiteSpace(taskName))
                                return (false, oneDragon ? "启用茶包版队列通道时，请选择具体的一条龙" : "没有填配置组名");
                            var submission = await BgiQueueDispatcher.SubmitQuickActionAsync(sessionId, ownerSid, false, exe,
                                oneDragon ? taskName : null, oneDragon ? [] : [taskName], ct, ownsSession).ConfigureAwait(false);
                            return new ActionOutcome(submission.Ok, submission.Message, submission.OutcomeUnknown);
                        }
                        if (ReadLaunchMode(a) is not { } launchMode) return (false, "程序启动方式无效。");
                        string args;
                        string? dragonName = null;
                        if (a.Type == FlowNodeType.ActStartOneDragon)
                        {
                            dragonName = a.Get("name").Trim().Replace("\"", "");
                            args = dragonName.Length == 0 ? "--startOneDragon" : "--startOneDragon \"" + dragonName + "\"";
                        }
                        else
                        {
                            string groups = a.Get("groups").Trim();
                            if (groups.Length == 0) return (false, "没有填配置组名"); // 校验先于停止旧任务
                            args = "--startGroups \"" + groups.Replace("\"", "") + "\"";
                        }
                        if (!SoulLink.Relay.BgiSessionLaunch.TryExecutable(exe, out _)) return (false, "当前账号绑定的程序不是有效的 BetterGI.exe。");
                        var baseline = dragonName == null ? default : BgiDataCenter.ReadTaskLogBaseline(exe, DateTime.Now);
                        bool BoundGameTarget()
                        {
                            string user = UserOf(accountId, cfg);
                            return string.Equals(BgiPathResolver.GetBoundPath(user), exe, StringComparison.OrdinalIgnoreCase) &&
                                !BgiPathResolver.HasSharedBoundDirectory(user, exe);
                        }
                        bool restoreGame = dragonName != null && launchMode == ProgramLaunchMode.ChildProcess && BoundGameTarget();
                        var requested = DateTime.UtcNow;
                        var r = await ActionService.LaunchFlowProgramAsync(accountId, sessionId, ownerSid, exe, args, "", ct,
                            () => ownsSession() && MayLaunch() && (!restoreGame || BoundGameTarget()),
                            bringToForeground, launchMode, restoreGame).ConfigureAwait(false);
                        if (!r.Ok || dragonName == null) return (r.Ok, r.Message);
                        bool Current() => ownsSession() && MayLaunch() &&
                            string.Equals(BgiExeOf(accountId, cfg), exe, StringComparison.OrdinalIgnoreCase);
                        return await ConfirmDragonStartAsync(exe, dragonName, sessionId, ownerSid, r.LaunchedPid,
                            launchMode, requested, baseline, Current, ct).ConfigureAwait(false);
                    }
                    case FlowNodeType.ActCloseGenshin:
                    {
                        if (BindLocalSession(accountId, sessionId, cfg, allowed, out _) is not { } ownsSession)
                            return (false, "无法核实本机的目标 Windows 用户和会话。");
                        var p = await BgiTaskPreparer.PrepareAsync(sessionId, "", false, true, 1, ct, ownsSession)
                            .ConfigureAwait(false);
                        return (p.Ok, p.Message);
                    }
                    case FlowNodeType.ActMouseClick:
                    case FlowNodeType.ActMouseMove:
                    case FlowNodeType.ActMouseWheel:
                    case FlowNodeType.ActKeyPress:
                    {
                        if (!IsConfiguredPrimaryTarget(accountId, cfg))
                            return await RunInputAsync(a, sessionId, flow).ConfigureAwait(false);
                        if (!bringToForeground)
                            return (false, "主会话的键鼠动作需要从本机桌面或自动化调度执行。");
                        var target = FlowActionBinding.ResolveTarget(a, flow.AccountId, cfg, out string error);
                        if (target?.Id != accountId) return (false, error);
                        int primarySid = PrimaryTargetSessionId(accountId, cfg);
                        bool StillSelected() => allowed() && ReferenceEquals(QuickActionPlan.ConfiguredPrimaryAccount(cfg), target) &&
                            ReferenceEquals(FlowActionBinding.ResolveTarget(a, flow.AccountId, cfg, out _), target);
                        if (BindLocalSession(accountId, primarySid, cfg, StillSelected, out _) is not { } ownsSession)
                            return (false, "无法核实当前主会话的 Windows 用户。");
                        return await RunLocalInputAsync(a, primarySid, ownsSession, ct).ConfigureAwait(false);
                    }
                    case FlowNodeType.ActJoinRoom:
                    {
                        string code = a.Get("code").Trim(), userName = UserOf(accountId, cfg);
                        if (code.Length == 0) return (false, "没有填写房间码");
                        string display = cfg.Accounts.FirstOrDefault(x => x.Id == accountId)?.DisplayName;
                        if (string.IsNullOrWhiteSpace(display)) display = userName;
                        var r = await LobbyApi.JoinAsync(code, display, "").ConfigureAwait(false);
                        return (r.Ok, r.Message + (r.Room != null ? "（" + r.Room.Title + "）" : ""));
                    }
                    case FlowNodeType.ActShell:
                    case FlowNodeType.ActPowerOptions:
                    {
                        if (FlowNodeCatalog.CommandIssue(a) is { } issue) return (false, issue.Message);
                        if (BindLocalSession(accountId, sessionId, cfg, MayLaunch, out string ownerSid) is not { } ownsSession ||
                            SessionExplorer.InspectLoggedOn(sessionId) is not { } session || session.OwnerSid != ownerSid)
                            return (false, "无法核实本机的目标 Windows 用户和会话。");
                        var type = a.Type;
                        bool power = type == FlowNodeType.ActPowerOptions;
                        string Mode() => power ? a.Get("power") : a.Get("shellMode", "powershell");
                        string mode = Mode();
                        string Content() => power ? "" : a.Get(mode == "file" ? "path" : "command");
                        string DirectoryValue() => power ? "" : a.Get(FlowNodeCatalog.WorkingDirectoryKey);
                        string content = Content(), directory = DirectoryValue();
                        bool Authorized() => ReferenceEquals(App.Config, cfg) && a.Type == type && Mode() == mode &&
                            Content() == content && DirectoryValue() == directory && ownsSession();
                        if (!Authorized() || FlowNodeCatalog.CommandIssue(a) != null)
                            return (false, "动作或登录会话已变化。");
                        var request = new SessionProgramLaunch.Request(session, "", content, directory, false, FlowMode: mode);
                        var result = await SessionProgramDispatch.RunAsync(request, Authorized, ct).ConfigureAwait(false);
                        return new ActionOutcome(result.Ok, result.Message, result.Message == SessionProgramDispatch.MissingCommandReceipt);
                    }
                    case FlowNodeType.ActLaunchProcess:
                    {
                        if (ReadLaunchMode(a) is not { } launchMode) return (false, "程序启动方式无效。");
                        if (BindLocalSession(accountId, sessionId, cfg, allowed, out string ownerSid) is not { } ownsSession)
                            return (false, "无法核实本机的目标 Windows 用户和会话。");
                        string path = ActionService.ResolveProgramPath(a.Get("path"));
                        if (SystemLauncher.IsBatchFile(path))
                        {
                            if (!ActionService.IsLocalBatchPath(path)) return (false, "批处理需要本机磁盘上的完整脚本路径。");
                            launchMode = ProgramLaunchMode.HiddenBat;
                        }
                        if (!File.Exists(path)) return (false, "程序或脚本不存在：" + path);
                        if (!ActionService.TryResolveWorkingDirectory(a.Get(FlowNodeCatalog.WorkingDirectoryKey), out string directory))
                            return (false, ActionService.InvalidWorkingDirectory);
                        if (directory.Length == 0) directory = Path.GetDirectoryName(path) ?? "";
                        var r = await ActionService.LaunchFlowProgramAsync(accountId, sessionId, ownerSid, path, a.Get("args"),
                            directory, ct, () => ownsSession() && MayLaunch(), bringToForeground, launchMode).ConfigureAwait(false);
                        return (r.Ok, r.Message);
                    }
                    case FlowNodeType.ActKillProcess:
                    {
                        if (BindLocalSession(accountId, sessionId, cfg, allowed, out string ownerSid) is not { } ownsSession)
                            return (false, "无法核实本机的目标 Windows 用户和会话。");
                        string name = a.Get("process").Trim();
                        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                        if (name.Length == 0) return (false, "没有填写进程名");
                        bool force = a.GetBool("force", true);
                        int killed = 0, unresolved = 0;
                        Process[] matches = Process.GetProcessesByName(name);
                        try
                        {
                            foreach (var p in matches)
                            {
                                try
                                {
                                    if (p.SessionId != sessionId || p.Id == Environment.ProcessId) continue;
                                    _ = p.SafeHandle;
                                    var owner = BrokerSecurity.InspectProcess(p.Id);
                                    if (owner.SessionId != sessionId || owner.Sid != ownerSid) continue;
                                    ct.ThrowIfCancellationRequested();
                                    if (!ownsSession()) return (false, "目标账号或登录会话已变化，已停止关闭进程。");
                                    if (force) { p.Kill(entireProcessTree: false); p.WaitForExit(5000); }
                                    else if (!p.CloseMainWindow()) continue;
                                    killed++;
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException) { unresolved++; }
                            }
                        }
                        finally { foreach (var p in matches) p.Dispose(); }
                        if (unresolved > 0) return (false, "有进程无法核实或关闭。已请求关闭 " + killed + " 个。");
                        // 已经是目标状态也算成功；OUT 不应因“没有可关闭进程”永久失败。
                        return (true, killed > 0 ? "已请求结束 " + killed + " 个 " + name + " 进程" : "目标账号下没有 " + name + " 进程");
                    }
                    // ★★ 3.2.8：录制回放执行器 ★★
                    case FlowNodeType.ActSendQqScreenshot:
                    {
                        if (DesktopPlugins.GetActive(MessageSubscriptions.QqId) is not ISessionPictureMessenger messenger)
                            return (false, "QQ 机器人模块尚未启用。");
                        var sent = await messenger.SendScreenshotAsync(accountId).ConfigureAwait(false);
                        return (sent.Ok, sent.Message);
                    }
                    case FlowNodeType.ActScreenshot:
                    {
                        string tag = UserTagOf(accountId, cfg);
                        string trig = a.Get("trigger").Trim();
                        await ModuleMessaging.SaveAutomationScreenshotAsync(accountId, sessionId, tag, trig,
                            () => ReferenceEquals(cfg, App.Config) && LocalLaunchOwner(accountId, sessionId, cfg) != null,
                            CancellationToken.None).ConfigureAwait(false);
                        return (true, "已保存截图");
                    }

                    case FlowNodeType.ActSaveRecording:
                    case FlowNodeType.ActStartRecording:
                    case FlowNodeType.ActStopRecording:
                    {
                        string setup = RecordingSetupError(a, flow.AccountId, cfg, out var target);
                        if (setup.Length > 0) return (false, setup);
                        if (target == null || target.Id != accountId || sessionId <= 0)
                            return (false, "无法确认目标账号的在线会话，请检查账号与 RDP 连接。");
                        if (FlowNodeCatalog.RecordingIssue(a, cfg.Settings.RecordKeepSeconds) is { } issue)
                            return (false, issue.Message);
                        var result = await DesktopRecording.ExecuteAsync(flow, a, target, sessionId, cfg, ct, allowed)
                            .ConfigureAwait(false);
                        string receipt = string.IsNullOrWhiteSpace(result.Directory) ? result.Message
                            : result.Message + " · 保存目录 " + result.Directory;
                        return (result.Ok, receipt);
                    }

                    case FlowNodeType.ActDelay:
                    {
                        int seconds = Math.Clamp(a.GetInt("seconds", 10), 0, 3600);
                        if (seconds > 0) await Task.Delay(TimeSpan.FromSeconds(seconds), ScheduleRunnerHost.ShutdownCts.Token).ConfigureAwait(false);
                        return (true, "已等待 " + seconds + " 秒");
                    }
                    default: return (false, "未知的执行器类型");
                }
            }
            catch (OperationCanceledException) { return (false, "应用退出，动作已取消"); }
            catch (Exception ex) { return (false, ex.Message); }
        }

        private static async Task<ActionOutcome> ConfirmDragonStartAsync(string exe, string name, int sessionId,
            string ownerSid, int pid, ProgramLaunchMode mode, DateTime requested, BgiDataCenter.TaskLogBaseline baseline,
            Func<bool> current, CancellationToken ct)
        {
            // A window receipt only proves launch. Keep an uncertain dispatch pending so
            // another scan cannot automatically interrupt a task whose log is late.
            ActionOutcome Unknown(string reason)
            {
                ApplicationLog.Write("BGI", $"operation=dragon-start pid={pid} result=unconfirmed reason={reason}", sessionId.ToString());
                return new(false, "未确认本次一条龙是否开始，请先核对 BetterGI 任务状态。", true);
            }
            try
            {
                if (!current()) return Unknown("target-changed");
                // The hidden BAT reports an exit code instead of a child PID.
                if (pid <= 0 && mode == ProgramLaunchMode.HiddenBat)
                {
                    var candidates = BgiLogWatcher.DiscoverAll().Where(p => p.SessionId == sessionId &&
                        string.Equals(p.ExePath, exe, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (candidates.Count == 1) pid = candidates[0].Pid;
                }
                if (pid <= 0) return Unknown("missing-pid");
                using var process = BgiProcessProbe.TryOpenLive(pid);
                if (process == null) return Unknown("process-exited");
                long started = BgiProcessProbe.ReadStartedTicks(process);
                var owner = BrokerSecurity.InspectProcess(pid);
                if (started < requested.Ticks || started > DateTime.UtcNow.Ticks ||
                    owner.SessionId != sessionId || owner.Sid != ownerSid ||
                    !string.Equals(BgiProcessProbe.ReadImage(process), exe, StringComparison.OrdinalIgnoreCase))
                    return Unknown("identity");

                var read = BgiDataCenter.WatchDragonStart(new(exe, name, true, pid, new DateTime(started, DateTimeKind.Utc),
                    baseline.Day, baseline.Offset, baseline.Identity, baseline.Fingerprint), sessionId);
                var wait = Stopwatch.StartNew();
                while (!ct.IsCancellationRequested)
                {
                    var state = read();
                    if (state == BgiDragonStart.Waiting && wait.Elapsed < TimeSpan.FromSeconds(90) &&
                        !BgiProcessProbe.Exited(process))
                    {
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                        if (!current()) return Unknown("target-changed");
                        continue;
                    }
                    if (!current() || !BgiProcessProbe.MatchesLiveSession(process, pid, sessionId, started))
                        return Unknown("target-changed");
                    if (state is BgiDragonStart.Waiting or BgiDragonStart.Unavailable)
                        return Unknown(state == BgiDragonStart.Waiting ? "timeout" : "unavailable");
                    ApplicationLog.Write("BGI", $"operation=dragon-start pid={pid} result={state}", sessionId.ToString());
                    return state switch
                    {
                        BgiDragonStart.Started => (true, "已确认本次一条龙开始执行。"),
                        BgiDragonStart.GameMinimized => (false, "游戏窗口已最小化，一条龙未启动。请还原游戏窗口后重新运行。"),
                        BgiDragonStart.Failed => (false, "BetterGI 报告一条龙启动失败，请检查前置动作和配置。"),
                        BgiDragonStart.Cancelled => (false, "一条龙在启动阶段已取消。"),
                        _ => Unknown("unexpected-state"),
                    };
                }
            }
            catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex) ||
                ex is UnauthorizedAccessException or IOException or OperationCanceledException or ArgumentException)
            {
                return Unknown(ex.GetType().Name);
            }
            return Unknown("cancelled");
        }

        /// <summary>
        /// 等待注入通道就绪的最长时间（毫秒）。
        ///
        /// ★ 用户要求："执行要加个判断，需要等待通道建立，标黄灯，保持提示，
        ///   等到通道真正建立。"
        ///   RDP 刚连上时注入代理还在投送中（投送 + 连管道通常 1~5 秒，
        ///   Broker 模式还要等服务起进程），这段时间通道 `IsConnected=false`。
        ///   原来直接 return(false) → 动作判失败 → 灯变红 → 用户以为坏了。
        ///   现在改成"等待"：在窗口内轮询，通道一就绪立刻继续执行。
        /// </summary>
        internal const int ChannelWaitMs = 20000;

        /// <summary>
        /// 在 ChannelWaitMs 内等目标会话的注入通道就绪。
        /// 返回 null = 就绪；非 null = 等待超时的原因。
        /// </summary>
        private static async Task<string?> WaitForChannelAsync(int sid, string actionTitle, AutomationFlow? flow = null)
        {
            var relay = RelayClient.FindBySession(sid);
            if (relay != null && relay.IsConnected) return null;

            if (flow != null) flow.WaitingChannel = "等待注入通道建立（会话 " + sid + "）…";
            FlowRunner.ReportChannelWait?.Invoke(actionTitle, "等待注入通道建立…");
            LogBus.Info("等待注入通道", "会话 " + sid + " · 动作「" + actionTitle + "」排队等待通道就绪");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ChannelWaitMs)
            {
                if (ScheduleRunnerHost.IsShuttingDown) return "应用正在退出，已取消等待通道";
                await Task.Delay(250).ConfigureAwait(false);
                relay = RelayClient.FindBySession(sid);
                if (relay != null && relay.IsConnected)
                {
                    if (flow != null) flow.WaitingChannel = "";
                    FlowRunner.ReportChannelWait?.Invoke(actionTitle, "");
                    LogBus.Info("通道已就绪", "会话 " + sid + " · 等待 " + sw.ElapsedMilliseconds + "ms 后继续执行「" + actionTitle + "」");
                    return null;
                }
            }

            if (flow != null) flow.WaitingChannel = "";
            FlowRunner.ReportChannelWait?.Invoke(actionTitle, "");
            return "等待注入通道超时（" + (ChannelWaitMs / 1000) + " 秒）：该会话仍未建立通道，请检查投送状态后重试";
        }

        private static async Task<(bool ok, string msg)> RunInputAsync(FlowNode a, int sid, AutomationFlow? flow = null)
        {
            try
            {
                if (sid <= 0) return (false, "目标账号没有会话");

                // ★ 先等通道就绪（黄灯 + 提示），而不是立刻判失败。
                string? waitError = await WaitForChannelAsync(sid, a.Title, flow).ConfigureAwait(false);
                if (waitError != null) return (false, waitError);

                var relay = RelayClient.FindBySession(sid);
                if (relay == null || !relay.IsConnected) return (false, "该会话没有已连接的注入通道（请先投送）");
                switch (a.Type)
                {
                    case FlowNodeType.ActMouseMove:
                    {
                        var (mx, my) = ResolvePoint(a, relay);
                        var r = await relay.MoveAsync(mx, my).ConfigureAwait(false);
                        return (r?.Ok == true, r?.Ok == true ? "鼠标已移动到 " + mx + "," + my : r?.Message ?? "鼠标移动失败");
                    }
                    case FlowNodeType.ActMouseClick:
                    {
                        var (cx, cy) = ResolvePoint(a, relay);
                        int x = cx, y = cy, count = Math.Clamp(a.GetInt("count", 1), 1, 5);
                        var moved = await relay.MoveAsync(x, y).ConfigureAwait(false);
                        if (moved?.Ok != true) return (false, moved?.Message ?? "点击前移动鼠标失败");
                        await Task.Delay(60, ScheduleRunnerHost.ShutdownCts.Token).ConfigureAwait(false);
                        var r = await relay.ClickAsync(x, y, a.Get("button", "left"), count).ConfigureAwait(false);
                        return (r?.Ok == true, r?.Ok == true ? "点击完成" : r?.Message ?? "点击失败");
                    }
                    case FlowNodeType.ActMouseWheel:
                    {
                        var r = await relay.WheelAsync(a.GetInt("delta", 120)).ConfigureAwait(false);
                        return (r?.Ok == true, r?.Ok == true ? "滚轮完成" : r?.Message ?? "滚轮失败");
                    }
                    case FlowNodeType.ActKeyPress:
                    {
                        if (a.Get("keys").Trim().Length == 0) return (false, "没填按键");
                        var r = await relay.KeyAsync(a.Get("keys"), Math.Clamp(a.GetInt("times", 1), 1, 10)).ConfigureAwait(false);
                        return (r?.Ok == true, r?.Ok == true ? "按键完成" : r?.Message ?? "按键失败");
                    }
                }
                return (false, "未知输入类型");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        private static async Task<(bool ok, string msg)> RunLocalInputAsync(FlowNode node, int sessionId,
            Func<bool> ownsSession, CancellationToken ct)
        {
            const string unavailable = "主会话已切换、锁定或暂时无法接收键鼠输入。";
            bool CanSend() => !ct.IsCancellationRequested && ownsSession() && AgentSecurity.InputDesktopReady(sessionId);
            if (!CanSend()) return (false, unavailable);

            var request = new RelayAgent.Request();
            int repetitions = 1, interval = 0;
            if (node.Type is FlowNodeType.ActMouseMove or FlowNodeType.ActMouseClick)
            {
                var cursor = RelayAgent.Execute(new RelayAgent.Request { Cmd = "cursor" });
                var (x, y) = ResolvePoint(node, cursor.ScreenWidth, cursor.ScreenHeight);
                if (!CanSend()) return (false, unavailable);
                var move = RelayAgent.Execute(new RelayAgent.Request { Cmd = "move", X = x, Y = y });
                if (!move.Ok || node.Type == FlowNodeType.ActMouseMove) return (move.Ok, move.Message);
                await Task.Delay(60, ct).ConfigureAwait(false);
                request.Cmd = "click";
                request.Button = node.Get("button", "left");
                repetitions = Math.Clamp(node.GetInt("count", 1), 1, 5);
                interval = 90;
            }
            else if (node.Type == FlowNodeType.ActMouseWheel)
            {
                request.Cmd = "wheel";
                request.Delta = node.GetInt("delta", 120);
            }
            else
            {
                request.Cmd = "key";
                request.Button = node.Get("keys");
                repetitions = Math.Clamp(node.GetInt("times", 1), 1, 10);
                interval = 80;
            }

            RelayAgent.Response? result = null;
            for (int index = 0; index < repetitions; index++)
            {
                if (!CanSend()) return (false, unavailable);
                result = RelayAgent.Execute(request);
                if (!result.Ok) return (false, result.Message);
                if (index + 1 < repetitions) await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            return (true, result?.Message ?? "键鼠动作已完成。");
        }

        /// <summary>
        /// 解析动作的目标像素坐标。
        ///
        /// ★★ 2.17.37：优先用"图片点选"的归一化比例 × 目标会话实际分辨率 ★★
        ///
        ///   用户在参照截图上点的位置会存成 0~1 的比例（pickX/pickY），
        ///   这里乘以**目标会话当前的真实分辨率**（代理上报的 ScreenWidth/ScreenHeight），
        ///   于是换机器、换分辨率、换截图都还能点对地方 —— 这正是用户要的"自动计算"。
        ///
        ///   没配截图时退回旧的手填 x/y，保持兼容。
        /// </summary>
        private static (int x, int y) ResolvePoint(FlowNode a, RelayClient? relay)
            => ResolvePoint(a, relay?.ScreenWidth ?? 0, relay?.ScreenHeight ?? 0);

        private static (int x, int y) ResolvePoint(FlowNode a, int rw, int rh)
        {
            double nx = a.GetDouble("pickX", -1), ny = a.GetDouble("pickY", -1);
            if (nx >= 0 && nx <= 1 && ny >= 0 && ny <= 1)
            {
                if (rw <= 0 || rh <= 0) { rw = 1920; rh = 1080; }   // 拿不到分辨率时的兜底
                int px = (int)Math.Round(nx * rw);
                int py = (int)Math.Round(ny * rh);
                // 夹到有效范围，避免点出屏幕
                px = Math.Clamp(px, 0, rw - 1);
                py = Math.Clamp(py, 0, rh - 1);
                return (px, py);
            }
            return (a.GetInt("x", 960), a.GetInt("y", 540));
        }

        private static string TargetAccountId(FlowNode node, string flowAccountId, AppConfig cfg)
        {
            string user = node.Get("user").Trim();
            if (user.Length == 0) return flowAccountId;
            string bare = SessionService.BareName(user);
            // 严格目标解析：配错账号宁可不动作，也不能悄悄操作流程账号。
            return FindExactAccount(cfg, bare);
        }

        private static string FindExactAccount(AppConfig cfg, string user)
        {
            foreach (var account in cfg.Accounts)
                if (string.Equals(account.UserName, user, StringComparison.OrdinalIgnoreCase)) return account.Id;
            return "";
        }

        private static int TargetSessionId(FlowNode node, string flowAccountId, int flowSid, AppConfig cfg)
        {
            string id = TargetAccountId(node, flowAccountId, cfg);
            if (id == flowAccountId) return flowSid;
            var state = AccountStateCenter.Get(id);
            if (state != null) return state.SessionId;
            return 0;
        }

        private static string UserOf(string id, AppConfig cfg) => cfg.Accounts.FirstOrDefault(a => a.Id == id)?.UserName ?? "";

        private static bool IsConfiguredPrimaryTarget(string id, AppConfig cfg)
            => !AccountScope.OnlyAutomationAccounts(cfg) &&
                cfg.Accounts.Any(account => account?.Id == id && AccountScope.IsPrimaryUser(account, cfg));

        private static int PrimaryTargetSessionId(string id, AppConfig cfg)
            => QuickActionPlan.ConfiguredPrimaryAccount(cfg) is { } account && account.Id == id &&
                QuickActionPlan.ResolveCurrentPrimarySession() is { } primary &&
                QuickActionPlan.CanUseCurrentPrimarySession(account, primary) ? primary.Id : 0;

        private static string? LocalLaunchOwner(string id, int sessionId, AppConfig cfg)
        {
            var account = cfg.Accounts.FirstOrDefault(account => account?.Id == id);
            if (account == null || !RdpSessionOperation.UsesLocalSession(account.RdpHost, AccountScope.IsLanAgentPaired(account)))
                return null;
            if (!AccountScope.OnlyAutomationAccounts(cfg) && AccountScope.IsPrimaryUser(account, cfg))
                return ReferenceEquals(account, QuickActionPlan.ConfiguredPrimaryAccount(cfg)) &&
                    QuickActionPlan.ResolveCurrentPrimarySession() is { } primary && primary.Id == sessionId &&
                    QuickActionPlan.CanUseCurrentPrimarySession(account, primary) ? primary.OwnerSid : null;
            string? ownerSid = RdpSessionOperation.ResolveOwner(account.UserName);
            return ownerSid != null && QuickActionPlan.MatchesSessionOwner(sessionId, ownerSid) ? ownerSid : null;
        }

        internal static Func<bool>? BindLocalSession(string id, int sessionId, AppConfig cfg, Func<bool> allowed, out string ownerSid)
        {
            ownerSid = "";
            bool requirePrimary = IsConfiguredPrimaryTarget(id, cfg);
            if (App.IsCoopClient && sessionId != SessionService.CurrentSessionId ||
                id.Length == 0 || cfg.Accounts.Count(account => account?.Id == id) != 1 || !allowed() ||
                LocalLaunchOwner(id, sessionId, cfg) is not { } sid ||
                WtsSessionQuery.ReadIdentity(sessionId) is not { LogonTime: > 0 } identity)
                return null;
            ownerSid = sid;
            return () => allowed() && cfg.Accounts.Count(account => account?.Id == id) == 1 &&
                (!requirePrimary || IsConfiguredPrimaryTarget(id, cfg)) &&
                LocalLaunchOwner(id, sessionId, cfg) == sid && WtsSessionQuery.ReadIdentity(sessionId)?.LogonTime == identity.LogonTime;
        }

        internal static int RecordingMaxSeconds(AppConfig cfg) => Math.Clamp(cfg.Settings.RecordKeepSeconds, 5, 600) / 2;

        internal static (int Before, int After) RecordingWindow(FlowNode node, AppConfig cfg)
        {
            var (before, after) = FlowNodeCatalog.ReplayWindow(node);
            if (FlowNodeCatalog.LegacyReplay(node))
            {
                int half = Math.Clamp(before, 1, RecordingMaxSeconds(cfg));
                return (half, half);
            }
            return (before == 0 ? Math.Clamp(cfg.Settings.RecordKeepSeconds, 5, 600) : before, after);
        }

        internal static string RecordingSetupError(FlowNode node, string flowAccount, AppConfig cfg, out Account? target)
        {
            target = FlowActionBinding.ResolveTarget(node, flowAccount, cfg, out string error);
            if (target == null) return error;
            if (!AccountScope.UsesLocalDelivery(target) || AccountScope.IsPrimaryUser(target, cfg))
                return "录像仅支持本机的 RDP 子会话，请选择其他账号。";
            return cfg.Settings.RecordAccountIds?.Contains(target.Id) == true ? "" : FlowNodeCatalog.RecordingSetup;
        }

        internal static string RecordingReceipt(RelayClient.RelayResponse? reply)
        {
            if (reply == null) return "未收到保存录像回执。";
            string message = string.IsNullOrWhiteSpace(reply.Message)
                ? (reply.Ok ? "已保存录像" : "保存录像失败") : reply.Message;
            // 封装失败时代理也会返回保留原始流的目录，不能把它当作 MP4 成功回执。
            return string.IsNullOrWhiteSpace(reply.Info) ? message : message + " · 保存目录 " + reply.Info;
        }

        /// <summary>录制回放目录用的标签：用户名-昵称。</summary>
        internal static string UserTagOf(string id, AppConfig cfg)
        {
            var acc = cfg.Accounts.FirstOrDefault(a => a.Id == id);
            if (acc == null) return "";
            string user = acc.UserName ?? "";
            string nick = acc.DisplayName ?? "";
            if (string.IsNullOrWhiteSpace(nick)) return user;
            return user + "-" + nick;
        }
        private static string BgiExeOf(string id, AppConfig cfg) => BgiPathResolver.GetPath(UserOf(id, cfg));

        private static (string file, DateTime lastWrite)? FindBgi(string id, AppConfig cfg)
        {
            var state = AccountStateCenter.Get(id);
            if (state != null && state.BgiRunning && state.BgiLogFile.Length > 0) return (state.BgiLogFile, state.BgiLogWrite);
            int sid = state?.SessionId ?? 0;
            if (sid <= 0) return null;
            return BgiLogWatcher.Discover().TryGetValue(sid, out var found) ? (found.LogFile, found.LastWrite) : null;
        }

        private static bool ProcessExistsForUser(string name, string user)
        {
            // 兼容旧动作执行器；触点路径全部使用 ProcessOwnerSnapshot，不再逐进程查所有者。
            foreach (var p in Process.GetProcessesByName(name))
                using (p) { if (ProcessOwnerSnapshot.Items.Any(x => x.Pid == p.Id && string.Equals(SessionService.BareName(x.UserName), SessionService.BareName(user), StringComparison.OrdinalIgnoreCase))) return true; }
            return false;
        }

        private static bool ProcessOwnerMatches(int pid, string user)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("tasklist.exe", "/FI \"PID eq " + pid + "\" /V /FO CSV /NH")
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, StandardOutputEncoding = SystemLauncher.ConsoleEncoding() });
                string text = p?.StandardOutput.ReadToEnd() ?? ""; p?.WaitForExit(4000);
                return text.Contains(SessionService.BareName(user), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool ProcessOfSession(string name, int sid) => ProcessOwnerSnapshot.Exists(name, "", sid);

        internal static DateTime? GetLastRunAt(string flowId, string nodeId) => null;
        internal static void MarkLastRunAt(string flowId, string nodeId) { }
        internal static void ClearSeenStates(string flowId)
        {
            // 间隔触点游标已持久化在 flow.ContactPulseAt；无全局旧边沿字典需要清理。
        }
    }
}
