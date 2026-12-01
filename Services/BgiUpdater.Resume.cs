using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

public static partial class BgiUpdater
{
    private sealed record UpdateExecution(bool OneDragon, string Name, string? CurrentStep, string Identity, bool FromLog);

    private sealed record UpdateTask(BgiEditorRuntime.Target Target, UpdateExecution Execution,
        BgiDragonContinuation? Continuation, bool Specified = false)
    {
        internal string Label => (Execution.OneDragon ? "一条龙" : "配置组") + "「" + Execution.Name + "」";
    }

    private static async Task<(UpdateExecution? Task, string? Note)> ReadUpdateExecutionAsync(
        BgiEditorRuntime.Target target, int processId, long started, CancellationToken ct)
    {
        var runtime = await BgiRuntimeStatus.ReadAsync(processId, target.SessionId, started, ct)
            .ConfigureAwait(false);
        if (runtime != null)
        {
            if (!runtime.Running) return (null, "实时状态为空闲，更新后无需恢复任务");
            if (runtime is not { ExecutionIdentityAvailable: true, ExecutionStopRequested: not true, TaskPaused: false,
                                 ExecutionName: { } name, ExecutionInstanceId: { Length: > 0 } instance }
                || !BgiEditorRuntime.SafeName(name)
                || !(runtime.IsOneDragon || BgiEditorRuntime.Equal(runtime.ExecutionKind, "Group")))
                return (null, "实时状态未确认有可恢复的配置组或一条龙，更新后跳过任务恢复");
            string? step = runtime.IsOneDragon ? runtime.GroupName : runtime.CurrentScriptRouteName;
            return (new UpdateExecution(runtime.IsOneDragon, name, step, instance, FromLog: false), null);
        }

        ct.ThrowIfCancellationRequested();
        string? productVersion = FileVersionInfo.GetVersionInfo(target.Exe).ProductVersion;
        if (productVersion?.Contains("+lcb", StringComparison.OrdinalIgnoreCase) == true
            || File.Exists(Path.Combine(Path.GetDirectoryName(target.Exe)!, "mistletoe-package.json")))
            return (null, "当前茶包版的实时状态不可用，更新后跳过任务恢复");

        var log = await Task.Run(() => BgiDataCenter.ResolvePublicActiveTask(target.Exe, processId,
            new DateTime(started, DateTimeKind.Utc)), ct).ConfigureAwait(false);
        return log == null || !BgiEditorRuntime.SafeName(log.Name) || string.IsNullOrWhiteSpace(log.Identity)
            || log.Kind is not (BgiActiveTaskKind.Group or BgiActiveTaskKind.OneDragon)
            ? (null, "未从本次 BGI 进程的运行日志确认可恢复任务，更新后跳过任务恢复")
            : (new UpdateExecution(log.Kind == BgiActiveTaskKind.OneDragon, log.Name, log.CurrentStep,
                log.Identity, FromLog: true), null);
    }

    private static async Task<UpdateTask?> PrepareUpdateTaskAsync(Target update, Action<string> log,
        CancellationToken ct)
    {
        string prefix = "│ [" + update.UserName + "] ";
        var target = BgiEditorRuntime.Resolve(update.UserName);
        if (!BgiEditorRuntime.Equal(target.Exe, Path.GetFullPath(update.BgiExePath)))
            throw BgiEditorRuntime.Unknown();

        UpdateTask? task = null;
        bool specify = update.AfterUpdate.Mode is BgiAfterUpdateMode.StartOneDragon or BgiAfterUpdateMode.StartGroup;
        if (specify)
        {
            try
            {
                if (target.SessionId <= 0) throw new InvalidDataException("账号没有可启动任务的 Windows 会话");
                bool dragon = update.AfterUpdate.Mode == BgiAfterUpdateMode.StartOneDragon;
                string name = update.AfterUpdate.TaskName;
                using var config = target.OpenNamedUpdateTask(dragon, name);
                task = new UpdateTask(target, new UpdateExecution(dragon, name, null, "", FromLog: false),
                    Continuation: null, Specified: true);
                log(prefix + "更新成功后将启动指定的" + task.Label);
            }
            catch (Exception ex) when (ex is EditorFault or IOException or InvalidDataException or UnauthorizedAccessException
                or System.Text.Json.JsonException)
            {
                log(prefix + "跳过启动指定任务：" + ex.Message);
            }
        }

        using var process = target.Inspect();
        if (process == null)
        {
            if (!specify) log(prefix + "BGI 未运行，更新后无需恢复任务");
            return task;
        }

        long started = process.StartTime.ToUniversalTime().Ticks;
        if (!specify)
        {
            var observed = await ReadUpdateExecutionAsync(target, process.Id, started, ct).ConfigureAwait(false);
            if (observed.Task is { } execution)
            {
                string source = execution.FromLog ? "（运行日志）" : "（实时状态）";
                if (execution.OneDragon)
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(execution.CurrentStep))
                            throw new InvalidDataException("没有确认正在执行的一条龙项目");
                        using var config = target.OpenDragon(execution.Name);
                        var continuation = BgiDragonContinuation.Capture(config, execution.Name, execution.CurrentStep);
                        task = new UpdateTask(target, execution, continuation);
                        log(prefix + "已记录" + task.Label + source + "的待执行任务：" + string.Join(" → ", continuation.RemainingNames));
                    }
                    catch (Exception ex) when (ex is EditorFault or IOException or InvalidDataException or UnauthorizedAccessException
                        or System.Text.Json.JsonException)
                    {
                        log(prefix + "跳过一条龙任务恢复：" + ex.Message);
                    }
                }
                else
                {
                    task = new UpdateTask(target, execution, null);
                    string step = string.IsNullOrWhiteSpace(execution.CurrentStep)
                        ? "" : "，当前项目「" + execution.CurrentStep + "」";
                    log(prefix + "已记录" + task.Label + source + step + "，更新成功后将重新启动");
                }
            }
            else if (observed.Note is { } note) log(prefix + note);
        }

        ct.ThrowIfCancellationRequested();
        bool stillOwnsSelectedBgi()
        {
            target.RequireUnchanged();
            using var current = target.Inspect();
            if (current == null) return false;
            if (current.Id != process.Id) throw BgiEditorRuntime.Unknown();
            return true;
        }

        bool closedByUpdate = false;
        bool stopSent = false;
        async Task RecheckTaskAsync(CancellationToken token)
        {
            update.RequireAccess?.Invoke();
            if (task == null || task.Specified) return;
            var current = await ReadUpdateExecutionAsync(target, process.Id, started, token).ConfigureAwait(false);
            var previous = task.Execution;
            if (current.Task is { } live && (live.OneDragon ? live : live with { CurrentStep = previous.CurrentStep }) == previous)
                return;
            task = null;
            log(prefix + "停止前的任务或当前执行项目已变化，跳过任务恢复");
        }

        var ports = new BgiStartGuard.Ports
        {
            IsRunning = (_, _) => stillOwnsSelectedBgi(),
            FindPid = (_, _) => stillOwnsSelectedBgi() ? process.Id : 0,
            StopScript = async (session, pid, key, token) =>
            {
                await RecheckTaskAsync(token).ConfigureAwait(false);
                if (pid != process.Id || !stillOwnsSelectedBgi())
                    return (false, "none", "记录的 BGI 进程已退出");
                var result = await BgiTaskPreparer.SendStopHotkeyAsync(session, pid, key, token).ConfigureAwait(false);
                stopSent = result.Sent;
                return result;
            },
            CloseProcesses = async (_, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (!stopSent) await RecheckTaskAsync(token).ConfigureAwait(false);
                if (!stillOwnsSelectedBgi()) return true;
                process.Kill();
                closedByUpdate = true;
                await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(15), token)
                    .ConfigureAwait(false);
                return true;
            },
            ConfirmExited = (_, _, _) => Task.FromResult(!stillOwnsSelectedBgi()),
        };
        var guard = await BgiStartGuard.BeforeStartAsync(target.SessionId, target.Exe, ct, ports)
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        log(prefix + guard.Message);
        if (!guard.Ok) throw new InvalidOperationException(guard.Message);
        target.RequireUnchanged();
        KillInSession(TeaBagProcessName, target.SessionId, text => log(prefix + text), target.OwnerSid);
        if (task is { Specified: false } && !closedByUpdate)
        {
            log(prefix + "记录的 BGI 在关闭前已退出，更新后跳过任务恢复");
            return null;
        }
        return task;
    }

    private static async Task<bool> RestartUpdateTaskAsync(UpdateTask task, Action<string> log,
        CancellationToken ct)
    {
        string prefix = "│ [" + task.Target.User + "] ";
        string action = task.Specified ? "启动指定的" : "恢复";
        SystemLauncher.Result result;
        try
        {
            result = await SystemLauncher.LaunchUpdatedBgiTaskAsync(task.Target, task.Execution.OneDragon,
                task.Execution.Name, task.Continuation, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log(prefix + "未能" + action + task.Label + "：" + ex.Message);
            return false;
        }
        if (!result.Ok)
        {
            log(prefix + "未能" + action + task.Label + "：" + result.Message);
            return false;
        }

        log(prefix + "已启动 BGI 并请求运行" + task.Label + "：" + result.Message);
        bool confirmed = await ConfirmUpdatedTaskAsync(task, result.Pid, ct).ConfigureAwait(false);
        log(prefix + (confirmed ? "已确认正在运行" + task.Label
            : "尚未收到" + task.Label + "的运行确认"));
        if (!confirmed && task.Continuation is { } continuation)
        {
            try
            {
                if (await SystemLauncher.RollbackUnconsumedDragonAsync(task.Target, task.Execution.Name, continuation)
                    .ConfigureAwait(false))
                    log(prefix + "已还原退出的一条龙进程尚未使用的续跑标记");
            }
            catch (Exception ex) when (ex is EditorFault or IOException or InvalidDataException or InvalidOperationException
                or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                log(prefix + "未能校验一条龙续跑标记是否已使用：" + ex.Message);
            }
        }
        return true;
    }

    private static async Task<bool> ConfirmUpdatedTaskAsync(UpdateTask task, int pid, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        try
        {
            using var process = Process.GetProcessById(pid);
            _ = process.SafeHandle;
            var owner = BrokerSecurity.InspectProcess(pid);
            if (owner.SessionId != task.Target.SessionId || owner.Sid != task.Target.OwnerSid
                || !BgiEditorRuntime.Equal(process.MainModule?.FileName, task.Target.Exe)) return false;
            long started = process.StartTime.ToUniversalTime().Ticks;
            while (!process.HasExited)
            {
                var current = await ReadUpdateExecutionAsync(task.Target, pid, started, token).ConfigureAwait(false);
                if (current.Task is { } execution && execution.OneDragon == task.Execution.OneDragon
                    && string.Equals(execution.Name, task.Execution.Name, StringComparison.Ordinal))
                    return true;
                await Task.Delay(600, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            // Launch was accepted; the status may become available after startup completes.
        }
        return false;
    }
}
