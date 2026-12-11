using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;

namespace SoulLink.Services;

internal readonly record struct CoopMainOnlineKey(Guid Account, Guid Binding, Guid Room, Guid Seat)
{
    private const string Prefix = "coop-main-online-";
    internal string FlowId => $"{Prefix}{Account:N}-{Binding:N}-{Room:N}-{Seat:N}";
    internal static string RoleReference(Guid seat, Guid generation) => generation == seat ? $"{seat:N}" : $"{seat:N}/{generation:N}";
    internal bool IsValid => Account != Guid.Empty && Binding != Guid.Empty && Room != Guid.Empty && Seat != Guid.Empty;

    internal static bool TryFrom(CoopSelection selection, out CoopMainOnlineKey key)
    {
        key = new(selection.Account, selection.EntitlementGeneration, selection.Room, selection.Seat);
        return selection is { Role: LocalRole.Main, RoomCategory: LobbyRoomCategory.Main } && key.IsValid;
    }

    internal static bool TryFrom(AutomationFlow flow, out CoopMainOnlineKey key)
    {
        key = default;
        if (!flow.Id.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var ids = flow.Id[Prefix.Length..].Split('-');
        if (ids.Length != 4 || !Guid.TryParseExact(ids[0], "N", out Guid account)
            || !Guid.TryParseExact(ids[1], "N", out Guid binding) || !Guid.TryParseExact(ids[2], "N", out Guid room)
            || !Guid.TryParseExact(ids[3], "N", out Guid seat)) return false;
        key = new(account, binding, room, seat);
        return key.IsValid;
    }
}

internal enum CoopMainOnlineJoinWhen { Immediate, AfterTask, AfterLog }
internal enum CoopMainOnlineActionKind { None, OneDragon, Group }

internal sealed record CoopMainOnlineAction(CoopMainOnlineActionKind Kind, string Name)
{
    internal static readonly CoopMainOnlineAction None = new(CoopMainOnlineActionKind.None, "");
    internal bool IsValid => Enum.IsDefined(Kind) && (Kind == CoopMainOnlineActionKind.None || BgiEditorRuntime.SafeName(Name));
}

internal sealed record CoopMainOnlineSettings(bool Enabled, TimeOnly Time, int StepSeconds, int ResetDays)
{
    internal static readonly CoopMainOnlineSettings Default = new(false, new TimeOnly(4, 0), 0, 0);
    internal string SoloGroup { get; init; } = CoopGroupTemplates.SoloName;
    internal string SoloDragon { get; init; } = "";
    internal CoopMainOnlineJoinWhen JoinWhen { get; init; }
    internal CoopMainOnlineAction BeforeJoin { get; init; } = CoopMainOnlineAction.None;
    internal CoopMainOnlineAction WhileWaiting { get; init; } = CoopMainOnlineAction.None;
    internal CoopMainOnlineAction AfterHostedRide { get; init; } = CoopMainOnlineAction.None;
    internal CoopMainOnlineAction OnRouteB { get; init; } = CoopMainOnlineAction.None;
    internal string JoinLogPattern { get; init; } = "";

    internal bool IsValid => StepSeconds >= 0 && ResetDays is >= 0 and <= 999 && BgiEditorRuntime.SafeName(SoloGroup)
        && (SoloDragon.Length == 0 || BgiEditorRuntime.SafeName(SoloDragon))
        && Enum.IsDefined(JoinWhen) && BeforeJoin.IsValid && WhileWaiting.IsValid && AfterHostedRide.IsValid && OnRouteB.IsValid
        && (JoinWhen != CoopMainOnlineJoinWhen.AfterLog || PlcLogMatcher.ValidPattern(JoinLogPattern, false));
}

internal static class CoopMainOnlinePlan
{
    internal const string Schedule = "coop-schedule";
    internal const string Solo = "coop-solo";
    internal const string SoloDone = "coop-solo-done";
    internal const string RouteA = "coop-route-a";
    internal const string RouteB = "coop-route-b";
    internal const string BeforeJoin = "coop-before-join";
    internal const string BeforeJoinDone = "coop-before-join-done";
    internal const string JoinLog = "coop-join-log";
    internal const string Join = "coop-join";
    internal const string Waiting = "coop-waiting";
    internal const string HostedRideDone = "coop-hosted-ride-done";
    internal const string RunAfterHostedRide = "coop-after-hosted-ride";
    internal const string RunB = "coop-run-b";

    internal static AutomationFlow Create(CoopMainOnlineKey key, string accountId, CoopMainOnlineSettings settings, DateTime now)
    {
        var flow = new AutomationFlow
        {
            Id = key.FlowId,
            AccountId = accountId,
            Name = "联机狗粮 · 大号每日安排",
            AutoName = false,
            Enabled = settings.Enabled,
            EngineVersion = 2,
            CreatedAt = now,
        };
        var schedule = Add(Schedule, FlowNodeType.TrigSchedule, 0, 0, null,
            ("recurrence", "daily"), ("time", settings.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)),
            ("stepSeconds", settings.StepSeconds.ToString(CultureInfo.InvariantCulture)),
            ("resetAfter", settings.ResetDays.ToString(CultureInfo.InvariantCulture)), ("catchUpHours", "24"),
            ("coopJoinWhen", settings.JoinWhen.ToString()), ("singleLocalDay", "true"));
        schedule.Logic = FlowLogicOp.LD;
        var solo = settings.SoloDragon.Length == 0
            ? new CoopMainOnlineAction(CoopMainOnlineActionKind.Group, settings.SoloGroup)
            : new CoopMainOnlineAction(CoopMainOnlineActionKind.OneDragon, settings.SoloDragon);
        AddTask(Solo, solo, 0, 1, Schedule).Params["soloGroup"] = settings.SoloGroup;
        Add(SoloDone, FlowNodeType.CondBgiTaskCompleted, 0, 2, Solo, ("task", Solo));
        Add(RouteA, FlowNodeType.CondDogfoodRoute, 0, 3, SoloDone, ("expectA", "true"), ("latch", "false"));
        Add(RouteB, FlowNodeType.CondDogfoodRoute, 1, 3, SoloDone, ("expectA", "false"), ("latch", "false"));
        string before = RouteA;
        int row = 4;
        if (settings.JoinWhen == CoopMainOnlineJoinWhen.AfterTask && settings.BeforeJoin.Kind != CoopMainOnlineActionKind.None)
        {
            AddTask(BeforeJoin, settings.BeforeJoin, 0, row++, before);
            Add(BeforeJoinDone, FlowNodeType.CondBgiTaskCompleted, 0, row++, BeforeJoin, ("task", BeforeJoin));
            before = BeforeJoinDone;
        }
        else if (settings.JoinWhen == CoopMainOnlineJoinWhen.AfterLog)
        {
            Add(JoinLog, FlowNodeType.CondCoopLogAfterBulk, 0, row++, before, ("pattern", settings.JoinLogPattern), ("task", Solo));
            before = JoinLog;
        }
        Add(Join, FlowNodeType.ActCoopWaitRoomJoin, 0, row++, before, ("role", CoopMainOnlineKey.RoleReference(key.Seat, key.Binding)));
        string completionParent = Join;
        if (settings.WhileWaiting.Kind != CoopMainOnlineActionKind.None)
        {
            string waitingParent = Join;
            if (settings.SoloDragon.Length > 0 && before != BeforeJoinDone)
            {
                waitingParent = "coop-wait-parent";
                Add(waitingParent, FlowNodeType.CondBgiTaskCompleted, 0, row++, Join,
                    ("task", Solo), ("wholeDragon", "true"));
            }
            AddTask(Waiting, settings.WhileWaiting, 0, row++, waitingParent);
            completionParent = Waiting;
        }
        if (settings.AfterHostedRide.Kind != CoopMainOnlineActionKind.None)
        {
            Add(HostedRideDone, FlowNodeType.CondCoopHostFinished, 0, row++, completionParent,
                ("task", Join), ("latch", "false"));
            AddTask(RunAfterHostedRide, settings.AfterHostedRide, 0, row, HostedRideDone);
        }
        if (settings.OnRouteB.Kind != CoopMainOnlineActionKind.None)
            AddTask(RunB, settings.OnRouteB, 1, 4, RouteB);
        else Add(RunB, FlowNodeType.ActCoopFinish, 1, 4, RouteB);
        return flow;

        FlowNode Add(string id, FlowNodeType type, int column, int y, string? parent,
            params (string Key, string Value)[] parameters)
        {
            var node = new FlowNode
            {
                Id = id, Type = type, Kind = FlowNodeCatalog.Get(type)!.Kind, X = 64 + column * 320, Y = 48 + y * 112,
                Params = parameters.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            };
            flow.Nodes.Add(node);
            if (parent != null) flow.Edges.Add(new FlowEdge { From = parent, To = id });
            return node;
        }

        FlowNode AddTask(string id, CoopMainOnlineAction action, int x, int y, string parent)
        {
            bool oneDragon = action.Kind == CoopMainOnlineActionKind.OneDragon;
            return Add(id, oneDragon ? FlowNodeType.ActStartOneDragon : FlowNodeType.ActStartGroups,
                x, y, parent, (oneDragon ? "name" : "groups", action.Name),
                (FlowNodeCatalog.LaunchModeKey, FlowNodeCatalog.LaunchModeChildProcess));
        }
    }

    internal static CoopMainOnlineSettings ReadSettings(AutomationFlow? flow)
    {
        if (flow?.FindNode(Schedule) is not { } timer || !PlcSchedule.TryReadClock(PlcSchedule.ClockText(timer), out var clock))
            return CoopMainOnlineSettings.Default;
        var before = ReadAction(BeforeJoin);
        var log = flow.FindNode(JoinLog);
        var solo = flow.FindNode(Solo);
        return new(flow.Enabled, TimeOnly.FromTimeSpan(clock), timer.GetInt("stepSeconds", 0), timer.GetInt("resetAfter", 0))
        {
            SoloGroup = solo == null ? "" : SoloGroupName(solo),
            SoloDragon = solo is { Type: FlowNodeType.ActStartOneDragon } ? TaskName(solo) : "",
            JoinWhen = Enum.TryParse<CoopMainOnlineJoinWhen>(timer.Get("coopJoinWhen"), out var when)
                ? when : CoopMainOnlineJoinWhen.Immediate,
            BeforeJoin = before,
            JoinLogPattern = log?.Get("pattern") ?? "",
            WhileWaiting = ReadAction(Waiting),
            AfterHostedRide = ReadAction(RunAfterHostedRide),
            OnRouteB = ReadAction(RunB),
        };

        CoopMainOnlineAction ReadAction(string id) => flow.FindNode(id) switch
        {
            { Type: FlowNodeType.ActStartGroups } node => new(CoopMainOnlineActionKind.Group, node.Get("groups")),
            { Type: FlowNodeType.ActStartOneDragon } node => new(CoopMainOnlineActionKind.OneDragon, node.Get("name")),
            _ => CoopMainOnlineAction.None,
        };
    }

    internal static AutomationFlow Update(AutomationFlow draft, AutomationFlow? previous)
    {
        if (previous == null) return draft;
        // A regenerated definition starts a fresh round on the next occurrence. Retain the
        // last dispatched day so regeneration cannot submit today's batch twice.
        draft.RunCount = previous.RunCount;
        draft.LastRunAt = previous.LastRunAt;
        draft.LastRunAction = previous.LastRunAction;
        draft.LastRunError = previous.LastRunError;
        draft.LastRunOk = previous.LastRunOk;
        draft.LastActionResultAt = previous.LastActionResultAt;
        draft.StatDayKey = previous.StatDayKey;
        draft.TodayOkCount = previous.TodayOkCount;
        draft.TodayFailCount = previous.TodayFailCount;
        draft.Paused = previous.Paused;
        draft.PauseReason = previous.PauseReason;
        if (draft.AccountId == previous.AccountId) draft.CoopOwnedOnlineCommand = previous.CoopOwnedOnlineCommand;
        if (previous.ScheduleLastTriggeredDay.TryGetValue(Schedule, out var day))
            draft.ScheduleLastTriggeredDay[Schedule] = day;
        if (previous.ContactPulseAt.TryGetValue(Schedule, out var at))
            draft.ContactPulseAt[Schedule] = at;
        if (previous.FindNode(Schedule) is { } old && PlcSchedule.SameTiming(old, draft.FindNode(Schedule)!) &&
            previous.ScheduleFireCount.TryGetValue(Schedule, out int count))
            draft.ScheduleFireCount[Schedule] = count;
        return draft;
    }

    internal static bool IsTask(FlowNode node)
        => node.Type is FlowNodeType.ActStartGroups or FlowNodeType.ActStartOneDragon;

    internal static string TaskName(FlowNode node)
        => node.Get(node.Type == FlowNodeType.ActStartOneDragon ? "name" : "groups");

    internal static string SoloGroupName(FlowNode node)
        => node.Type == FlowNodeType.ActStartGroups ? TaskName(node) : node.Get("soloGroup");
}
