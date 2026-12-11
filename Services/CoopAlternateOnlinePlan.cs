using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Views;

namespace SoulLink.Services;

internal static class CoopAlternateOnlinePlan
{
    private const string Prefix = "coop-alt-online-";
    private const string Schedule = "coop-alt-schedule";
    internal const string Join = "coop-alt-join";

    internal static string Id(CoopSelection selection) =>
        $"{Prefix}{selection.Account:N}-{selection.EntitlementGeneration:N}-{selection.Room:N}-{selection.Seat:N}";

    internal static bool IsGenerated(AutomationFlow flow) => flow.Id.StartsWith(Prefix, StringComparison.Ordinal);

    internal static AutomationFlow? Find(CoopSelection selection) =>
        FlowRunner.SnapshotScheduleFlows(App.Config, []).SingleOrDefault(flow => flow.Id == Id(selection));

    internal sealed record LegacySchedule(CoopAlternateScheduleSettings Settings, Guid Command, DateTime? AttemptedAt);

    internal static LegacySchedule? ReadLegacy(CoopSelection selection, string accountId)
    {
        if (Find(selection) is not { } flow || flow.AccountId != accountId || Read(flow) is not { } settings)
            return null;
        var run = flow.RunningActions.GetValueOrDefault(Join) ?? flow.ActionResults.GetValueOrDefault(Join);
        return new(settings, run == null ? Guid.Empty : CoopMainOnlineRuntime.StableCommand(flow, flow.FindNode(Join)!, run.At), run?.At);
    }

    internal static CoopAlternateScheduleSettings? Read(AutomationFlow? flow)
    {
        if (flow?.FindNode(Schedule) is not { Type: FlowNodeType.TrigSchedule } timer ||
            flow.FindNode(Join) is not { Type: FlowNodeType.ActCoopWaitRoomJoin } join ||
            !PlcSchedule.TryReadClock(PlcSchedule.ClockText(timer), out var clock)) return null;
        TimeOnly? cutoff = PlcSchedule.TryReadClock(join.Get("coopCutoff"), out var end) ? TimeOnly.FromTimeSpan(end) : null;
        var settings = new CoopAlternateScheduleSettings(flow.Enabled && !flow.Paused, TimeOnly.FromTimeSpan(clock), join.GetBool("coopRequeue", false),
            cutoff, join.GetInt("coopIdleMinutes", 0), join.GetBool("coopCloseGame", false), join.GetBool("coopLogoff", false),
            join.GetBool("coopCloseBgiOnAdmission", false));
        return settings.IsValid ? settings : null;
    }

    internal static void StartNextRound(AutomationFlow flow, DateTime now, DateTime? previousScan)
    {
        var previous = flow.RunningActions.GetValueOrDefault(Join) ?? flow.ActionResults.GetValueOrDefault(Join);
        if (previous == null || flow.FindNode(Schedule) is not { } timer ||
            PlcSchedule.Sample(flow, timer, now, previousScan).TriggerAt is not { } due || due <= previous.At) return;
        // The native journal keeps the prior request. The new occurrence checks that state before dispatching.
        flow.RunningActions.Remove(Join);
        FlowRunLifecycle.StartRun(flow, now);
    }
}
