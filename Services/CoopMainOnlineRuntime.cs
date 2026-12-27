using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Views;

namespace SoulLink.Services;

internal static partial class CoopMainOnlineRuntime
{
    private static readonly Lock Gate = new();
    private static Run? _current;
    internal static bool Available => Volatile.Read(ref _current) != null && !ScheduleRunnerHost.IsShuttingDown;

    private sealed class Run(ICoopWaitRoomAccess access)
    {
        internal readonly ICoopWaitRoomAccess Access = access;
        internal readonly CancellationTokenSource Lifetime = CancellationTokenSource.CreateLinkedTokenSource(ScheduleRunnerHost.ShutdownCts.Token);
        internal int Pending;
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static void Start(ICoopWaitRoomAccess access)
    {
        lock (Gate)
            if (_current == null && !ScheduleRunnerHost.IsShuttingDown) Volatile.Write(ref _current, new Run(access));
    }

    internal static async Task StopAsync()
    {
        Run? run;
        lock (Gate)
        {
            run = _current;
            Volatile.Write(ref _current, null);
            if (run is { Pending: 0 }) run.Stopped.TrySetResult();
        }
        if (run == null) return;
        await run.Lifetime.CancelAsync().ConfigureAwait(false);
        await run.Stopped.Task.ConfigureAwait(false);
        run.Lifetime.Dispose();
    }

    internal static AutomationFlow? FindFlow(CoopMainOnlineKey key) =>
        FlowRunner.SnapshotScheduleFlows(App.Config, []).SingleOrDefault(flow => flow.Id == key.FlowId);

    internal static bool HasUnconfirmedActions(CoopMainOnlineKey key, string accountId)
    {
        if (!key.IsValid || string.IsNullOrEmpty(accountId)) return false;
        bool pending = false;
        return FlowRunner.TryEditIdleFlow(key.FlowId, () =>
        {
            if (FindFlow(key) is { } flow && flow.AccountId == accountId)
                pending = flow.RunningActions.Values.Any(result => result.IsUnconfirmed);
        }) && pending;
    }

    internal static CoopMainOnlineSettings Settings(CoopMainOnlineKey key, string accountId, string defaultGroup)
        => FindFlow(key) is { } flow && flow.AccountId == accountId
            ? CoopMainOnlinePlan.ReadSettings(flow) : ReadLegacyTiming(key) with { SoloGroup = defaultGroup };

    private static CoopMainOnlineSettings ReadLegacyTiming(CoopMainOnlineKey key)
    {
        var defaults = CoopMainOnlineSettings.Default;
        try
        {
            string path = Path.Combine(AppIdentity.DataDir, "coop-wait-room", "main-online.json");
            using var file = File.OpenRead(path);
            if (file.Length > 1024 * 1024) return defaults;
            using var document = JsonDocument.Parse(file);
            foreach (var row in document.RootElement.EnumerateArray())
            {
                if (row.GetProperty("Key").Deserialize<CoopMainOnlineKey>() != key) continue;
                var saved = row.GetProperty("Settings").Deserialize<CoopMainOnlineSettings>();
                if (saved is { IsValid: true }) return defaults with
                {
                    Time = saved.Time,
                    StepSeconds = saved.StepSeconds,
                    ResetDays = saved.ResetDays,
                };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException) { }
        return defaults;
    }

    internal static (DateTime? NextAt, long NextDelaySeconds, bool HasDelay, bool Enabled)? ReadSchedule(CoopMainOnlineKey key)
    {
        (DateTime?, long, bool, bool)? result = null;
        FlowRunner.TryEditIdleFlow(key.FlowId, () =>
        {
            if (FindFlow(key) is not { } flow || flow.FindNode(CoopMainOnlinePlan.Schedule) is not { } timer) return;
            var now = DateTime.Now;
            int count = flow.ScheduleFireCount.GetValueOrDefault(timer.Id);
            int reset = timer.GetInt("resetAfter", 0);
            long seconds = (long)(reset > 0 ? count % reset : count) * timer.GetInt("stepSeconds", 0);
            bool enabled = flow.Enabled && !flow.Paused;
            result = (enabled ? PlcSchedule.Next(flow, timer, now)?.At : null, seconds, count > 0, enabled);
        });
        return result;
    }

    internal static AutomationFlow? RecoverySource(CoopMainOnlineKey key, string accountId) =>
        FlowRunner.SnapshotScheduleFlows(App.Config, []).Where(f => CoopPlanRecovery.Candidate(f, key, accountId))
            .Take(2).ToArray() is [var source] ? source : null;

    internal static CoopMainOnlineSettings? RecoveryPreview(AutomationFlow source, CoopMainOnlineKey key, string accountId)
    {
        CoopMainOnlineSettings? preview = null;
        FlowRunner.TryEditIdleFlow(source.Id, () =>
        {
            if (CoopPlanRecovery.Split(source, key, accountId, DateTime.Now) is { } split)
                preview = CoopMainOnlinePlan.ReadSettings(split.Plan) with { Enabled = source.Enabled && !source.Paused };
        });
        return preview;
    }

    internal static Task RecoverAsync(CoopMainOnlineKey key, string accountId, AutomationFlow source) => Task.Run(() =>
    {
        var cfg = App.Config;
        if (!FlowRunner.TryEditIdleFlows([source.Id, key.FlowId], () =>
        {
            if (!ReferenceEquals(cfg, App.Config) || !ReferenceEquals(source, RecoverySource(key, accountId)) ||
                FindFlow(key) != null || CoopPlanRecovery.Split(source, key, accountId, DateTime.Now) is not { } split)
                throw new InvalidOperationException("旧流程已变化、存在待确认动作或分支无法独立拆分，请先检查原流程。");
            if (!TryTarget(Volatile.Read(ref _current), key, accountId, SoloGroup(split.Plan), out _, out _))
                throw new InvalidOperationException("当前角色或会话绑定不可用，请重新检查。");
            var report = FlowValidator.Validate(split.Plan, cfg);
            if (report.HasError) throw new InvalidOperationException(report.ToText());
            if (split.Remainder is { } rest && FlowValidator.ValidateStructure(rest) is { HasError: true } invalid)
                throw new InvalidOperationException(invalid.ToText());
            int index = cfg.Automations.IndexOf(source);
            cfg.Automations[index] = split.Remainder ?? split.Plan;
            if (split.Remainder != null) cfg.Automations.Add(split.Plan);
            try { ConfigStore.SaveConfirmed(cfg); }
            catch
            {
                if (split.Remainder != null) cfg.Automations.Remove(split.Plan);
                cfg.Automations[index] = source;
                throw;
            }
        })) throw new InvalidOperationException("流程正在执行，请稍后再修复。");
    });

    internal static Task<AutomationFlow> GenerateAsync(CoopMainOnlineKey key, string accountId, CoopMainOnlineSettings settings)
        => Task.Run(() =>
        {
            var cfg = App.Config;
            if (!settings.IsValid) throw new InvalidOperationException("请核对单人批发、排程动作及定时时间。");
            if (!TryTarget(Volatile.Read(ref _current), key, accountId, settings.SoloGroup, out _, out var account))
                throw new InvalidOperationException("当前大号角色或 Windows 会话已变更。");
            var groups = CoopRideLaunch.ConfigGroups(account);
            var dragons = BgiDataCenter.ListConfigs(account.UserName, "OneDragon");
            if (!groups.Contains(settings.SoloGroup, StringComparer.Ordinal)
                || (settings.SoloDragon.Length > 0 && !dragons.Contains(settings.SoloDragon, StringComparer.Ordinal))
                || !Known(settings.WhileWaiting) || !Known(settings.AfterHostedRide) ||
                   !Known(settings.OnHostedRideFailure) || !Known(settings.OnRouteB)
                || (settings.JoinWhen == CoopMainOnlineJoinWhen.AfterTask && !Known(settings.BeforeJoin)))
                throw new InvalidOperationException("所选配置组或一条龙已变更，请重新选择。");
            var now = DateTime.Now;
            var draft = CoopMainOnlinePlan.Create(key, accountId, settings, now);
            var validation = FlowValidator.Validate(draft, cfg);
            if (validation.HasError) throw new InvalidOperationException(validation.ToText());
            AutomationFlow? saved = null;
            if (!FlowRunner.TryEditIdleFlow(draft.Id, () =>
            {
                if (!ReferenceEquals(cfg, App.Config) ||
                    !TryTarget(Volatile.Read(ref _current), key, accountId, settings.SoloGroup, out _, out var current) ||
                    !ReferenceEquals(current, account))
                    throw new InvalidOperationException("角色或配置发生变化，请重新打开计划。");
                if (!CoopRideLaunch.TryReadSoloGroup(BgiPathResolver.GetPath(current.UserName), settings.SoloGroup,
                    out _, out _, out _))
                    throw new InvalidOperationException("无法读取当前会话的单机配置组，请重新选择。");
                var previous = FindFlow(key);
                if (previous != null && FlowEdits.DefinitionOf(draft) == FlowEdits.DefinitionOf(previous))
                {
                    saved = previous;
                    return;
                }
                saved = PendingClockEdit(draft, previous) ?? CoopMainOnlinePlan.Update(draft, previous);
                if (previous?.CoopSoloRetry is { } retry)
                    saved.CoopSoloRetry = retry.Edit(previous, saved, DateTime.Now);
                Persist(cfg, previous, saved);
            })) throw new InvalidOperationException("该自动化正在执行，请稍后再保存。");
            return saved!;

            bool Known(CoopMainOnlineAction action) => action.Kind switch
            {
                CoopMainOnlineActionKind.Group => groups.Contains(action.Name, StringComparer.Ordinal),
                CoopMainOnlineActionKind.OneDragon => dragons.Contains(action.Name, StringComparer.Ordinal),
                _ => true,
            };
        });

    // Called inside the same idle-flow lock and binding checks as regeneration. Rebuilding
    // the graph or resetting its path would lose evidence needed to resolve the previous run.
    private static AutomationFlow? PendingClockEdit(AutomationFlow draft, AutomationFlow? previous)
    {
        const string id = CoopMainOnlinePlan.Schedule;
        if (previous == null || previous.Id != draft.Id || previous.AccountId != draft.AccountId ||
            previous.EngineVersion != draft.EngineVersion ||
            !previous.RunningActions.Values.Any(result => result.IsUnconfirmed) ||
            previous.FindNode(id) is not { Type: FlowNodeType.TrigSchedule } old ||
            draft.FindNode(id) is not { } requested || !old.GetBool("singleLocalDay", false) ||
            !PlcSchedule.TryReadClock(PlcSchedule.ClockText(old), out var before) ||
            !PlcSchedule.TryReadClock(PlcSchedule.ClockText(requested), out var after) || before == after)
            return null;

        var candidate = FlowEdits.DraftOf(previous);
        // DraftOf also normalizes legacy wiring. Never admit that as a clock-only change.
        if (FlowEdits.DefinitionOf(candidate) != FlowEdits.DefinitionOf(previous)) return null;
        var timer = candidate.FindNode(id)!;
        timer.Set("time", requested.Get("time"));
        if (FlowEdits.DefinitionOf(candidate) != FlowEdits.DefinitionOf(draft)) return null;

        var saved = previous.CopyCurrentState();
        saved.Nodes = [.. previous.Nodes];
        saved.Nodes[previous.Nodes.IndexOf(old)] = timer;
        // Match the editor's timing reset, retaining the single-local-day deduplication
        // markers and every pending receipt, action result and in-flight branch.
        saved.ScheduleFireCount = new(previous.ScheduleFireCount, StringComparer.OrdinalIgnoreCase);
        saved.ScheduleCycleDay = new(previous.ScheduleCycleDay, StringComparer.OrdinalIgnoreCase);
        saved.ScheduleFireCount.Remove(id);
        saved.ScheduleCycleDay.Remove(id);
        saved.ResetScheduleScan();
        return saved;
    }

    internal static Task<bool> ClearDelayAsync(CoopMainOnlineKey key) => Task.Run(() =>
    {
        bool cleared = false;
        if (!FlowRunner.TryEditIdleFlow(key.FlowId, () =>
        {
            if (FindFlow(key) is not { } flow || !flow.ScheduleFireCount.ContainsKey(CoopMainOnlinePlan.Schedule)) return;
            var saved = flow.CopyCurrentState();
            saved.ScheduleFireCount = new(flow.ScheduleFireCount, StringComparer.OrdinalIgnoreCase);
            saved.ScheduleFireCount.Remove(CoopMainOnlinePlan.Schedule);
            saved.ResetScheduleScan();
            Persist(App.Config, flow, saved);
            cleared = true;
        })) throw new InvalidOperationException("该自动化正在执行，请稍后再清空延后。");
        return cleared;
    });

    private static void Persist(AppConfig cfg, AutomationFlow? previous, AutomationFlow saved)
    {
        Replace(cfg, previous, saved);
        try { ConfigStore.SaveConfirmed(cfg); }
        catch
        {
            if (previous == null) cfg.Automations.Remove(saved);
            else Replace(cfg, saved, previous);
            throw;
        }
    }

    private static void Replace(AppConfig cfg, AutomationFlow? previous, AutomationFlow next)
    {
        if (previous == null) cfg.Automations.Add(next);
        else cfg.Automations[cfg.Automations.IndexOf(previous)] = next;
    }
}
