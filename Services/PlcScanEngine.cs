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
    public static class PlcScanEngine
    {
        public delegate Task<PlcSignal> ContactReader(FlowNode node);
        public delegate Task<FlowActionResult> OutputWriter(FlowNode node);

        public static async Task<FlowRunner.RunResult> ScanAsync(AutomationFlow flow, ContactReader read, OutputWriter write,
            bool manual = false, DateTime? now = null, Func<FlowActionResult, Task>? checkpoint = null,
            bool allowDisabledManual = false)
        {
            var r = new FlowRunner.RunResult();
            var time = now ?? DateTime.Now;
            flow.EnsurePlcModel();

            var paths = PlcLogic.ConnectedPaths(flow);
            string? reopenedEnd = null;
            if (flow.ToggleTodayRequested.HasValue || flow.RunResetRequested)
            {
                bool wantRun = flow.ToggleTodayRequested ?? true;
                if (flow.EndNode is { } end)
                {
                    PlcLogic.SetEndToday(flow, end, time, wantRun);
                    FlowRunLifecycle.ClearPath(flow, paths[end.Id]);
                    if (wantRun) reopenedEnd = end.Id;
                }
                else if (flow.RunResetRequested) FlowRunLifecycle.StartRun(flow, time);
                flow.ToggleTodayRequested = null;
                flow.RunResetRequested = false;
                if (checkpoint != null)
                    await checkpoint(new FlowActionResult { Ok = true, Message = wantRun ? "已设置为今日运行" : "已设置为今日不运行" }).ConfigureAwait(false);
            }

            if (!flow.Enabled && !(manual && allowDisabledManual)) { r.Message = "流程未启用"; return r; }
            if (flow.Paused) { r.Message = "流程已暂停"; return r; }
            if (flow.RunDayKey.Length == 0) FlowRunLifecycle.StartRun(flow, time);

            foreach (var end in flow.Nodes.Where(n => n.Kind == FlowNodeKind.Terminate))
            {
                if (PlcLogic.EndLatchDay(flow, end).Length == 0 || PlcLogic.IsEndComplete(flow, end, time)) continue;
                PlcLogic.SetEndToday(flow, end, time, enabled: true);
                FlowRunLifecycle.ClearPath(flow, paths[end.Id]);
            }
            var blockedPaths = PlcLogic.BlockedPaths(flow, time, paths);
            flow.RunComplete = PlcLogic.AllPathsBlocked(flow, paths, blockedPaths);
            bool Blocked(string id) => blockedPaths.Contains(paths[id]);

            var liveValues = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var signals = await ReadContacts(flow, read, Blocked, r, liveValues).ConfigureAwait(false);
            var states = new Dictionary<string, PlcNodeState>(StringComparer.OrdinalIgnoreCase);
            var pathsWaitingForReset = flow.ActionResults
                .Where(kv => !kv.Value.Ok && paths.ContainsKey(kv.Key))
                .Select(kv => paths[kv.Key]).ToHashSet();
            var failedPaths = new HashSet<HashSet<string>>();
            foreach (var n in PlcLogic.Topological(flow))
            {
                if (Blocked(n.Id))
                {
                    states[n.Id] = new PlcNodeState();
                    continue;
                }
                var sources = flow.SourcesOf(n.Id).Where(states.ContainsKey).Select(id => states[id]).ToList();
                if (n.IsContact)
                {
                    var signal = signals[n.Id];
                    var state = PlcLogic.Evaluate(n, sources, signal.Value);
                    state.Available = signal.Available;
                    // 灯只看实时值；锁存只影响本轮是否导通。
                    state.Value = liveValues.TryGetValue(n.Id, out bool liveNow) ? liveNow : signal.Value;
                    if (state.Value && state.Output && !pathsWaitingForReset.Contains(paths[n.Id]))
                    {
                        bool latchable = n.Type != FlowNodeType.TrigManual && n.GetBool("latch", true);
                        bool newOccurrence = !latchable || flow.SatisfiedContacts.Add(n.Id);
                        if (newOccurrence && latchable && n.Type == FlowNodeType.TrigLogMatch)
                            LogLatch.Consume(flow, n.Id);
                        if (newOccurrence && signal.ScheduleDay is { } scheduledDay)
                            PlcSchedule.MarkTriggered(flow, n, scheduledDay);
                    }
                    states[n.Id] = state;
                    if (state.Output) PlanSuccessors(flow, n, states);
                    r.Steps.Add(n.Title + "：" + (!signal.Available ? "数据不可用" : signal.Value ? "满足" : "不满足")
                        + "，" + (state.Output ? "继续" : "停止"));
                    continue;
                }

                bool input = sources.Count > 0 && sources.Any(s => s.Output);
                bool selected = SelectPath(flow, n, input, paths[n.Id]);
                if (n.Kind == FlowNodeKind.Terminate)
                {
                    flow.PlcPower[n.Id] = input && selected;
                    states[n.Id] = new PlcNodeState { Value = input, Input = input, Output = input && selected };
                    continue;
                }

                if (n.Type == FlowNodeType.ActDelay)
                {
                    if (!input || !selected) flow.DelayUntil.Remove(n.Id);
                    else if (!flow.DelayUntil.TryGetValue(n.Id, out _))
                    {
                        flow.DelayUntil[n.Id] = time.AddSeconds(Math.Clamp(n.GetInt("seconds", 10), 0, 3600));
                    }
                    if (input && selected && flow.DelayUntil.TryGetValue(n.Id, out var until) && time >= until)
                    {
                        flow.ActionResults[n.Id] = new FlowActionResult { Ok = true, At = time, Message = "等待完成" };
                        flow.RunningActions[n.Id] = flow.ActionResults[n.Id];
                        r.Steps.Add(n.Title + "：等待完成");
                    }
                    bool output = input && selected && flow.ActionResults.TryGetValue(n.Id, out var delayResult) && delayResult.Ok;
                    flow.PlcPower[n.Id] = input && selected;
                    states[n.Id] = new PlcNodeState { Value = input, Input = input, Output = output };
                    if (output) PlanSuccessors(flow, n, states);
                    continue;
                }

                if ((!input || !selected) && flow.ActionResults.TryGetValue(n.Id, out var old) && !old.Ok)
                    flow.ActionResults.Remove(n.Id);
                bool unknownResult = flow.RunningActions.TryGetValue(n.Id, out var pending)
                    && !pending.Ok && pending.Message == "结果待确认";
                if (input && selected && unknownResult && !manual)
                {
                    r.Message = "上次「" + n.Title + "」的外部结果未确认，未自动重复；请核对后手动运行";
                    r.Steps.Add(r.Message);
                    flow.PlcPower[n.Id] = input;
                    states[n.Id] = new PlcNodeState { Value = input, Input = input, Output = false };
                    continue;
                }
                // A held contact continues the same round without replaying an executor.
                if (input && selected && (manual || !flow.ActionResults.ContainsKey(n.Id)))
                {
                    flow.RunningActions[n.Id] = new FlowActionResult { Ok=false, At=time, Message="结果待确认" };
                    if (checkpoint != null) await checkpoint(new FlowActionResult { Ok = true, Message = "准备执行：" + n.Title }).ConfigureAwait(false);
                    var result = await write(n).ConfigureAwait(false);
                    flow.RunningActions.Remove(n.Id);
                    result.At = time;
                    flow.ActionResults[n.Id] = result;

                    if (!result.Ok) failedPaths.Add(paths[n.Id]);

                    r.Triggered = true;
                    r.Steps.Add("执行「" + n.Title + "」：" + result.Message);
                    r.Message = result.Ok ? "已执行：" + n.Title : "执行失败：" + n.Title + " · " + result.Message;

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
                if (input && selected && succeeded) PlanSuccessors(flow, n, states);
            }

            var selectedNodes = flow.WaitingActions.Select(flow.FindNode).OfType<FlowNode>().ToList();
            var reachedEnds = selectedNodes.Where(n => n.Kind == FlowNodeKind.Terminate
                && states.TryGetValue(n.Id, out var state) && state.Output
                && FlowRunLifecycle.EndInputsComplete(flow, n)).ToList();
            var completedPaths = selectedNodes
                .Where(n => n.Kind == FlowNodeKind.Action && !flow.TargetsOf(n.Id).Any()
                    && states.TryGetValue(n.Id, out var state) && state.Output)
                .Concat(reachedEnds).Select(n => paths[n.Id]).ToHashSet();

            if (completedPaths.Count > 0)
            {
                if (checkpoint != null) await checkpoint(new FlowActionResult { Ok = true, Message = "准备收尾" }).ConfigureAwait(false);
                foreach (var end in reachedEnds)
                    if (end.Id != reopenedEnd)
                    {
                        PlcLogic.SetEndToday(flow, end, time, enabled: false);
                        blockedPaths.Add(paths[end.Id]);
                    }
                foreach (var path in completedPaths) FlowRunLifecycle.ClearPath(flow, path);
                flow.RunComplete = PlcLogic.AllPathsBlocked(flow, paths, blockedPaths);
                flow.LastRunAt = time;
                flow.RunCount += completedPaths.Count;
                r.Triggered = true;
                r.Passed = failedPaths.Count == 0;
                r.Message = reachedEnds.Any(end => end.Id != reopenedEnd)
                    ? "已到达「当天完成」，对应流程将在日界后再次触发"
                    : "本轮已完成，等待条件重新满足后再次执行";
                r.Steps.Add(r.Message);
                if (checkpoint != null) await checkpoint(new FlowActionResult { Ok = true, Message = r.Message }).ConfigureAwait(false);
            }
            else if (r.Triggered) r.Passed = failedPaths.Count == 0;

            foreach (var path in failedPaths)
            {
                bool logRound = path.Any(id => flow.SatisfiedContacts.Contains(id)
                    && flow.FindNode(id)?.Type == FlowNodeType.TrigLogMatch);
                if (logRound) FlowRunLifecycle.ClearPath(flow, path);
                else flow.SatisfiedContacts.ExceptWith(path);
            }
            if (r.Message.Length == 0) r.Message = flow.RunComplete ? "今日已完成" : "等待本轮条件或动作完成";

            flow.RuntimeStates = states;
            flow.Disarm();
            return r;
        }

        private static async Task<Dictionary<string, PlcSignal>> ReadContacts(AutomationFlow flow,
            ContactReader read, Func<string, bool> blocked, FlowRunner.RunResult r,
            Dictionary<string, bool>? liveValues = null)
        {
            var signals = new Dictionary<string, PlcSignal>(StringComparer.OrdinalIgnoreCase);
            var states = new Dictionary<string, PlcNodeState>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in PlcLogic.Topological(flow).Where(n => n.IsContact && !blocked(n.Id)))
            {
                PlcSignal signal;
                try { signal = await read(n).ConfigureAwait(false); }
                catch (Exception ex) { signal = new PlcSignal(false, false); r.Steps.Add(n.Title + "：读取失败 · " + ex.Message); }
                bool live = signal.Available && (n.Negated ? !signal.Value : signal.Value);

                var sources = flow.SourcesOf(n.Id).Where(states.ContainsKey).Select(id => states[id]).ToList();
                bool latchable = n.Type != FlowNodeType.TrigManual && n.GetBool("latch", true);
                bool effective = live || (latchable && flow.SatisfiedContacts.Contains(n.Id));
                var state = PlcLogic.Evaluate(n, sources, effective);
                signal = new PlcSignal(effective, signal.Available) { ScheduleDay = signal.ScheduleDay };
                signals[n.Id] = signal;
                state.Value = live;
                state.Available = signal.Available;
                states[n.Id] = state;
                if (liveValues != null) liveValues[n.Id] = live;
                if (live) r.ContactLit[n.Id] = true;
            }
            flow.RuntimeStates = states;
            return signals;
        }

        private static void PlanSuccessors(AutomationFlow flow, FlowNode source,
            Dictionary<string, PlcNodeState> states)
        {
            var targets = flow.TargetsOf(source.Id).Select(flow.FindNode).Where(n => n != null).ToList();
            if (targets.Count == 0) return;
            bool choice = source.BranchMode == FlowBranchMode.Choice && targets.Count > 1;
            if (choice)
            {
                var target = targets.FirstOrDefault(n => states.TryGetValue(n!.Id, out var s) && s.Output);
                if (target != null) SelectSubtree(flow, target.Id);
                return;
            }
            foreach (var target in targets) SelectSubtree(flow, target!.Id);
        }

        private static void SelectSubtree(AutomationFlow flow, string id)
        {
            var node = flow.FindNode(id);
            if (node == null) return;
            if (!node.IsContact) flow.WaitingActions.Add(id);
            foreach (string next in flow.TargetsOf(id)) SelectSubtree(flow, next);
        }

        private static bool SelectPath(AutomationFlow flow, FlowNode node, bool input, IReadOnlySet<string> path)
        {
            if (!input) return false;
            if (flow.WaitingActions.Contains(node.Id)) return true;
            if (flow.WaitingActions.Any(path.Contains) && !IsDownstreamOfSelection(flow, node.Id)) return false;
            flow.WaitingActions.Add(node.Id);
            return true;
        }

        private static bool IsDownstreamOfSelection(AutomationFlow flow, string target)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>(flow.WaitingActions);
            while (pending.Count > 0)
            {
                string id = pending.Pop();
                if (!seen.Add(id)) continue;
                if (id == target) return true;
                foreach (string next in flow.TargetsOf(id)) pending.Push(next);
            }
            return false;
        }

        public static string InstructionOf(FlowNode n) => n.IsContact && n.Negated
            ? (n.Logic == FlowLogicOp.LD ? "LDI" : n.Logic == FlowLogicOp.OR ? "ORI" : "ANI")
            : (n.Logic == FlowLogicOp.LD ? "LD" : n.Logic == FlowLogicOp.OR ? "OR" : "AND");
    }
}
