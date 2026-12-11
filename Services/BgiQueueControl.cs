using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class BgiQueueControl
{
    internal sealed record RecoveryPoint(string Type, string Name);

    internal sealed record Lease(BgiQueueDispatcher.Request Target, string Ticket, IReadOnlyList<Guid> Jobs,
        long StopVersion, bool HadTask, RecoveryPoint? Checkpoint);
    internal sealed record GroupWait(BgiQueueDispatcher.Request Target, string? ExecutionId, long StopVersion);

    private sealed class Rejected(string message, string? code = null) : Exception(message)
    {
        public string? Code { get; } = code;
    }

    internal static async Task<(BgiQueueDispatcher.Result Reply, Lease? Lease)> SubmitAsync(
        BgiQueueDispatcher.Request target, CancellationToken ct, long? idleOnlyStopVersion = null,
        Func<CancellationToken, Task<(bool Sent, string Message)>>? sendStopHotkey = null)
    {
        var accepted = new List<Guid>();
        string? ticket = null;
        bool suspendedTask = false;
        bool hadTask = false;
        bool pendingReceipt = false;
        long stopVersion = 0;
        RecoveryPoint? checkpoint = null;
        try
        {
            using var pipe = await ConnectAsync(target, ct).ConfigureAwait(false);
            var hello = await SendAsync(pipe, "ext.hello", new { clientName = "SoulLink" }, ct).ConfigureAwait(false);
            RequireEpoch(hello, target);
            if (Get(hello, "windowsSessionId").GetInt32() != target.SessionId
                || !Capability(hello, "task.queue"))
                throw new Rejected("当前 BetterGI 不支持茶包版队列");

            var epoch = new { processId = target.ProcessId, startTicksUtc = target.StartTicksUtc };
            var state = await SendAsync(pipe, "ext.task.status", null, ct).ConfigureAwait(false);
            RequireEpoch(state, target);

            var fence = await SendAsync(pipe, "ext.execution.manualStopFence", null, ct).ConfigureAwait(false);
            RequireEpoch(fence, target);
            stopVersion = Get(fence, "stopVersion").GetInt64();
            if (idleOnlyStopVersion.HasValue && idleOnlyStopVersion != stopVersion)
                throw new Rejected("BetterGI 已收到停止指令，已取消等待中的插队任务");
            string[] names = target.OneDragonName is { } dragon ? [dragon] : target.Groups;
            if (True(state, "takeoverActive"))
            {
                var switched = await TrySwitchWithHotkeyAsync(state).ConfigureAwait(false);
                if (switched != null) return (switched, null);
                state = await SendAsync(pipe, "ext.task.status", null, ct).ConfigureAwait(false);
                RequireEpoch(state, target);
            }
            if (Get(state, "queueDepth").GetInt32() + names.Length > 8)
                throw new Rejected("BetterGI 的队列空间不足，请稍等再提交");

            if (target.Mode == BgiQueueMode.Preempt)
            {
                if (!Capability(hello, "execution.targetedSuspend.v1") || !Capability(hello, "task.resume"))
                    throw new Rejected("当前 BetterGI 不支持定向插队");
                if (True(state, "hasSuspendedTaskContext"))
                    throw new Rejected("BetterGI 尚有待恢复的任务，请处理后再插队");

                var configs = await SendAsync(pipe, "ext.config.list", null, ct).ConfigureAwait(false);
                string listKey = target.OneDragonName != null ? "oneClickConfigs" : "configGroups";
                var knownNames = Get(configs, listKey).EnumerateArray().Select(n => n.GetString()).ToHashSet(StringComparer.Ordinal);
                if (names.FirstOrDefault(name => !knownNames.Contains(name)) is { } unknown)
                    throw new Rejected($"BetterGI 找不到配置「{unknown}」，未切换当前任务");

                // Refresh the identity after reading configs. Passing an idle target also reserves
                // the next slot, so an older pending entry cannot overtake this submission.
                state = await SendAsync(pipe, "ext.task.status", null, ct).ConfigureAwait(false);
                RequireEpoch(state, target);
                if (True(state, "takeoverActive"))
                {
                    var switched = await TrySwitchWithHotkeyAsync(state).ConfigureAwait(false);
                    if (switched != null) return (switched, null);
                    state = await SendAsync(pipe, "ext.task.status", null, ct).ConfigureAwait(false);
                    RequireEpoch(state, target);
                }
                if (True(state, "takeoverActive") || True(state, "hasSuspendedTaskContext"))
                    throw new Rejected("BetterGI 的接管状态刚刚改变，请刷新后再插队");
                if (idleOnlyStopVersion.HasValue && !IsIdle(state))
                    throw new Rejected("配置组结束后 BetterGI 已开始另一项任务，本次插队已取消");
                if (Get(state, "queueDepth").GetInt32() + names.Length > 8)
                    throw new Rejected("BetterGI 的队列空间不足，未切换当前任务");
                string? oldId = !idleOnlyStopVersion.HasValue && Get(state, "executionInstanceId").ValueKind == JsonValueKind.String
                    ? Get(state, "executionInstanceId").GetString() : null;
                long? revision = idleOnlyStopVersion.HasValue ? null : Get(state, "executionStateRevision").TryReadInt64();
                if (True(state, "running") && (!Guid.TryParse(oldId, out _) || revision is null or <= 0
                    || True(state, "executionStopRequested")))
                    throw new Rejected("BetterGI 正忙，无法确认可安全插队的任务身份");

                string newTicket = Guid.NewGuid().ToString("N");
                pendingReceipt = true;
                JsonElement suspended;
                try
                {
                    suspended = await SendAsync(pipe, "ext.task.suspend", new
                    {
                        takeoverTicket = newTicket, bgiEpoch = epoch, expectedStopVersion = stopVersion,
                        expectedExecutionInstanceId = oldId, expectedStateRevision = revision
                    }, ct, timeoutSeconds: 36).ConfigureAwait(false);
                }
                catch (Rejected ex) when (ex.Code == "manual_stop_cooldown"
                    && !idleOnlyStopVersion.HasValue && sendStopHotkey != null
                    && target.PreviousHotkeyJob is { } previous && previous.StopVersion == stopVersion
                    && OwnsExecution(state, previous.Handle))
                {
                    pendingReceipt = false;
                    var switched = await SwitchWithHotkeyAsync(pipe, target, hello, stopVersion, names.Single(), oldId,
                        sendStopHotkey, ct, previous.Handle).ConfigureAwait(false);
                    if (switched != null) return (switched, null);
                    throw;
                }
                pendingReceipt = false;
                ticket = newTicket;
                suspendedTask = Text(suspended, "status") == "suspended";
                if (Text(suspended, "takeoverTicket") != ticket || !True(suspended, "quiesceConfirmed"))
                    throw new Rejected("BetterGI 尚未确认当前任务退出，未提交插队任务");
                hadTask = True(state, "running");
                if (target.ResumeAfterPreempt && suspendedTask && True(suspended, "liveTask"))
                    checkpoint = ReadCheckpoint(suspended);
            }

            foreach (string name in names)
            {
                pendingReceipt = true;
                var response = await SendAsync(pipe, "ext.task.start", new
                {
                    groupName = target.OneDragonName == null ? name : null,
                    configName = target.OneDragonName != null ? name : null,
                    bgiEpoch = epoch, expectedStopVersion = stopVersion,
                    idempotencyKey = Guid.NewGuid().ToString("N"),
                    preempt = ticket != null, takeoverTicket = ticket
                }, ct).ConfigureAwait(false);
                if (!Guid.TryParse(Text(response, "taskHandle"), out Guid handle)
                    || Text(response, "status") is not ("queued" or "adopted"))
                    throw new InvalidDataException("BetterGI 未返回有效的任务回执");
                pendingReceipt = false;
                accepted.Add(handle);
            }
            string numbers = string.Join("、", accepted.Select(id => id.ToString("N")));
            string note = !target.ResumeAfterPreempt ? ""
                : checkpoint != null ? "。插队成功结束后将尝试恢复「" + checkpoint.Name + "」"
                : hadTask ? "。BetterGI 未确认可恢复的断点" : "。没有需要恢复的原任务";
            return (new(true, $"BetterGI 已接收{(ticket == null ? "排队" : "插队")}提交，任务编号 {numbers}" + note),
                ticket == null ? null : new(target, ticket, accepted, stopVersion, hadTask, checkpoint));

            Task<BgiQueueDispatcher.Result?> TrySwitchWithHotkeyAsync(JsonElement observed)
            {
                if (target.Mode != BgiQueueMode.Preempt || idleOnlyStopVersion.HasValue || sendStopHotkey == null)
                    throw new Rejected("当前 BetterGI 已有接管任务，请等待其结束");
                return SwitchWithHotkeyAsync(pipe, target, hello, stopVersion, names.Single(),
                    Text(observed, "executionInstanceId"), sendStopHotkey, ct);
            }
        }
        catch (Exception ex)
        {
            bool unknown = pendingReceipt && ex is not Rejected;
            var lease = ticket != null && !unknown && accepted.Count > 0
                ? new Lease(target, ticket, accepted, stopVersion, hadTask, checkpoint) : null;
            if (ticket != null && !unknown && accepted.Count == 0)
            {
                bool restore = suspendedTask && (!target.ResumeAfterPreempt || checkpoint != null);
                string? rollback = await TryResolveFailedTakeoverAsync(target, ticket, stopVersion, restore).ConfigureAwait(false);
                if (rollback != null)
                    return (new(false, ex.Message + "；" + rollback), null);
            }
            string prefix = accepted.Count > 0 ? $"已接收 {accepted.Count} 项。剩余任务：" : "";
            string error = unknown ? "未能确认 BetterGI 是否接收，请先检查任务状态再重试"
                : ex is OperationCanceledException ? "茶包版队列连接或查询超时" : ex.Message;
            return (new(false, prefix + error, OutcomeUnknown: unknown), lease);
        }
    }

    private static async Task<BgiQueueDispatcher.Result?> SwitchWithHotkeyAsync(NamedPipeClientStream pipe,
        BgiQueueDispatcher.Request target, JsonElement hello, long stopVersion, string taskName, string? observedExecution,
        Func<CancellationToken, Task<(bool Sent, string Message)>> sendStopHotkey, CancellationToken ct,
        Guid? ownedJob = null)
    {
        if (!Capability(hello, "execution.contract.v1") || !Capability(hello, "config.revision")
            || !Capability(hello, "execution.manualStopFence.v1"))
            throw new Rejected("BetterGI 有接管票据，但当前版本无法确认快捷键停止后的可靠启动");
        var epoch = new { processId = target.ProcessId, startTicksUtc = target.StartTicksUtc };
        string? groupName = target.OneDragonName == null ? taskName : null;
        string? configName = target.OneDragonName != null ? taskName : null;
        var config = await SendAsync(pipe, "ext.config.describe", new { groupName, configName, bgiEpoch = epoch }, ct).ConfigureAwait(false);
        RequireEpoch(config, target);
        string? revision = Text(config, "configRevision");
        if (string.IsNullOrWhiteSpace(revision))
            throw new Rejected("未确认新任务的配置版本，未发送停止快捷键");

        var state = await SendAsync(pipe, "ext.task.status", null, ct).ConfigureAwait(false);
        RequireEpoch(state, target);
        if (ownedJob.HasValue ? !OwnsExecution(state, ownedJob.Value) || True(state, "takeoverActive")
            : !True(state, "takeoverActive")) return null;
        var fence = await SendAsync(pipe, "ext.execution.manualStopFence", null, ct).ConfigureAwait(false);
        RequireEpoch(fence, target);
        if (Get(fence, "stopVersion").TryReadInt64() != stopVersion
            || Text(state, "executionInstanceId") != observedExecution)
            throw new Rejected("BetterGI 的执行状态已变化，未发送停止快捷键");

        var stop = await sendStopHotkey(ct).ConfigureAwait(false);
        if (!stop.Sent) return new(false, stop.Message);
        long confirmedStopVersion = stopVersion + 1;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            while (true)
            {
                fence = await SendAsync(pipe, "ext.execution.manualStopFence", null, wait.Token).ConfigureAwait(false);
                RequireEpoch(fence, target);
                long? current = Get(fence, "stopVersion").TryReadInt64();
                if (current == null || current > confirmedStopVersion)
                    return new(false, "BetterGI 又收到停止指令，已取消本次启动");
                state = await SendAsync(pipe, "ext.task.status", null, wait.Token).ConfigureAwait(false);
                RequireEpoch(state, target);
                if (current == confirmedStopVersion && !True(state, "takeoverActive")
                    && !True(state, "hasSuspendedTaskContext") && IsIdle(state)) break;
                await Task.Delay(TimeSpan.FromMilliseconds(200), wait.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return new(false, "已发送停止快捷键，但 BetterGI 未确认旧任务退出，未提交新任务");
        }

        try
        {
            var reply = await SendAsync(pipe, "ext.task.start", new
            {
                executionContractVersion = 1, expectedStopVersion = confirmedStopVersion,
                idempotencyKey = Guid.NewGuid().ToString("N"), expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(15),
                bgiEpoch = epoch, workflowRunId = Guid.NewGuid(), nodeId = "launch", iteration = 0,
                groupName, configName, expectedConfigRevision = revision
            }, ct).ConfigureAwait(false);
            if (!Guid.TryParse(Text(reply, "taskHandle"), out var handle) || Text(reply, "status") is not ("queued" or "adopted"))
                throw new InvalidDataException("BetterGI 未返回有效的任务回执");
            string note = target.ResumeAfterPreempt ? "。快捷键已结束原任务，本次没有可恢复断点" : "";
            return new(true, $"BetterGI 已确认旧任务停止，已接收新任务 {handle:N}{note}",
                StartedByHotkey: new(handle, confirmedStopVersion));
        }
        catch (Rejected ex) { return new(false, "旧任务已停止，新任务未启动：" + ex.Message); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or JsonException)
        {
            return new(false, "旧任务已停止，未确认 BetterGI 是否接收新任务，请先查看任务状态", OutcomeUnknown: true);
        }
    }

    private static bool OwnsExecution(JsonElement state, Guid handle)
    {
        if (!True(state, "running") || True(state, "executionStopRequested")) return false;
        if (Guid.TryParse(Text(state, "executionJobId"), out var job)) return job == handle;
        return Guid.TryParse(Text(state, "currentTaskHandle"), out var task) && task == handle;
    }

    internal static async Task<(BgiQueueDispatcher.Result Reply, GroupWait? Wait)> PrepareAfterGroupAsync(
        BgiQueueDispatcher.Request target, CancellationToken ct)
    {
        try
        {
            using var pipe = await ConnectAsync(target, ct).ConfigureAwait(false);
            var hello = await SendAsync(pipe, "ext.hello", new { clientName = "SoulLink" }, ct).ConfigureAwait(false);
            RequireEpoch(hello, target);
            if (Get(hello, "windowsSessionId").TryReadInt64() != target.SessionId || !Capability(hello, "task.queue")
                || !Capability(hello, "execution.targetedSuspend.v1") || !Capability(hello, "task.resume"))
                throw new Rejected("当前 BetterGI 不支持等待配置组完成后插队");

            string name = target.OneDragonName ?? target.Groups.Single();
            var configs = await SendAsync(pipe, "ext.config.list", null, ct).ConfigureAwait(false);
            if (!Get(configs, target.OneDragonName == null ? "configGroups" : "oneClickConfigs").EnumerateArray()
                .Any(entry => entry.GetString() == name))
                throw new Rejected($"BetterGI 找不到配置「{name}」");

            var fence = await SendAsync(pipe, "ext.execution.manualStopFence", null, ct).ConfigureAwait(false);
            RequireEpoch(fence, target);
            var state = await SendAsync(pipe, "ext.task.status", null, ct).ConfigureAwait(false);
            RequireEpoch(state, target);
            if (True(state, "takeoverActive") || True(state, "hasSuspendedTaskContext"))
                throw new Rejected("BetterGI 还有正在进行的接管或待恢复任务，本次插队未提交");
            string? executionId = null;
            if (!IsIdle(state))
            {
                if (!string.Equals(Text(state, "executionKind"), "Group", StringComparison.OrdinalIgnoreCase))
                    throw new Rejected("等待配置组完成后插队只适用于正在运行的独立配置组。当前茶包版不提供一条龙内部的组间插入点，请选择打断立即执行或排队。");
                executionId = Text(state, "executionInstanceId");
                if (!Guid.TryParse(executionId, out _) || True(state, "executionStopRequested"))
                    throw new Rejected("无法确认当前配置组的运行身份，本次插队未提交");
            }
            var wait = new GroupWait(target, executionId, Get(fence, "stopVersion").GetInt64());
            return (new(true, executionId == null ? "BetterGI 空闲，正在提交插队任务" : "已开始等待当前配置组结束，结束后将尝试优先提交"), wait);
        }
        catch (Exception ex) when (ex is Rejected or IOException or OperationCanceledException or InvalidOperationException
            or ArgumentException or JsonException or System.ComponentModel.Win32Exception)
        {
            return (new(false, ex is OperationCanceledException ? "等待配置组前的状态查询超时" : ex.Message), null);
        }
    }

    internal static async Task<(BgiQueueDispatcher.Result Reply, Lease? Lease)> SubmitAfterGroupAsync(GroupWait wait, Process host)
    {
        try
        {
            if (wait.ExecutionId != null)
            {
                using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var pipe = await ConnectAsync(wait.Target, connect.Token).ConfigureAwait(false);
                var epoch = new { processId = wait.Target.ProcessId, startTicksUtc = wait.Target.StartTicksUtc };
                while (!host.HasExited)
                {
                    var fence = await SendAsync(pipe, "ext.execution.manualStopFence", null, default).ConfigureAwait(false);
                    RequireEpoch(fence, wait.Target);
                    if (Get(fence, "stopVersion").TryReadInt64() != wait.StopVersion)
                        return (new(false, "收到 BetterGI 停止指令，已取消等待中的插队任务"), null);
                    var state = await SendAsync(pipe, "ext.task.status", new
                    {
                        executionInstanceId = wait.ExecutionId, bgiEpoch = epoch
                    }, default).ConfigureAwait(false);
                    RequireEpoch(state, wait.Target);
                    if (True(state, "executionExitConfirmed"))
                    {
                        if (True(state, "executionExitStopRequested") ||
                            !Guid.TryParse(Text(state, "executionExitQueryInstanceId"), out var receipt) || receipt != Guid.Parse(wait.ExecutionId))
                            return (new(false, "没有收到当前配置组的自然结束回执，本次插队已取消"), null);
                        if (!IsIdle(state))
                            return (new(false, "当前配置组结束后已启动另一项任务，本次插队已取消"), null);
                        break;
                    }
                    if (Text(state, "executionExitReason") != "not_exited")
                        return (new(false, "当前配置组已经改变或无法确认退出，本次插队已取消"), null);
                    await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
            }
            if (host.HasExited) return (new(false, "SoulLink 已退出，已取消等待中的插队任务"), null);
            return await SubmitAsync(wait.Target with { Mode = BgiQueueMode.Preempt, ResumeAfterPreempt = false }, default,
                idleOnlyStopVersion: wait.StopVersion).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Rejected or IOException or OperationCanceledException or InvalidOperationException
            or ArgumentException or JsonException or System.ComponentModel.Win32Exception)
        {
            return (new(false, "未能完成等待配置组后的插队：" + ex.Message), null);
        }
    }

    private static bool IsIdle(JsonElement state)
        => True(state, "executionIdle") && Get(state, "running").ValueKind == JsonValueKind.False;

    private static RecoveryPoint? ReadCheckpoint(JsonElement suspended)
    {
        var snapshot = Get(suspended, "recoverySnapshot");
        string? name = Text(suspended, "groupName");
        string? type = Text(suspended, "taskType");
        if (string.IsNullOrWhiteSpace(name) || type is not ("group" or "onedragon")
            || !string.IsNullOrWhiteSpace(Text(suspended, "recoveryWarning"))
            || !string.IsNullOrWhiteSpace(Text(suspended, "nodeId"))
            || RecoveryField(snapshot, "managedByWorkflow").ValueKind != JsonValueKind.False)
            return null;
        bool hasPosition = type == "group"
            ? Get(suspended, "taskIndex").TryReadInt64() is >= 0
            : RecoveryField(snapshot, "oneDragonTaskId") is { ValueKind: JsonValueKind.String } id
                && !string.IsNullOrWhiteSpace(id.GetString());
        return hasPosition ? new RecoveryPoint(type, name) : null;
    }

    private static JsonElement RecoveryField(JsonElement snapshot, string name)
    {
        var value = Get(snapshot, name);
        return value.ValueKind == JsonValueKind.Undefined
            ? Get(snapshot, char.ToUpperInvariant(name[0]) + name[1..]) : value;
    }

    internal static async Task<BgiQueueDispatcher.Result> ReleaseAfterAsync(Lease lease, Process host)
    {
        try
        {
            using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var pipe = await ConnectAsync(lease.Target, connect.Token).ConfigureAwait(false);
            var jobs = lease.Jobs.ToList();
            bool allSucceeded = true;
            while (!host.HasExited)
            {
                var state = await SendAsync(pipe, "ext.task.status", new { takeoverTicket = lease.Ticket }, default).ConfigureAwait(false);
                RequireEpoch(state, lease.Target);
                if (!True(state, "takeoverActive"))
                    return new(false, "BetterGI 已结束本次接管，原任务未自动恢复");
                for (int i = jobs.Count - 1; i >= 0; i--)
                {
                    var job = await SendAsync(pipe, "ext.task.queueStatus", new { taskHandle = jobs[i] }, default).ConfigureAwait(false);
                    string? status = Text(job, "status");
                    if (status is not ("completed" or "failed" or "queueCancelled" or "not_found")) continue;
                    RequireEpoch(job, lease.Target);
                    bool matched = Guid.TryParse(Text(job, "taskHandle"), out Guid handle) && handle == jobs[i];
                    allSucceeded &= matched && status == "completed" && Get(job, "cancelled").ValueKind == JsonValueKind.False;
                    jobs.RemoveAt(i);
                }
                if (jobs.Count == 0 && True(state, "executionIdle"))
                {
                    if (host.HasExited) break;
                    return await FinishTakeoverAsync(pipe, lease, state, allSucceeded).ConfigureAwait(false);
                }
                await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            }
            return new(false, "SoulLink 已退出，未继续恢复原任务");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or Rejected
            or JsonException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            string message = ex is OperationCanceledException
                ? "未能确认 BetterGI 的恢复回执，请先检查运行状态"
                : "未确认原任务恢复：" + ex.Message;
            Trace.TraceWarning(message);
            return new(false, message);
        }
    }

    private static async Task<BgiQueueDispatcher.Result> FinishTakeoverAsync(NamedPipeClientStream pipe,
        Lease lease, JsonElement state, bool allSucceeded)
    {
        var fence = await SendAsync(pipe, "ext.execution.manualStopFence", null, default).ConfigureAwait(false);
        RequireEpoch(fence, lease.Target);
        if (Get(fence, "stopVersion").TryReadInt64() != lease.StopVersion)
            return new(false, "BetterGI 已收到停止指令，原任务未恢复");

        var checkpoint = lease.Checkpoint;
        bool resume = lease.Target.ResumeAfterPreempt && allSucceeded && checkpoint != null;
        if (resume && (!True(state, "hasSuspendedTaskContext")
            || Text(state, "suspendedTakeoverTicket") != lease.Ticket
            || Text(state, "suspendedTaskType") != checkpoint!.Type
            || Text(state, "suspendedTaskName") != checkpoint.Name))
        {
            return new(false, "BetterGI 中保存的断点已改变，原任务未恢复");
        }

        var result = await SendAsync(pipe, "ext.task.resume", new
        {
            takeoverTicket = lease.Ticket,
            bgiEpoch = new { processId = lease.Target.ProcessId, startTicksUtc = lease.Target.StartTicksUtc },
            expectedStopVersion = lease.StopVersion,
            cancel = !resume
        }, default, timeoutSeconds: resume ? 35 : 5).ConfigureAwait(false);
        if (resume)
        {
            return Text(result, "status") switch
            {
                "resumed" => new(true, $"BetterGI 已恢复「{checkpoint!.Name}」"),
                "queued" => new(true, $"BetterGI 已接收「{checkpoint!.Name}」的恢复请求"),
                _ => new(false, "BetterGI 未确认原任务恢复")
            };
        }
        if (!lease.Target.ResumeAfterPreempt) return new(true, "BetterGI 已释放插队接管");
        if (!allSucceeded) return new(false, "插队任务未成功完成，原任务未自动恢复");
        return lease.HadTask ? new(false, "BetterGI 没有确认可恢复的断点")
            : new(true, "插队前没有运行中的任务");
    }

    private static async Task<string?> TryResolveFailedTakeoverAsync(BgiQueueDispatcher.Request target, string ticket,
        long stopVersion, bool restore)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var pipe = await ConnectAsync(target, timeout.Token).ConfigureAwait(false);
            var result = await SendAsync(pipe, "ext.task.resume", new
            {
                takeoverTicket = ticket,
                bgiEpoch = new { processId = target.ProcessId, startTicksUtc = target.StartTicksUtc },
                expectedStopVersion = stopVersion,
                cancel = !restore
            },
                timeout.Token).ConfigureAwait(false);
            return Text(result, "status") is "resumed" or "queued" ? "原任务已提交恢复" : null;
        }
        catch (Exception)
        {
            return "未确认原任务恢复，请查看 BetterGI 当前状态";
        }
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(BgiQueueDispatcher.Request target, CancellationToken ct)
    {
        using var process = Process.GetProcessById(target.ProcessId);
        _ = process.SafeHandle;
        if (!BgiQueueDispatcher.Matches(process, target))
            throw new Rejected("BetterGI 进程已改变，无法继续");
        string directory = Path.GetDirectoryName(target.ExePath)!;
        string root = RootPipe(target.OwnerSid, directory);
        foreach (string name in new[] { $"{root}.session-{target.SessionId}", root })
        {
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(950, ct).ConfigureAwait(false);
                if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != target.ProcessId)
                    throw new Rejected("命名管道与目标 BetterGI 进程不匹配");
                return pipe;
            }
            catch (TimeoutException) { pipe.Dispose(); }
            catch { pipe.Dispose(); throw; }
        }
        throw new Rejected("没有找到茶包版 BetterGI 任务管道");
    }

    internal static string RootPipe(string sid, string directory)
    {
        string prefix = "BetterGI.v2.user-" + sid;
        string marker = Path.Combine(directory, "mistletoe-package.json");
        if (!File.Exists(marker)) return prefix + ".root";
        using var stream = File.OpenRead(marker);
        if (stream.Length > 8192) throw new InvalidDataException("BetterGI 安装标记大小异常");
        using var doc = JsonDocument.Parse(stream);
        var data = doc.RootElement;
        if (Text(data, "schema") != "mistletoe.local-package" || Get(data, "schemaVersion").GetInt32() != 1
            || !True(data, "ipcIsolation")) throw new InvalidDataException("BetterGI 安装标记格式无效");
        string path = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))).ToLowerInvariant();
        return prefix + ".install-" + hash[..16] + ".root";
    }

    private static async Task<JsonElement> SendAsync(NamedPipeClientStream pipe, string operation, object? data,
        CancellationToken ct, int timeoutSeconds = 5)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        Guid id = Guid.NewGuid();
        await BgiQueuePipe.WriteAsync(pipe, new { version = 2, requestId = id, operation, data }, deadline.Token)
            .ConfigureAwait(false);
        var reply = await BgiQueuePipe.ReadAsync<JsonElement>(pipe, deadline.Token).ConfigureAwait(false);
        if (Text(reply, "operation") != "response" || !Guid.TryParse(Text(reply, "requestId"), out Guid received) || received != id)
            throw new InvalidDataException("BetterGI 返回了不匹配的请求回执");
        var success = Get(reply, "success").ValueKind;
        if (success is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("BetterGI 返回了缺少结果标记的请求回执");
        if (success == JsonValueKind.False)
            throw new Rejected(Text(reply, "errorMessage") ?? Text(reply, "errorCode") ?? "BetterGI 拒绝了请求",
                Text(reply, "errorCode"));
        return Get(reply, "data");
    }

    private static void RequireEpoch(JsonElement response, BgiQueueDispatcher.Request target)
    {
        var epoch = Get(response, "bgiEpoch");
        if (Get(epoch, "processId").TryReadInt64() != target.ProcessId
            || Get(epoch, "startTicksUtc").TryReadInt64() != target.StartTicksUtc)
            throw new Rejected("BetterGI 返回的进程身份未通过校验");
    }

    private static bool Capability(JsonElement hello, string name) => True(Get(hello, "capabilities"), name);
    private static JsonElement Get(JsonElement data, string key)
        => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) ? value : default;
    private static bool True(JsonElement data, string key) => Get(data, key).ValueKind == JsonValueKind.True;
    private static string? Text(JsonElement data, string key)
        => Get(data, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static long? TryReadInt64(this JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : null;
}
