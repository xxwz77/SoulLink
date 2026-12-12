using System;
using System.Collections.Generic;
using System.Linq;
using SoulLink.Models;
using static SoulLink.Services.CoopMainOnlinePlan;

namespace SoulLink.Services;

// Older workbench merges replaced every node ID but retained the plan parameters.
// Recover only a complete, isolated tree. Never infer a seat from a display name.
internal sealed record CoopPlanRecovery(AutomationFlow Source, AutomationFlow Plan, AutomationFlow? Remainder)
{
    internal static bool Candidate(AutomationFlow flow, CoopMainOnlineKey key, string account) =>
        flow.AccountId == account && !flow.Id.StartsWith(FlowNodeCatalog.MainPlanPrefix, StringComparison.Ordinal) &&
        !flow.Id.StartsWith(FlowNodeCatalog.AlternatePlanPrefix, StringComparison.Ordinal) &&
        flow.Nodes.Any(n => n.Type == FlowNodeType.CondBgiTaskCompleted) &&
        flow.Nodes.Any(n => n.Type == FlowNodeType.ActCoopWaitRoomJoin &&
            n.Get("role") == CoopMainOnlineKey.RoleReference(key.Seat, key.Binding));

    internal static CoopPlanRecovery? Split(AutomationFlow source, CoopMainOnlineKey key, string account, DateTime now)
    {
        if (!key.IsValid || !Candidate(source, key, account) ||
            source.Nodes.DistinctBy(n => n.Id, StringComparer.OrdinalIgnoreCase).Count() != source.Nodes.Count ||
            source.Edges.Any(e => source.FindNode(e.From) == null || source.FindNode(e.To) == null)) return null;
        var plan = FlowEdits.DraftOf(source);
        var timers = plan.Nodes.Where(n => n.Type == FlowNodeType.TrigSchedule && n.Get("coopJoinWhen").Length > 0).ToArray();
        if (timers.Length != 1) return null;
        var timer = timers[0];
        string oldTimer = timer.Id;
        var path = PlcLogic.ConnectedPaths(plan)[oldTimer];
        plan.Nodes.RemoveAll(n => !path.Contains(n.Id));
        plan.Edges.RemoveAll(e => !path.Contains(e.From));
        if (plan.Nodes.Any(n => n.Negated || n.Get("user").Length > 0) ||
            plan.Nodes.Count(n => n.Type == FlowNodeType.ActCoopWaitRoomJoin) != 1 ||
            !Candidate(plan, key, account) || plan.Nodes.Count(n => n.Kind == FlowNodeKind.Terminate) > 1 ||
            source.RunningActions.Any(p => path.Contains(p.Key) && p.Value.IsUnconfirmed) ||
            source.DelayUntil.Keys.Any(path.Contains)) return null;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in plan.Nodes)
        {
            var parent = plan.SourcesOf(n.Id) is [var id] ? plan.FindNode(id) : null;
            var parentSource = parent != null && plan.SourcesOf(parent.Id) is [var upstream] ? plan.FindNode(upstream) : null;
            string? canonical = n.Type switch
            {
                FlowNodeType.TrigSchedule when n == timer => Schedule,
                FlowNodeType.CondDogfoodRoute => n.GetBool("expectA", false) ? RouteA : RouteB,
                FlowNodeType.ActCoopWaitRoomJoin => Join,
                FlowNodeType.CondCoopHostFinished => HostedRideDone,
                FlowNodeType.CondCoopHostFailed => HostedRideFailed,
                FlowNodeType.CondCoopLogAfterBulk => JoinLog,
                FlowNodeType.CondBgiTaskCompleted when n.GetBool("wholeDragon", false) => "coop-wait-parent",
                FlowNodeType.CondBgiTaskCompleted when parentSource == timer => SoloDone,
                FlowNodeType.CondBgiTaskCompleted when parentSource?.Type == FlowNodeType.CondDogfoodRoute => BeforeJoinDone,
                FlowNodeType.ActCoopFinish when parent?.Type == FlowNodeType.CondCoopHostFinished => RunAfterHostedRide,
                FlowNodeType.ActCoopFinish => RunB,
                FlowNodeType.ActEndFlow => n.Id,
                _ when IsTask(n) => parent?.Type switch
                {
                    FlowNodeType.TrigSchedule => Solo,
                    FlowNodeType.CondDogfoodRoute => parent.GetBool("expectA", false) ? BeforeJoin : RunB,
                    FlowNodeType.ActCoopWaitRoomJoin or FlowNodeType.CondBgiTaskCompleted => Waiting,
                    FlowNodeType.CondCoopHostFinished => RunAfterHostedRide,
                    FlowNodeType.CondCoopHostFailed => RunAfterHostedRideFailure,
                    _ => null
                },
                _ => null
            };
            if (canonical == null || map.ContainsValue(canonical)) return null;
            map.Add(n.Id, canonical);
        }
        foreach (var edge in plan.Edges) { edge.From = map[edge.From]; edge.To = map[edge.To]; }
        plan.EditorTrees = plan.EditorTrees?.Where(t => path.Contains(t.AnchorNodeId))
            .Select(t => t with { AnchorNodeId = map[t.AnchorNodeId] }).ToList();
        foreach (var n in plan.Nodes)
        {
            n.Id = map[n.Id];
            if (FlowNodeCatalog.PlanOnly(n.Type) && map.TryGetValue(n.Get("task"), out var task)) n.Set("task", task);
        }
        plan.Id = key.FlowId;
        plan.CreatedAt = now;
        plan.Paused = source.Paused;
        plan.PauseReason = source.PauseReason;
        var settings = ReadSettings(plan);
        if (!settings.IsValid) return null;
        var expected = Create(key, account, settings, now);
        plan.Name = expected.Name;
        plan.AutoName = false;
        // Compare the full execution graph, allowing an optional user-added daily END.
        if (plan.Nodes.Count(n => n.Kind != FlowNodeKind.Terminate) != expected.Nodes.Count ||
            expected.Nodes.Any(n => plan.FindNode(n.Id) is not { } actual || actual.Type != n.Type ||
                actual.Kind != n.Kind || actual.Logic != n.Logic || actual.BranchMode != n.BranchMode ||
                n.Params.Any(pair => actual.Get(pair.Key) != pair.Value) ||
                !plan.SourcesOf(n.Id).Order().SequenceEqual(expected.SourcesOf(n.Id).Order()))) return null;

        if (source.ScheduleLastTriggeredDay.TryGetValue(oldTimer, out var day)) plan.ScheduleLastTriggeredDay[Schedule] = day;
        if (source.ContactPulseAt.TryGetValue(oldTimer, out var at)) plan.ContactPulseAt[Schedule] = at;
        if (source.ScheduleFireCount.TryGetValue(oldTimer, out int count)) plan.ScheduleFireCount[Schedule] = count;
        if (source.ScheduleCycleDay.TryGetValue(oldTimer, out var cycle)) plan.ScheduleCycleDay[Schedule] = cycle;
        if (plan.EndNode is { } end && source.EndLatchDays.TryGetValue(end.Id, out var latch))
            plan.DailyLatchKey = plan.EndLatchDays[end.Id] = latch;

        var rest = FlowEdits.DraftOf(source);
        rest.Nodes.RemoveAll(n => path.Contains(n.Id));
        rest.Edges.RemoveAll(e => path.Contains(e.From));
        rest.EditorTrees?.RemoveAll(t => path.Contains(t.AnchorNodeId));
        return new(source, plan, rest.Nodes.Count == 0 ? null : FlowEdits.Commit(rest, source, now, null));
    }
}
