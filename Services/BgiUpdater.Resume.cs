using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Relay;

namespace SoulLink.Services;

public static partial class BgiUpdater
{
    internal sealed record UpdateExecution(bool OneDragon, string Name, string? CurrentStep, string Identity, bool FromLog);

    internal sealed record UpdateTask(BgiEditorRuntime.Target Target, UpdateExecution Execution,
        BgiDragonContinuation? Continuation, bool Specified = false)
    {
        internal string Label => (Execution.OneDragon ? "一条龙" : "配置组") + "「" + Execution.Name + "」";
    }

    internal static async Task<(UpdateExecution? Task, string? Note)> ReadUpdateExecutionAsync(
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

    private static async Task<UpdateTask?> PrepareUpdateTaskAsync(Target update, UpdateInstallation installation, Action<string> log,
        CancellationToken ct)
    {
        string prefix = "│ [" + update.UserName + "] ";
        var target = installation.Target;
        bool resume = update.AfterUpdate.Mode == BgiAfterUpdateMode.ResumeOriginal;

        void RequireTarget() => installation.RequireCurrent(update, ct);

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

        RequireTarget();
        using var process = InspectUpdateBgi(target);
        if (process == null || !BgiProcessProbe.TryRead(process, BgiProcessProbe.ReadStartedTicks, out long started))
        {
            log(prefix + (resume ? "BGI 已停止运行，更新后无需恢复原任务" : "BGI 未运行，跳过关闭"));
            await CloseUpdateAssistantAsync(target, RequireTarget, text => log(prefix + text), ct).ConfigureAwait(false);
            return task;
        }

        if (resume)
        {
            if (ExperimentalModule.Active is not { } module)
                throw new InvalidOperationException("Experimental 已停用，请重新确认更新后操作。");
            try { task = await module.CaptureAsync(target, process.Id, started, log, ct).ConfigureAwait(false); }
            catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex) && BgiProcessProbe.HasExited(process))
            {
                RequireTarget();
                log(prefix + "记录任务时 BetterGI 已退出，跳过恢复原任务");
            }
        }

        await CloseUpdateAssistantAsync(target, RequireTarget, text => log(prefix + text), ct).ConfigureAwait(false);
        RequireTarget();
        EnsureUpdateAssistantClosed(target);
        bool stillOwnsSelectedBgi()
        {
            RequireTarget();
            using var current = InspectUpdateBgi(target);
            if (current == null) return false;
            if (current.Id != process.Id)
                throw new InvalidOperationException("BetterGI 已被重新启动，无法继续关闭原进程，请重试更新。");
            return true;
        }

        bool closedByUpdate = false;
        bool stopSent = false;
        async Task RecheckTaskAsync(CancellationToken token)
        {
            update.RequireAccess?.Invoke();
            if (task == null || task.Specified) return;
            if (!stillOwnsSelectedBgi()) return;
            (UpdateExecution? Task, string? Note) current;
            try { current = await ReadUpdateExecutionAsync(target, process.Id, started, token).ConfigureAwait(false); }
            catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex) && BgiProcessProbe.HasExited(process)) { return; }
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
                if (pid != process.Id || !stillOwnsSelectedBgi())
                    return (false, "none", "记录的 BGI 进程已退出");
                await RecheckTaskAsync(token).ConfigureAwait(false);
                if (!stillOwnsSelectedBgi())
                    return (false, "none", "记录的 BGI 进程已退出");
                EnsureUpdateAssistantClosed(target);
                var result = await BgiTaskPreparer.SendStopHotkeyAsync(session, pid, key, token,
                    stillOwnsSelectedBgi).ConfigureAwait(false);
                stopSent = result.Sent;
                return result;
            },
            CloseProcesses = async (_, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (!stopSent) await RecheckTaskAsync(token).ConfigureAwait(false);
                if (!stillOwnsSelectedBgi()) return true;
                EnsureUpdateAssistantClosed(target);
                try { process.Kill(); }
                catch (Exception ex) when (BgiProcessProbe.IsProcessReadError(ex) && BgiProcessProbe.HasExited(process)) { return true; }
                closedByUpdate = true;
                try
                {
                    await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(15), token)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    throw new InvalidOperationException("目标账号的 BetterGI PID " + process.Id + " 未在 15 秒内退出。", ex);
                }
                return true;
            },
            ConfirmExited = (_, _, _) => Task.FromResult(!stillOwnsSelectedBgi()),
        };
        var guard = await BgiStartGuard.BeforeStartAsync(target.SessionId, target.Exe, ct, ports)
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        log(prefix + (!guard.Ok || closedByUpdate || stopSent ? guard.Message : "BGI 已退出，跳过关闭"));
        if (!guard.Ok) throw new InvalidOperationException(guard.Message);
        if (task is { Specified: false } && !closedByUpdate && !stopSent)
        {
            log(prefix + "记录的 BGI 在关闭前已退出，更新后跳过任务恢复");
            return null;
        }
        return task;
    }

    private static BgiEditorRuntime.Target ResolveUpdateProcessTarget(Target update)
    {
        string exe = BgiPathResolver.Normalize(update.BgiExePath);
        if (update.AfterUpdate.StartsTask)
        {
            var bound = BgiEditorRuntime.Resolve(update.UserName);
            if (!BgiEditorRuntime.Equal(bound.Exe, exe))
                throw new InvalidOperationException("待更新的 BetterGI 路径与此账号在数据中心绑定的路径不一致。");
            return bound;
        }

        string user = SessionService.BareName(update.UserName);
        if (string.IsNullOrWhiteSpace(user) || user.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("更新目标缺少有效的 Windows 用户名。");
        if (!AccountScope.Allows(user))
            throw new InvalidOperationException("此 Windows 账号不在当前实例的管理范围内。");
        var target = BgiEditorRuntime.ResolveLocalTarget(user, exe);
        if (RdpSessionOperation.ResolveOwner(update.UserName) != target.OwnerSid)
            throw new InvalidOperationException("配置中的 Windows 登录名与目标本机账号身份不一致，请核对登录名。");
        if (BgiPathResolver.FindConflictingUpdateBinding(user, exe, matchBareAccount: true) is { } conflict)
            throw new InvalidOperationException(BgiEditorRuntime.SharedDirectoryMessage(conflict));
        return target;
    }

    private static async Task<bool> RestartUpdateTaskAsync(UpdateTask task, Action<string> log,
        CancellationToken ct)
    {
        string prefix = "│ [" + task.Target.User + "] ";
        if (!task.Specified && !ExperimentalModule.Enabled)
        {
            log(prefix + "Experimental 已停用，跳过恢复原任务。");
            return false;
        }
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
        if (result.BgiForegroundConfirmed != true || result.Pid <= 0)
        {
            log(prefix + "未能" + action + task.Label + "：" + SessionProgramLaunch.BgiForegroundFailure);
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
