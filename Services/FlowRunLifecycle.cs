using System;
using System.Collections.Generic;
using System.Linq;
using SoulLink.Models;

namespace SoulLink.Services
{
    /// <summary>一次运行只收尾实际选中的支路；并行支路全部成功才完成。</summary>
    public static class FlowRunLifecycle
    {
        public static bool IsTerminal(AutomationFlow flow, FlowNode node)
            => node.Kind == FlowNodeKind.Action || node.Kind == FlowNodeKind.Terminate;

        public static bool AllActivePathsComplete(AutomationFlow flow,
            Dictionary<string, FlowActionResult> results, HashSet<string> selected,
            DateTime? now = null)
        {
            foreach (var n in flow.Nodes.Where(n=>IsTerminal(flow,n)))
            {
                if (selected.Count > 0 && !selected.Contains(n.Id)) continue;
                if (n.Kind == FlowNodeKind.Terminate) continue;
                if (results.TryGetValue(n.Id, out var r) && r.Ok) continue;
                return false;
            }
            return true;
        }

        public static void StartRun(AutomationFlow flow, DateTime? now = null)
        {
            flow.RunComplete = false;
            flow.RunDayKey = PlcLogic.DayKey(now ?? DateTime.Now,
                PlcLogic.HasEnd(flow) ? PlcLogic.EndBoundaryHour(flow) : 0);
            flow.SatisfiedContacts.Clear(); flow.WaitingActions.Clear(); ClearConfirmedActions(flow);
            flow.PlcPower.Clear(); flow.ActionResults.Clear(); flow.DelayUntil.Clear();
            // ★ 事件锁存：新一轮开始，丢弃上一轮残留的待消费日志事件与游标。
            //   游标会在下一轮扫描按「当前尾窗末尾」重建（= 不补历史，重启/跨日语义）。
            flow.LogTriggers.Clear();
            flow.TriggerEvidence.Clear();
            flow.TriggerChoices.Clear();
        }

        public static void CompleteRun(AutomationFlow flow, DateTime now, bool daily)
        {
            bool hasEnd = PlcLogic.HasEnd(flow);
            flow.RunComplete = hasEnd;
            flow.RunDayKey = PlcLogic.DayKey(now,
                hasEnd ? PlcLogic.EndBoundaryHour(flow) : 0);
            flow.SatisfiedContacts.Clear(); flow.WaitingActions.Clear(); ClearConfirmedActions(flow);
            flow.PlcPower.Clear(); flow.DelayUntil.Clear(); flow.ActionResults.Clear();
            flow.TriggerEvidence.Clear();
            flow.TriggerChoices.Clear();
            if (daily) PlcLogic.CompleteToday(flow, now);
        }

        internal static void ClearConfirmedActions(AutomationFlow flow)
        {
            foreach (var id in flow.RunningActions.Where(entry => !entry.Value.IsUnconfirmed).Select(entry => entry.Key).ToArray())
                flow.RunningActions.Remove(id);
        }

        internal static bool ResolvePendingAction(AutomationFlow flow, string nodeId, FlowActionResult pending, bool executed)
        {
            if (flow.FindNode(nodeId)?.Kind != FlowNodeKind.Action
                || !flow.RunningActions.TryGetValue(nodeId, out var current)
                || !ReferenceEquals(current, pending) || !current.IsUnconfirmed) return false;

            flow.RunningActions.Remove(nodeId);
            flow.ActionResults[nodeId] = new FlowActionResult
            {
                Ok = executed,
                ReceiptVerifiedExecuted = executed,
                At = pending.At,
                Message = executed ? "已核对设备端执行" : "已核对设备端未执行"
            };
            return true;
        }

        internal static bool EndInputsComplete(AutomationFlow flow, FlowNode end)
        {
            var pending = new Stack<string>(flow.SourcesOf(end.Id));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pending.TryPop(out string? id))
            {
                if (!seen.Add(id)) continue;
                if (flow.WaitingActions.Contains(id) && flow.FindNode(id)?.Kind == FlowNodeKind.Action
                    && (!flow.ActionResults.TryGetValue(id, out var result) || !result.Ok)) return false;
                foreach (string source in flow.SourcesOf(id)) pending.Push(source);
            }
            return true;
        }

        internal static void ClearPath(AutomationFlow flow, IReadOnlySet<string> path)
        {
            foreach (string id in path)
            {
                flow.SatisfiedContacts.Remove(id);
                flow.TriggerEvidence.Remove(id);
                flow.TriggerChoices.Remove(id);
                flow.WaitingActions.Remove(id);
                if (flow.RunningActions.TryGetValue(id, out var pending) && !pending.IsUnconfirmed)
                    flow.RunningActions.Remove(id);
                flow.PlcPower.Remove(id);
                flow.ActionResults.Remove(id);
                flow.DelayUntil.Remove(id);
            }
        }
    }
}
