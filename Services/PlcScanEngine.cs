using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services
{
    /// <summary>
    /// 每轮读取实时输入；已导通的触点在所在流程路径收尾前保持。
    /// 到达 END 只锁存与它相连的流程。普通结尾释放本轮状态，可再次触发。
    /// </summary>
    internal sealed class PlcExecutionGraph
    {
        private readonly Dictionary<string, FlowNode> _nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<string>> _sources = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<string>> _targets = new(StringComparer.Ordinal);

        public PlcExecutionGraph(AutomationFlow flow, AutomationFlow? fullFlow = null)
        {
            Ordered = PlcLogic.Topological(flow);
            HasDelay = Ordered.Any(n => n.Type == FlowNodeType.ActDelay);
            // Daily END latches belong to the complete saved flow, including isolated plans.
            Paths = PlcLogic.ConnectedPaths(fullFlow ?? flow);
            Contacts = Ordered.Where(node => node.IsContact).ToArray();
            Ends = flow.Nodes.Where(node => node.Kind == FlowNodeKind.Terminate).ToArray();
            foreach (var node in flow.Nodes)
            {
                _nodes.Add(node.Id, node);
                _sources.Add(node.Id, flow.SourcesOf(node.Id));
                _targets.Add(node.Id, flow.TargetsOf(node.Id));
            }
        }

        public IReadOnlyList<FlowNode> Ordered { get; }
        public bool HasDelay { get; }
        public IReadOnlyList<FlowNode> Contacts { get; }
        public IReadOnlyList<FlowNode> Ends { get; }
        public IReadOnlyDictionary<string, HashSet<string>> Paths { get; }
        public FlowNode? Find(string id) => _nodes.GetValueOrDefault(id);
        public IReadOnlyList<string> Sources(string id) => _sources.GetValueOrDefault(id) ?? Array.Empty<string>();
        public IReadOnlyList<string> Targets(string id) => _targets.GetValueOrDefault(id) ?? Array.Empty<string>();
    }

    public static class PlcScanEngine
    {
        public delegate Task<PlcSignal> ContactReader(FlowNode node);
        public delegate Task<FlowActionResult> OutputWriter(FlowNode node);
        internal delegate Task<FlowActionResult> CausalOutputWriter(FlowNode node, FlowTriggerCause cause);

        public static Task<FlowRunner.RunResult> ScanAsync(AutomationFlow flow, ContactReader read, OutputWriter write,
            bool manual = false, DateTime? now = null, Func<FlowActionResult, Task>? checkpoint = null,
            bool allowDisabledManual = false)
            => ScanWithCausesAsync(flow, read, (n, _) => write(n), false, manual, now, checkpoint, allowDisabledManual);

        internal static async Task<FlowRunner.RunResult> ScanWithCausesAsync(AutomationFlow flow, ContactReader read,
            CausalOutputWriter write, bool trackCauses, bool manual = false, DateTime? now = null,
            Func<FlowActionResult, Task>? checkpoint = null, bool allowDisabledManual = false,
            Func<DateTime, IReadOnlyList<FlowTimedLogSnapshot>>? snapshotAtTrigger = null, PlcExecutionGraph? graph = null,
            Func<DateTime>? delayClock = null, Func<HashSet<string>, bool, Task>? pathFinished = null)
        {
            var r = new FlowRunner.RunResult();
            var time = now ?? DateTime.Now;
            if (graph == null)
            {
                flow.EnsurePlcModel();
                graph = new PlcExecutionGraph(flow);
            }
            var paths = graph.Paths;
            HashSet<string>? reopenedPath = null;
            if (flow.ToggleTodayRequested.HasValue || flow.RunResetRequested)
            {
                bool wantRun = flow.ToggleTodayRequested ?? true;
                // Capture active rounds before clearing them. A reset can start a new round in this same scan.
                HashSet<string>[]? resetPaths = null;
                if (flow.EndNode is { } end)
                {
                    var path = paths[end.Id];
                    if (pathFinished != null && HasActiveRound(flow, path)) resetPaths = [path];
                    PlcLogic.SetEndToday(flow, end, time, wantRun);
                    FlowRunLifecycle.ClearPath(flow, path);
                    if (wantRun) reopenedPath = path;
                }
                else if (flow.RunResetRequested)
                {
                    if (pathFinished != null)
                        resetPaths = paths.Values.Distinct().Where(path => HasActiveRound(flow, path)).ToArray();
                    FlowRunLifecycle.StartRun(flow, time);
                }
                flow.ToggleTodayRequested = null;
                flow.RunResetRequested = false;
                if (checkpoint != null)
                    await checkpoint(new FlowActionResult { Ok = true, Message = wantRun ? "已设置为今日运行" : "已设置为今日不运行" }).ConfigureAwait(false);
                if (pathFinished != null && resetPaths != null)
                    foreach (var path in resetPaths) await pathFinished(path, false).ConfigureAwait(false);
            }

            if (!flow.Enabled && !(manual && allowDisabledManual)) { r.Message = "流程未启用"; return r; }
            if (flow.Paused) { r.Message = "流程已暂停"; return r; }
            if (flow.RunDayKey.Length == 0) FlowRunLifecycle.StartRun(flow, time);

            foreach (var end in graph.Ends)
            {
                if (PlcLogic.EndLatchDay(flow, end).Length == 0 || PlcLogic.IsEndComplete(flow, end, time)) continue;
                PlcLogic.ClearEndLatch(flow, end);
                FlowRunLifecycle.ClearPath(flow, paths[end.Id]);
            }
            var blockedPaths = PlcLogic.BlockedPaths(flow, time, paths);
            flow.RunComplete = PlcLogic.AllPathsBlocked(flow, paths, blockedPaths);
            bool Blocked(string id) => blockedPaths.Contains(paths[id]);

            var liveValues = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var deferred = graph.HasDelay ? PlcLogic.WaitingForDelay(flow, graph.Ordered, graph.Sources, time) : null;
            var signals = await ReadContacts(flow, graph, read, id => Blocked(id) || deferred?.Contains(id) == true,
                r, liveValues).ConfigureAwait(false);
            var continuingManual = manual ? graph.Contacts
                .Where(n => n.Type == FlowNodeType.TrigManual && n.LatchesContact && flow.SatisfiedContacts.Contains(n.Id))
                .Select(n => paths[n.Id]).ToHashSet() : null;
            string? waitingMessage = null;
            var states = new Dictionary<string, PlcNodeState>(StringComparer.OrdinalIgnoreCase);
            var scanEvidence = trackCauses ? new Dictionary<string, FlowTriggerEvidence>(StringComparer.OrdinalIgnoreCase) : null;
            var reachable = trackCauses ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
            var choices = trackCauses ? flow.Nodes.Where(node => node.BranchMode == FlowBranchMode.Choice && graph.Targets(node.Id).Count > 1)
                .ToDictionary(node => node.Id, node => flow.TriggerChoices.TryGetValue(node.Id, out var selected) &&
                    graph.Targets(node.Id).Contains(selected, StringComparer.OrdinalIgnoreCase) ? selected : null,
                    StringComparer.OrdinalIgnoreCase) : null;
            var timedSnapshots = snapshotAtTrigger != null ? new Dictionary<long, IReadOnlyList<FlowTimedLogSnapshot>>() : null;
            var pathsWaitingForReset = flow.ActionResults
                .Where(kv => !kv.Value.Ok && paths.ContainsKey(kv.Key))
                .Select(kv => paths[kv.Key]).ToHashSet();
            var failedPaths = new HashSet<HashSet<string>>();
            string? unconfirmedMessage = null;
            string? confirmedFailureMessage = null;
            bool endCompleted = false;
            foreach (var n in graph.Ordered)
            {
                if (Blocked(n.Id))
                {
                    states[n.Id] = new PlcNodeState { Available = !n.IsGroupStatusContact };
                    continue;
                }
                var ancestors = graph.Sources(n.Id);
                var sources = ancestors.Where(states.ContainsKey).Select(id => states[id]).ToList();
                bool OnPath(string source) => reachable!.Contains(source) && FollowsChoice(choices!, source, n.Id);
                bool onPath = trackCauses && (ancestors.Count == 0 || ancestors.Any(OnPath));
                if (n.IsContact)
                {
                    if (!signals.TryGetValue(n.Id, out var signal))
                    {
                        states[n.Id] = new PlcNodeState { Available = false, Deferred = true };
                        continue;
                    }
                    var state = PlcLogic.Evaluate(n, sources, signal.Value);
                    state.Available = signal.Available;
                    state.ObservedGroupState = signal.ObservedGroupState;
                    // 灯只看实时值；锁存只影响本轮是否导通。
                    state.Value = liveValues.TryGetValue(n.Id, out bool liveNow) ? liveNow : signal.Value;
                    // An explicit retry starts a fresh manual round even if the previous
                    // failure is still present. A failed retry clears this latch below.
                    bool manualTrigger = manual && n.Type == FlowNodeType.TrigManual && n.LatchesContact;
                    if (state.Value && state.Output && (manualTrigger || !pathsWaitingForReset.Contains(paths[n.Id])))
                    {
                        bool latchable = n.LatchesContact;
                        bool newOccurrence = !latchable || flow.SatisfiedContacts.Add(n.Id);
                        LogLatchEvent? match = null;
                        if (newOccurrence && n.Type == FlowNodeType.TrigLogMatch)
                        {
                            if (latchable) match = LogLatch.Consume(flow, n.Id);
                            else if (trackCauses) match = LogLatch.Peek(flow, n.Id);
                        }
                        if (trackCauses && onPath && newOccurrence)
                        {
                            var moment = new FlowTriggerTime(signal.TriggerAt ?? time);
                            if (timedSnapshots != null && n.Type != FlowNodeType.TrigLogMatch &&
                                (IsTimedTrigger(n) || !ancestors.Any(source => OnPath(source) && states.TryGetValue(source, out var upstream) && upstream.Output)))
                            {
                                long second = moment.At.Ticks / TimeSpan.TicksPerSecond;
                                if (!timedSnapshots.TryGetValue(second, out var snapshots))
                                    timedSnapshots[second] = snapshots = snapshotAtTrigger!(moment.At);
                                moment = moment with { Snapshots = snapshots };
                            }
                            var evidence = new FlowTriggerEvidence(moment, n.Negated ? null : match);
                            if (latchable) flow.TriggerEvidence[n.Id] = evidence;
                            else scanEvidence![n.Id] = evidence;
                        }
                        if (newOccurrence && signal.ScheduleDay is { } scheduledDay)
                        {
                            PlcSchedule.MarkTriggered(flow, n, scheduledDay);
                            if (n.GetBool("singleLocalDay", false)) flow.ContactPulseAt[n.Id] = time;
                        }
                    }
                    states[n.Id] = state;
                    if (onPath) reachable!.Add(n.Id);
                    if (state.Output) PlanSuccessors(flow, graph, n, states, onPath ? choices : null);
                    bool awaitingCondition = state.Input && !state.Output && flow.SatisfiedContacts.Overlaps(paths[n.Id]);
                    r.Steps.Add(n.Title + "：" + (!signal.Available ? "数据不可用" : signal.Value ? "满足" : "不满足")
                        + "，" + (state.Output ? "继续" : awaitingCondition ? "等待条件满足" : "停止"));
                    continue;
                }

                bool input = sources.Count > 0 && sources.Any(s => s.Output);
                bool selected = SelectPath(flow, graph, n, input, paths[n.Id]);
                if (n.Kind == FlowNodeKind.Terminate)
                {
                    flow.PlcPower[n.Id] = input && selected;
                    states[n.Id] = new PlcNodeState { Value = input, Input = input, Output = input && selected };
                    var endPath = paths[n.Id];
                    if (input && selected && endPath != reopenedPath && FlowRunLifecycle.EndInputsComplete(flow, n))
                    {
                        if (checkpoint != null)
                            await checkpoint(new FlowActionResult { Ok = true, Message = "准备收尾" }).ConfigureAwait(false);
                        // All upstream nodes have been visited. Stop new dispatches in only this tree now.
                        bool hasPending = flow.RunningActions.Any(entry => endPath.Contains(entry.Key) && entry.Value.IsUnconfirmed);
                        PlcLogic.SetEndToday(flow, n, time, enabled: false);
                        blockedPaths.Add(endPath);
                        FlowRunLifecycle.ClearPath(flow, endPath);
                        flow.RunComplete = PlcLogic.AllPathsBlocked(flow, paths, blockedPaths);
                        r.Triggered = true;
                        if (hasPending)
                        {
                            const string pausedWithPending = "已到达「当天完成」，本业务日不再投送；仍有动作结果待确认";
                            unconfirmedMessage ??= "结果待确认：仍有动作需要核对";
                            r.Steps.Add(pausedWithPending);
                        }
                        else
                        {
                            flow.LastRunAt = time;
                            flow.RunCount++;
                            endCompleted = true;
                        }
                        // Record the daily stop (and pending reconciliation, if any) before dispatching another tree.
                        if (checkpoint != null)
                            await checkpoint(new FlowActionResult { Ok = !hasPending, OutcomeUnknown = hasPending,
                                Message = hasPending ? "已暂停至日界，动作结果待确认" : "已到达「当天完成」" }).ConfigureAwait(false);
                        if (pathFinished != null && !hasPending && !failedPaths.Contains(endPath))
                            await pathFinished(endPath, false).ConfigureAwait(false);
                    }
                    continue;
                }

                if (n.Type == FlowNodeType.ActDelay)
                {
                    bool output = false;
                    if (!input || !selected)
                    {
                        flow.DelayUntil.Remove(n.Id);
                        flow.ActionResults.Remove(n.Id);
                        flow.RunningActions.Remove(n.Id);
                    }
                    else
                    {
                        int seconds = Math.Clamp(n.GetInt("seconds", 10), 0, 3600);
                        // A preceding login can itself take seconds. Start only when it has returned.
                        var current = delayClock?.Invoke() ?? now ?? DateTime.Now;
                        if (!flow.DelayUntil.TryGetValue(n.Id, out var until))
                            flow.DelayUntil[n.Id] = until = current.AddSeconds(seconds);
                        output = seconds == 0 || time >= until;
                        if (output)
                        {
                            if (!flow.ActionResults.ContainsKey(n.Id))
                                flow.RunningActions[n.Id] = flow.ActionResults[n.Id] =
                                    new FlowActionResult { Ok = true, At = current, Message = "等待完成" };
                            r.Steps.Add(n.Title + "：已等待 " + seconds + " 秒");
                        }
                        else
                        {
                            string message = $"正在等待 {seconds} 秒，预计 {until:HH:mm:ss} 继续";
                            waitingMessage ??= message;
                            r.Steps.Add(n.Title + "：" + message);
                        }
                    }
                    flow.PlcPower[n.Id] = input && selected;
                    states[n.Id] = new PlcNodeState { Value = input, Input = input, Output = output };
                    if (onPath && selected) reachable!.Add(n.Id);
                    if (output) PlanSuccessors(flow, graph, n, states, onPath ? choices : null);
                    continue;
                }

                if ((!input || !selected) && flow.ActionResults.TryGetValue(n.Id, out var old) && !old.Ok)
                    flow.ActionResults.Remove(n.Id);
                bool unknownResult = flow.RunningActions.TryGetValue(n.Id, out var pending) && pending.IsUnconfirmed;
                if (input && selected && unknownResult)
                {
                    string message = "「" + n.Title + "」的提交回执待确认。请先在设备端核对，再用「核对回执」标记结果。";
                    unconfirmedMessage ??= message;
                    r.Steps.Add(message);
                    flow.PlcPower[n.Id] = input;
                    states[n.Id] = new PlcNodeState { Value = input, Input = input, Output = false };
                    continue;
                }
                // A held contact continues the same round without replaying an executor.
                bool hasResult = flow.ActionResults.TryGetValue(n.Id, out var priorResult);
                bool retry = manual && priorResult is { ReceiptVerifiedExecuted: false } &&
                    (!priorResult.Ok || continuingManual?.Contains(paths[n.Id]) != true);
                if (input && selected && (!hasResult || retry))
                {
                    flow.RunningActions.TryGetValue(n.Id, out var previousAttempt);
                    flow.RunningActions[n.Id] = new FlowActionResult { OutcomeUnknown = true, At = time, Message = "结果待确认" };
                    try
                    {
                        if (checkpoint != null)
                            await checkpoint(new FlowActionResult { Ok = true, Message = "准备执行：" + n.Title }).ConfigureAwait(false);
                    }
                    catch
                    {
                        // The executor has not run. Keep any older unresolved attempt.
                        if (previousAttempt == null) flow.RunningActions.Remove(n.Id);
                        else flow.RunningActions[n.Id] = previousAttempt;
                        throw;
                    }
                    var cause = trackCauses && onPath
                        ? CollectCauses(flow, graph, n, states, reachable!, choices!, scanEvidence!)
                        : new FlowTriggerCause(false, Array.Empty<LogLatchEvent>(), Array.Empty<FlowTriggerTime>());
                    var result = await write(n, cause).ConfigureAwait(false);
                    result.At = time;
                    if (result.IsUnconfirmed)
                    {
                        // Retain process evidence for delayed launch confirmation.
                        flow.RunningActions[n.Id] = new FlowActionResult { OutcomeUnknown = true, At = time,
                            Message = "结果待确认", BgiRun = result.BgiRun };
                        flow.ActionResults.Remove(n.Id);
                        flow.LastRunOk = null;
                        flow.LastRunError = "";
                        flow.LastRunAction = n.Title;
                        flow.LastActionResultAt = time;
                        r.Triggered = true;
                        string message = "「" + n.Title + "」的提交回执待确认。请在设备端核对。";
                        unconfirmedMessage ??= message;
                        r.Steps.Add(message);
                        flow.PlcPower[n.Id] = input;
                        states[n.Id] = new PlcNodeState { Value = input, Input = input, Output = false };
                        if (checkpoint != null) await checkpoint(result).ConfigureAwait(false);
                        continue;
                    }
                    flow.RunningActions.Remove(n.Id);
                    flow.ActionResults[n.Id] = result;

                    r.Triggered = true;
                    r.Steps.Add("执行「" + n.Title + "」：" + result.Message);
                    r.Message = result.Ok ? "已执行：" + n.Title : "执行失败：" + n.Title + " · " + result.Message;
                    if (!result.Ok)
                    {
                        failedPaths.Add(paths[n.Id]);
                        confirmedFailureMessage ??= r.Message;
                    }

                    // ★ 2.17.23：状态灯要显示"执行成功=绿 / 执行失败=红"，
                    //   所以每次动作执行完就把结果记到流程上（不只等整轮收尾）。
                    //   原来只有 complete 分支才写 LastRunAt/RunCount，失败路径什么都不留，
                    //   界面只能看到一个永远不会变的状态。
                    flow.LastRunOk = result.Ok;
                    flow.LastRunError = result.Ok ? "" : (result.Message ?? "");
                    flow.LastRunAction = n.Title;
                    flow.LastActionResultAt = time;

                    // ★ 2.17.31：今日成功/失败次数（按业务日自动重置）。
                    //   必须在同一处累加，保证两个计数之和 = 今天真正执行的动作次数。
                    flow.RecordRunResult(result.Ok, time);

                    if (checkpoint != null) await checkpoint(result).ConfigureAwait(false);
                }
                bool succeeded = flow.ActionResults.TryGetValue(n.Id, out var actionResult) && actionResult.Ok;
                if (succeeded && actionResult != null)
                    flow.RunningActions[n.Id] = actionResult;
                flow.PlcPower[n.Id] = input && selected;
                states[n.Id] = new PlcNodeState { Value = input, Input = input, Output = input && selected && succeeded };
                if (onPath && selected) reachable!.Add(n.Id);
                if (input && selected && succeeded) PlanSuccessors(flow, graph, n, states, onPath ? choices : null);
            }

            var selectedNodes = flow.WaitingActions.Select(graph.Find).OfType<FlowNode>().ToList();
            // A manual reopen keeps the existing one-scan grace period before the same tree can latch again.
            var reopenedEnds = selectedNodes.Where(n => n.Kind == FlowNodeKind.Terminate && paths[n.Id] == reopenedPath
                && states.TryGetValue(n.Id, out var state) && state.Output
                && FlowRunLifecycle.EndInputsComplete(flow, n));
            var completedPaths = selectedNodes
                .Where(n => n.Kind == FlowNodeKind.Action && !graph.Targets(n.Id).Any()
                    && states.TryGetValue(n.Id, out var state) && state.Output)
                .Concat(reopenedEnds).Select(n => paths[n.Id]).ToHashSet();

            // A sibling may complete, but the shared path is not complete while an action is unresolved.
            foreach (var (id, pending) in flow.RunningActions)
                if (pending.IsUnconfirmed && paths.TryGetValue(id, out var pendingPath))
                    completedPaths.Remove(pendingPath);

            // Ordinary leaves race to finish a round. A dispatched task with
            // a completion contact must keep its receipt until the continuation
            // reaches a real output. WaitingActions includes unchosen alternatives.
            if (completedPaths.Count != 0)
            {
                HashSet<string>? finished = null;
                foreach (var gate in graph.Contacts)
                {
                    if (gate.Type != FlowNodeType.CondBgiTaskCompleted || !completedPaths.Contains(paths[gate.Id]) ||
                        !flow.ActionResults.TryGetValue(gate.Get("task"), out var task) || !task.Ok || task.BgiRun == null)
                        continue;
                    if (finished == null)
                    {
                        finished = new HashSet<string>(StringComparer.Ordinal);
                        for (int i = graph.Ordered.Count - 1; i >= 0; --i)
                        {
                            var node = graph.Ordered[i];
                            if (!states.TryGetValue(node.Id, out var state) || !state.Output) continue;
                            var targets = graph.Targets(node.Id);
                            if (targets.Any(finished.Contains) || targets.Count == 0 && !node.IsContact)
                                finished.Add(node.Id);
                        }
                    }
                    if (states.TryGetValue(gate.Id, out var status) && status.Input && !finished.Contains(gate.Id))
                        completedPaths.Remove(paths[gate.Id]);
                }
            }

            if (completedPaths.Count > 0)
            {
                if (checkpoint != null) await checkpoint(new FlowActionResult { Ok = true, Message = "准备收尾" }).ConfigureAwait(false);
                foreach (var path in completedPaths) FlowRunLifecycle.ClearPath(flow, path);
                flow.RunComplete = PlcLogic.AllPathsBlocked(flow, paths, blockedPaths);
                flow.LastRunAt = time;
                flow.RunCount += completedPaths.Count;
            }

            if (endCompleted || completedPaths.Count > 0)
            {
                r.Triggered = true;
                r.Passed = failedPaths.Count == 0;
                r.Message = confirmedFailureMessage != null
                    ? "部分完成：" + (endCompleted ? "有分支已到达「当天完成」，将在日界后再次触发；" : "") + confirmedFailureMessage
                    : endCompleted ? "已到达「当天完成」，对应流程将在日界后再次触发"
                        : "本轮已完成，等待条件重新满足后再次执行";
                r.Steps.Add(r.Message);
                if (checkpoint != null && completedPaths.Count > 0)
                    await checkpoint(new FlowActionResult { Ok = true, Message = r.Message }).ConfigureAwait(false);
                // Failure takes precedence over a successful sibling in the same connected path.
                if (pathFinished != null)
                    foreach (var path in completedPaths)
                        if (!failedPaths.Contains(path)) await pathFinished(path, false).ConfigureAwait(false);
            }
            else if (r.Triggered)
            {
                r.Passed = failedPaths.Count == 0;
                if (confirmedFailureMessage != null) r.Message = confirmedFailureMessage;
            }

            foreach (var path in failedPaths)
            {
                bool logRound = path.Any(id => flow.SatisfiedContacts.Contains(id)
                    && graph.Find(id)?.Type == FlowNodeType.TrigLogMatch);
                if (logRound) FlowRunLifecycle.ClearPath(flow, path);
                else
                {
                    flow.SatisfiedContacts.ExceptWith(path);
                    foreach (string id in path)
                    {
                        flow.TriggerEvidence.Remove(id);
                        flow.TriggerChoices.Remove(id);
                    }
                }
                if (pathFinished != null) await pathFinished(path, true).ConfigureAwait(false);
            }
            if (unconfirmedMessage != null)
            {
                r.OutcomeUnknown = true;
                r.Passed = false;
                r.Message = unconfirmedMessage;
            }
            if (manual && waitingMessage != null && failedPaths.Count == 0 && !r.OutcomeUnknown &&
                flow.DelayUntil.Any(entry => !flow.ActionResults.ContainsKey(entry.Key)))
            {
                r.Message = waitingMessage;
                r.Passed = true;
            }
            if (r.Message.Length == 0)
                r.Message = flow.RunComplete ? "今日已完成"
                    : flow.SatisfiedContacts.Count == 0 && flow.WaitingActions.Count == 0
                        ? "未触发：本次没有执行动作" : "等待本轮条件或动作完成";

            flow.RuntimeStates = states;
            flow.Disarm();
            return r;
        }

        private static bool HasActiveRound(AutomationFlow flow, HashSet<string> path)
        {
            bool active = false;
            foreach (string id in path)
            {
                if (flow.RunningActions.TryGetValue(id, out var pending) && pending.IsUnconfirmed) return false;
                if (flow.ActionResults.TryGetValue(id, out var result) && !result.Ok) return false;
                active |= result != null || flow.SatisfiedContacts.Contains(id) || flow.DelayUntil.ContainsKey(id);
            }
            return active;
        }

        private static async Task<Dictionary<string, PlcSignal>> ReadContacts(AutomationFlow flow, PlcExecutionGraph graph,
            ContactReader read, Func<string, bool> blocked, FlowRunner.RunResult r,
            Dictionary<string, bool>? liveValues = null)
        {
            var signals = new Dictionary<string, PlcSignal>(StringComparer.OrdinalIgnoreCase);
            var states = new Dictionary<string, PlcNodeState>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in graph.Contacts)
            {
                if (blocked(n.Id)) continue;
                PlcSignal signal;
                try { signal = await read(n).ConfigureAwait(false); }
                catch (Exception ex) { signal = new PlcSignal(false, false); r.Steps.Add(n.Title + "：读取失败 · " + ex.Message); }
                bool live = signal.Available && (n.Negated ? !signal.Value : signal.Value);

                var sources = graph.Sources(n.Id).Where(states.ContainsKey).Select(id => states[id]).ToList();
                bool latchable = n.LatchesContact && (!n.IsGroupStatusContact || signal.Available);
                bool effective = live || (latchable && flow.SatisfiedContacts.Contains(n.Id));
                var state = PlcLogic.Evaluate(n, sources, effective);
                signal = new PlcSignal(effective, signal.Available)
                {
                    ScheduleDay = signal.ScheduleDay, TriggerAt = signal.TriggerAt, ObservedGroupState = signal.ObservedGroupState,
                };
                signals[n.Id] = signal;
                state.Value = live;
                state.Available = signal.Available;
                state.ObservedGroupState = signal.ObservedGroupState;
                states[n.Id] = state;
                if (liveValues != null) liveValues[n.Id] = live;
                if (live) r.ContactLit[n.Id] = true;
            }
            flow.RuntimeStates = states;
            return signals;
        }

        private static void PlanSuccessors(AutomationFlow flow, PlcExecutionGraph graph, FlowNode source,
            Dictionary<string, PlcNodeState> states, Dictionary<string, string?>? choices)
        {
            var targets = graph.Targets(source.Id).Select(graph.Find).Where(n => n != null).ToList();
            if (targets.Count == 0) return;
            bool choice = source.BranchMode == FlowBranchMode.Choice && targets.Count > 1;
            if (choice)
            {
                var target = targets.FirstOrDefault(n => states.TryGetValue(n!.Id, out var s) && s.Output);
                if (choices != null && choices[source.Id] == null)
                {
                    // Main scan has not reached the successors yet. Use the same ordered live contact
                    // values already sampled for this pass, without altering the existing action selection.
                    var first = target ?? targets.FirstOrDefault(candidate => !candidate!.IsContact ||
                        flow.RuntimeStates.TryGetValue(candidate.Id, out var value) && value.Output);
                    if (first != null) choices[source.Id] = flow.TriggerChoices[source.Id] = first.Id;
                }
                if (target != null) SelectSubtree(flow, graph, target.Id);
                return;
            }
            foreach (var target in targets) SelectSubtree(flow, graph, target!.Id);
        }

        private static bool FollowsChoice(IReadOnlyDictionary<string, string?> choices, string source, string target)
            => !choices.TryGetValue(source, out var selected) || string.Equals(selected, target, StringComparison.OrdinalIgnoreCase);

        private static bool IsTimedTrigger(FlowNode node)
            => node.Type is FlowNodeType.TrigSchedule or FlowNodeType.TrigInterval or FlowNodeType.TrigManual;

        private static FlowTriggerCause CollectCauses(AutomationFlow flow, PlcExecutionGraph graph, FlowNode action,
            IReadOnlyDictionary<string, PlcNodeState> states, IReadOnlySet<string> reachable,
            IReadOnlyDictionary<string, string?> choices, IReadOnlyDictionary<string, FlowTriggerEvidence> scanEvidence)
        {
            bool logTrigger = false;
            var logs = new List<LogLatchEvent>();
            var timed = new List<FlowTriggerTime>();
            var manual = new List<FlowTriggerTime>();
            var untimed = new List<FlowTriggerTime>();
            var pending = new Stack<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddPoweredSources(action.Id);
            while (pending.TryPop(out var id))
            {
                if (!visited.Add(id) || graph.Find(id) is not { } node) continue;
                bool hasSource = AddPoweredSources(id);
                bool hasEvidence = scanEvidence.TryGetValue(id, out var evidence) || flow.TriggerEvidence.TryGetValue(id, out evidence);
                if (node.Type == FlowNodeType.TrigLogMatch)
                {
                    logTrigger = true;
                    if (hasEvidence && evidence.Log is { } log) logs.Add(log);
                }
                else if (hasEvidence)
                {
                    if (node.Type is FlowNodeType.TrigSchedule or FlowNodeType.TrigInterval) timed.Add(evidence.Time);
                    else if (node.Type == FlowNodeType.TrigManual) manual.Add(evidence.Time);
                    else if (!hasSource) untimed.Add(evidence.Time);
                }
            }
            return new(logTrigger, logs.OrderBy(log => log.At).ThenBy(log => log.Seq).ToArray(),
                (timed.Count > 0 ? timed : manual.Count > 0 ? manual : untimed).Distinct().OrderBy(moment => moment.At).ToArray());

            bool AddPoweredSources(string target)
            {
                bool added = false;
                foreach (string source in graph.Sources(target))
                {
                    if (!reachable.Contains(source) || !states.TryGetValue(source, out var state) || !state.Output ||
                        !FollowsChoice(choices, source, target)) continue;
                    pending.Push(source);
                    added = true;
                }
                return added;
            }
        }

        private static void SelectSubtree(AutomationFlow flow, PlcExecutionGraph graph, string id)
        {
            var node = graph.Find(id);
            if (node == null) return;
            if (!node.IsContact) flow.WaitingActions.Add(id);
            foreach (string next in graph.Targets(id)) SelectSubtree(flow, graph, next);
        }

        private static bool SelectPath(AutomationFlow flow, PlcExecutionGraph graph, FlowNode node, bool input, IReadOnlySet<string> path)
        {
            if (!input) return false;
            if (flow.WaitingActions.Contains(node.Id)) return true;
            if (flow.WaitingActions.Any(path.Contains) && !IsDownstreamOfSelection(flow, graph, node.Id)) return false;
            flow.WaitingActions.Add(node.Id);
            return true;
        }

        private static bool IsDownstreamOfSelection(AutomationFlow flow, PlcExecutionGraph graph, string target)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>(flow.WaitingActions);
            while (pending.Count > 0)
            {
                string id = pending.Pop();
                if (!seen.Add(id)) continue;
                if (id == target) return true;
                foreach (string next in graph.Targets(id)) pending.Push(next);
            }
            return false;
        }

        public static string InstructionOf(FlowNode n) => n.IsContact && n.Negated
            ? (n.Logic == FlowLogicOp.LD ? "LDI" : n.Logic == FlowLogicOp.OR ? "ORI" : "ANI")
            : (n.Logic == FlowLogicOp.LD ? "LD" : n.Logic == FlowLogicOp.OR ? "OR" : "AND");
    }
}
