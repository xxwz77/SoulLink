using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SoulLink.Services;

namespace SoulLink.Models;

internal static class FlowEdits
{
    internal static AutomationFlow DraftOf(AutomationFlow source)
    {
        var draft = new AutomationFlow { Id = source.Id, CreatedAt = source.CreatedAt };
        CopyDefinition(draft, source);
        draft.EnsurePlcModel();
        return draft;
    }

    internal static string DefinitionOf(AutomationFlow flow) => JsonSerializer.Serialize(new
    {
        Name = flow.DisplayName.Trim(), flow.AutoName, flow.AccountId, flow.Enabled,
        Nodes = flow.Nodes.Select(n => new
        {
            n.Id, n.Type, n.Kind, X = Math.Round(n.X, 4), Y = Math.Round(n.Y, 4),
            n.Logic, n.Negated, n.BranchMode, n.DayBoundaryHour,
            Params = CompareParams(n)
        }),
        flow.Edges,
        flow.EditorPlanId, EditorTrees = flow.EditorTrees?.OrderBy(tag => tag?.Id, StringComparer.Ordinal)
    });

    private static IEnumerable<KeyValuePair<string, string>> CompareParams(FlowNode node)
    {
        var parameters = new SortedDictionary<string, string>(node.Params, StringComparer.Ordinal);
        foreach (var field in FlowNodeCatalog.Get(node.Type)?.Params ?? Enumerable.Empty<FlowParamDef>())
            parameters.TryAdd(field.Key, field.Key == "time" && node.Type == FlowNodeType.TrigSchedule
                ? PlcSchedule.ClockText(node) : field.Default);
        if (node.Type == FlowNodeType.TrigSchedule && parameters.TryGetValue("weekDays", out var days)
            && PlcSchedule.TryReadWeekDays(days, out int mask)) parameters["weekDays"] = mask.ToString();
        return parameters;
    }

    internal static bool SameOwner(AutomationFlow draft, AutomationFlow live)
        => string.Equals(draft.AccountId, live.AccountId, StringComparison.OrdinalIgnoreCase);

    internal static void ReadRuntime(AutomationFlow draft, AutomationFlow? live, DateTime now, bool? today,
        IReadOnlyDictionary<string, bool>? endChanges = null)
    {
        bool sameOwner = live != null && SameOwner(draft, live);
        draft.Paused = live?.Paused ?? false;
        draft.PauseReason = live?.PauseReason ?? "";
        if (live != null) draft.CreatedAt = sameOwner ? live.CreatedAt : now;
        CopyEndLatches(draft, sameOwner ? live : null);
        draft.RunDayKey = sameOwner ? live!.RunDayKey : "";
        draft.ScheduleFireCount = sameOwner ? new(live!.ScheduleFireCount, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        draft.ScheduleCycleDay = sameOwner ? new(live!.ScheduleCycleDay, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        draft.ScheduleLastTriggeredDay = sameOwner ? new(live!.ScheduleLastTriggeredDay, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        draft.ContactPulseAt = sameOwner ? new(live!.ContactPulseAt, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        draft.SatisfiedContacts = sameOwner ? new(live!.SatisfiedContacts, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        draft.DelayUntil = sameOwner ? new(live!.DelayUntil, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        if (sameOwner) ResetEditedSchedules(draft, ChangedSchedules(draft, live!), now, commit: false);
        if (today.HasValue) PlcLogic.SetTodayRun(draft, now, today.Value);
        ApplyEndChanges(draft, now, endChanges);
        draft.RunComplete = PlcLogic.IsDailyComplete(draft, now);
    }

    internal static AutomationFlow Commit(AutomationFlow draft, AutomationFlow? live, DateTime now, bool? today,
        IReadOnlyDictionary<string, bool>? endChanges = null)
    {
        bool sameOwner = live != null && SameOwner(draft, live);
        var result = sameOwner ? live!.CopyCurrentState() : new AutomationFlow
        {
            Id = draft.Id,
            CreatedAt = live == null ? draft.CreatedAt : now,
            RunCount = live?.RunCount ?? 0,
            Paused = live?.Paused ?? draft.Paused,
            PauseReason = live?.PauseReason ?? draft.PauseReason
        };
        if (sameOwner && (draft.EndNode?.Id != live!.EndNode?.Id || draft.EndBoundaryHour != live.EndBoundaryHour))
        {
            result.ToggleTodayRequested = null;
            result.RunResetRequested = false;
        }
        CopyDefinition(result, draft);
        foreach (var node in result.Nodes.Where(n => n.Type is FlowNodeType.ActStartGroups or FlowNodeType.ActStartOneDragon))
        {
            if (FlowNodeCatalog.IsBgiAssistantEnabled(node.Get(FlowNodeCatalog.BgiQueueModeKey)))
                node.Set(FlowNodeCatalog.BgiQueueModeKey, FlowNodeCatalog.BgiQueuePreempt);
            node.Params.Remove(FlowNodeCatalog.BgiQueueResumeKey);
        }
        var scheduleChanges = sameOwner ? ChangedSchedules(result, live!) : [];
        if (sameOwner) KeepCurrentNodes(result, live!, forceCopy: scheduleChanges.Count > 0 || endChanges is { Count: > 0 });
        CopyEndLatches(result, sameOwner ? live : null);
        ResetEditedSchedules(result, scheduleChanges, now, commit: true);
        ApplyEndChanges(result, now, endChanges);
        result.RunComplete = PlcLogic.IsDailyComplete(result, now);
        if (today.HasValue && result.HasEnd)
        {
            result.ToggleTodayRequested = today;
            result.RunResetRequested = false;
            PlcLogic.SetTodayRun(result, now, today.Value);
        }
        return result;
    }

    private static List<string> ChangedSchedules(AutomationFlow target, AutomationFlow source)
    {
        var previous = source.Nodes.Where(n => n.Type == FlowNodeType.TrigSchedule)
            .ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        return target.Nodes.Where(n => n.Type == FlowNodeType.TrigSchedule &&
                (!previous.TryGetValue(n.Id, out var old) || !PlcSchedule.SameTiming(n, old)))
            .Select(n => n.Id).ToList();
    }

    internal static void ResetEditedSchedules(AutomationFlow flow, IReadOnlyCollection<string> changed, DateTime now, bool commit)
    {
        if (changed.Count == 0) return;
        foreach (string id in changed)
        {
            flow.ScheduleFireCount.Remove(id);
            flow.ScheduleCycleDay.Remove(id);
            if (flow.FindNode(id)?.GetBool("singleLocalDay", false) != true)
            {
                flow.ScheduleLastTriggeredDay.Remove(id);
                flow.ContactPulseAt.Remove(id);
            }
        }

        var paths = PlcLogic.ConnectedPaths(flow);
        var affected = changed.Select(id => paths[id]).ToHashSet();
        foreach (var path in affected)
        {
            if (commit) FlowRunLifecycle.ClearPath(flow, path);
            else flow.SatisfiedContacts.ExceptWith(path);
        }
        foreach (var end in flow.Nodes.Where(n => n.Kind == FlowNodeKind.Terminate && affected.Contains(paths[n.Id])))
            PlcLogic.SetEndToday(flow, end, now, enabled: true);
        if (commit && flow.EndNode is { } first && affected.Contains(paths[first.Id]))
        {
            flow.ToggleTodayRequested = null;
            flow.RunResetRequested = false;
        }
        flow.ResetScheduleScan();
    }

    private static void CopyEndLatches(AutomationFlow target, AutomationFlow? source)
    {
        target.EndLatchDays = new(StringComparer.OrdinalIgnoreCase);
        target.DailyLatchKey = "";
        if (source == null) return;
        foreach (var end in target.Nodes.Where(n => n.Kind == FlowNodeKind.Terminate))
        {
            var old = source.FindNode(end.Id);
            if (old?.Kind != FlowNodeKind.Terminate || old.DayBoundaryHour != end.DayBoundaryHour) continue;
            string day = PlcLogic.EndLatchDay(source, old);
            if (day.Length > 0) target.EndLatchDays[end.Id] = day;
        }
        if (target.EndNode is { } first) target.DailyLatchKey = target.EndLatchDays.GetValueOrDefault(first.Id) ?? "";
    }

    private static void ApplyEndChanges(AutomationFlow flow, DateTime now, IReadOnlyDictionary<string, bool>? changes)
    {
        if (changes == null) return;
        foreach (var (id, enabled) in changes)
            if (flow.FindNode(id) is { Kind: FlowNodeKind.Terminate } end)
                PlcLogic.SetEndToday(flow, end, now, enabled);
    }

    private static void CopyDefinition(AutomationFlow target, AutomationFlow source)
    {
        target.Name = source.Name;
        target.AutoName = source.AutoName;
        target.AccountId = source.AccountId;
        target.Enabled = source.Enabled;
        target.EngineVersion = source.EngineVersion;
        target.LifecycleVersion = source.LifecycleVersion;
        target.DayBoundaryHour = source.DayBoundaryHour;
        target.ConditionMode = source.ConditionMode;
        target.ArmTimeoutMinutes = source.ArmTimeoutMinutes;
        target.PersistLatched = source.PersistLatched;
        target.Nodes = (source.Nodes ?? new()).Select(n => new FlowNode
        {
            Id = n.Id, Type = n.Type, Kind = n.Kind, X = n.X, Y = n.Y, Logic = n.Logic, Negated = n.Negated,
            BranchMode = n.BranchMode, DayBoundaryHour = n.DayBoundaryHour, Params = new(n.Params ?? new())
        }).ToList();
        target.Edges = (source.Edges ?? new()).Select(e => new FlowEdge { From = e.From, To = e.To, Branch = e.Branch }).ToList();
        target.EditorTrees = source.EditorTrees?.ToList();
        target.EditorPlanId = source.EditorPlanId;
    }

    private static void KeepCurrentNodes(AutomationFlow result, AutomationFlow live, bool forceCopy)
    {
        var current = result.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var retained = live.Nodes.Where(node => current.TryGetValue(node.Id, out var next) &&
                node.Type == next.Type && (node.ModuleAction is not { } binding ||
                    next.ModuleAction == binding && node.Get("user") == next.Get("user") &&
                    node.Get(FlowNodeCatalog.ModuleChoiceKey) == next.Get(FlowNodeCatalog.ModuleChoiceKey)))
            .Select(node => node.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!forceCopy && retained.Count == live.Nodes.Count) return;

        Dictionary<string, T> Keep<T>(Dictionary<string, T> values)
            => values.Where(item => retained.Contains(item.Key)).ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
        HashSet<string> KeepSet(HashSet<string> values)
            => values.Where(retained.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);

        result.RunningActions = Keep(result.RunningActions);
        result.WaitingActions = KeepSet(result.WaitingActions);
        result.PlcPower = Keep(result.PlcPower);
        result.ActionResults = Keep(result.ActionResults);
        result.ContactPulseAt = Keep(result.ContactPulseAt);
        result.ScheduleFireCount = Keep(result.ScheduleFireCount);
        result.ScheduleCycleDay = Keep(result.ScheduleCycleDay);
        result.ScheduleLastTriggeredDay = Keep(result.ScheduleLastTriggeredDay);
        result.DelayUntil = Keep(result.DelayUntil);
        result.SatisfiedContacts = KeepSet(result.SatisfiedContacts);
        result.LogTriggers = Keep(result.LogTriggers);
        result.TriggerEvidence = Keep(result.TriggerEvidence);
        result.TriggerChoices = Keep(result.TriggerChoices);
        result.RuntimeStates = Keep(result.RuntimeStates);
    }
}
