using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class BgiQueueDispatcher
{
    private const string PipePrefix = "SoulLink.BgiQueue.";
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> SubmissionGates = new();
    private static readonly ConcurrentDictionary<int, (int Pid, long StartTicks, HotkeyJob Job)> HotkeyJobs = new();

    internal sealed record HotkeyJob(Guid Handle, long StopVersion);

    internal sealed record Request(int ProcessId, int SessionId, long StartTicksUtc, string ExePath,
        string OwnerSid, string[] Groups, string? OneDragonName, BgiQueueMode Mode, bool ResumeAfterPreempt = false,
        HotkeyJob? PreviousHotkeyJob = null);

    internal sealed record Result(bool Ok, string Message, bool FollowUp = false, bool NeedsStopHotkey = false,
        HotkeyJob? StartedByHotkey = null);
    private sealed record StopHotkeyResult(bool Sent, string Message);

    internal static Task<(bool Ok, string Message)> SubmitAsync(int sessionId, string exePath,
        string? groupName, string? oneDragonName, BgiQueueMode mode, CancellationToken ct = default,
        bool resumeAfterPreempt = false)
        => SubmitInternalAsync(sessionId, exePath, groupName == null ? [] : [groupName], oneDragonName, mode, ct, resumeAfterPreempt);

    internal static Task<(bool Ok, string Message)> SubmitGroupsAsync(int sessionId, string exePath,
        IReadOnlyList<string> groups, BgiQueueMode mode, CancellationToken ct = default,
        bool resumeAfterPreempt = false)
        => SubmitInternalAsync(sessionId, exePath, groups.ToArray(), null, mode, ct, resumeAfterPreempt);

    internal static Task<(bool Ok, string Message)> SubmitQuickActionAsync(int sessionId, string ownerSid,
        bool primary, string exePath, string? oneDragon, string[] groups, CancellationToken ct, Func<bool>? authorize)
        => SubmitInternalAsync(sessionId, exePath, groups, oneDragon, BgiQueueMode.Preempt, ct,
            resumeAfterPreempt: false, expectedOwnerSid: ownerSid, verifyPrimary: primary, authorize: authorize);

    private static bool ValidName(string name) => BgiEditorRuntime.SafeName(name);

    private static bool ValidTasks(string[]? groups, string? oneDragonName, BgiQueueMode mode)
        => mode is BgiQueueMode.Queue or BgiQueueMode.Preempt or BgiQueueMode.AfterGroup && groups != null
            && (oneDragonName != null ? groups.Length == 0 && ValidName(oneDragonName)
                : groups.Length is > 0 and <= 8 && (mode == BgiQueueMode.Queue || groups.Length == 1)
                    && groups.All(ValidName));

    private static async Task<(bool Ok, string Message)> SubmitInternalAsync(int sessionId, string exePath,
        string[] groups, string? oneDragonName, BgiQueueMode mode, CancellationToken ct, bool resumeAfterPreempt,
        string? expectedOwnerSid = null, bool verifyPrimary = false, Func<bool>? authorize = null)
    {
        if (mode is BgiQueueMode.Preempt or BgiQueueMode.AfterGroup && groups.Length > 1)
            return (false, "打断或插队时请选择一个配置组或一条龙。多个配置组请选择排队。");
        if (!ValidTasks(groups, oneDragonName, mode))
            return (false, "请选择有效的一条龙或 1 至 8 个配置组");
        var gate = SubmissionGates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        bool sent = false;
        NamedPipeServerStream? pipe = null;
        try
        {
            if (authorize?.Invoke() == false) return (false, QuickActionPlan.AuthorizationChangedMessage);
            var session = WtsSessionQuery.Enumerate(includeDomain: true)?.SingleOrDefault(s => s.Id == sessionId);
            if (session == null || !BgiEditorRuntime.Equal(session.Domain, Environment.MachineName)
                || (!verifyPrimary && !AccountScope.Allows(session.UserName)))
                return (false, "无法确认目标 Windows 会话");
            string sid = new NTAccount(session.Domain, session.UserName).Translate(typeof(SecurityIdentifier)).Value;
            if ((expectedOwnerSid != null && sid != expectedOwnerSid)
                || (verifyPrimary && !QuickActionPlan.MatchesCurrentPrimarySession(sessionId, sid)))
                return (false, "目标 Windows 会话已变化");
            string exe = Path.GetFullPath(exePath);
            if (!Path.IsPathFullyQualified(exePath) || exe.StartsWith(@"\\", StringComparison.Ordinal)
                || !BgiEditorRuntime.Equal(Path.GetFileName(exe), "BetterGI.exe"))
                return (false, "茶包版队列需要有效的本机 BetterGI.exe 路径");

            using var target = FindTarget(sessionId, exe, sid);
            if (target == null) return (false, "目标会话中的 BetterGI 未运行或实例不唯一，请先确认 BetterGI 已启动");
            long startTicks = target.StartTime.ToUniversalTime().Ticks;
            HotkeyJob? previousHotkeyJob = null;
            if (mode == BgiQueueMode.Preempt && HotkeyJobs.TryGetValue(sessionId, out var cached))
            {
                if (cached.Pid == target.Id && cached.StartTicks == startTicks) previousHotkeyJob = cached.Job;
                else HotkeyJobs.TryRemove(sessionId, out _);
            }
            var request = new Request(target.Id, sessionId, startTicks, exe, sid, groups, oneDragonName, mode,
                mode == BgiQueueMode.Preempt && resumeAfterPreempt, previousHotkeyJob);
            using var current = Process.GetCurrentProcess();
            using var currentUser = WindowsIdentity.GetCurrent();
            var hostSid = currentUser.User ?? throw new InvalidOperationException("无法读取当前账号 SID");
            bool sameSession = current.SessionId == sessionId && hostSid.Value == sid;
            if (mode == BgiQueueMode.Queue && sameSession)
            {
                var (result, _) = await BgiQueueControl.SubmitAsync(request, ct).ConfigureAwait(false);
                return (result.Ok, result.Message);
            }

            string endpoint = PipePrefix + Guid.NewGuid().ToString("N");
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(hostSid);
            security.AddAccessRule(new PipeAccessRule(hostSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            pipe = NamedPipeServerStreamAcl.Create(endpoint, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
            ct.ThrowIfCancellationRequested();
            if (authorize?.Invoke() == false) return (false, QuickActionPlan.AuthorizationChangedMessage);
            int childPid;
            if (sameSession)
            {
                var start = new ProcessStartInfo(SystemLauncher.ResolveSelfExe()) { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("--bgi-queue");
                start.ArgumentList.Add(endpoint);
                start.ArgumentList.Add(Environment.ProcessId.ToString());
                using var childProcess = Process.Start(start) ?? throw new InvalidOperationException("无法启动任务中转进程");
                childPid = childProcess.Id;
            }
            else
            {
                string args = $"--bgi-queue {endpoint} {Environment.ProcessId}";
                var launch = await SystemLauncher.LaunchBgiQueueHelperAsync(sessionId, sid, args, ct).ConfigureAwait(false);
                if (!launch.Ok) return (false, launch.Message);
                childPid = launch.Pid;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(55));
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) || peer != childPid)
                return (false, "任务中转进程身份不匹配");
            var child = BrokerSecurity.InspectProcess(childPid);
            if (child.SessionId != sessionId || child.Sid != sid)
                return (false, "任务中转进程不在目标账号会话");
            if (authorize?.Invoke() == false) return (false, QuickActionPlan.AuthorizationChangedMessage);
            sent = true;
            await BgiQueuePipe.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
            var reply = await BgiQueuePipe.ReadAsync<Result>(pipe, deadline.Token).ConfigureAwait(false);
            if (reply.NeedsStopHotkey && mode == BgiQueueMode.Preempt)
            {
                if (authorize?.Invoke() == false) return (false, QuickActionPlan.AuthorizationChangedMessage);
                var stop = await SendConfiguredStopAsync(target, request, deadline.Token).ConfigureAwait(false);
                await BgiQueuePipe.WriteAsync(pipe, stop, deadline.Token).ConfigureAwait(false);
                reply = await BgiQueuePipe.ReadAsync<Result>(pipe, deadline.Token).ConfigureAwait(false);
            }
            if (reply.Ok && mode == BgiQueueMode.Preempt)
            {
                if (reply.StartedByHotkey is { } job) HotkeyJobs[sessionId] = (request.ProcessId, request.StartTicksUtc, job);
                else HotkeyJobs.TryRemove(sessionId, out _);
            }
            if (reply.FollowUp)
            {
                _ = LogFollowUpAsync(pipe, session.UserName, mode);
                pipe = null;
            }
            return (reply.Ok, reply.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !sent) { throw; }
        catch (Exception ex)
        {
            return (false, sent ? "未确认 BetterGI 的接收结果，请先检查任务状态再重试" : "茶包版队列连接失败：" + ex.Message);
        }
        finally
        {
            pipe?.Dispose();
            gate.Release();
        }
    }

    private static async Task<StopHotkeyResult> SendConfiguredStopAsync(Process process, Request request, CancellationToken ct)
    {
        if (!Matches(process, request)) return new(false, "BetterGI 实例已改变，未发送快捷键");
        string key = BgiTaskPreparer.ReadCancelHotkeyFor(request.SessionId, request.ExePath);
        if (HotkeySpec.Parse(key) is not { IsMouse: false, Key: > 0 })
            return new(false, "BetterGI 有接管票据，但目标会话没有可用的「停止当前脚本」快捷键");
        ct.ThrowIfCancellationRequested();
        var stop = await BgiTaskPreparer.SendStopHotkeyAsync(request.SessionId, request.ProcessId, key, ct).ConfigureAwait(false);
        if (stop.Sent) LogBus.Info("BetterGI · 停止快捷键", stop.Note);
        return new(stop.Sent, stop.Note);
    }

    private static async Task LogFollowUpAsync(NamedPipeServerStream pipe, string user, BgiQueueMode mode)
    {
        string title = user + (mode == BgiQueueMode.AfterGroup ? " · BetterGI 插队" : " · BetterGI 续跑");
        using (pipe)
        {
            try
            {
                var result = await BgiQueuePipe.ReadAsync<Result>(pipe, default).ConfigureAwait(false);
                if (result.Ok) LogBus.Info(title, result.Message);
                else LogBus.Warn(title, result.Message);
            }
            catch (Exception)
            {
                LogBus.Warn(title, "中转连接已断开，未确认最终结果");
            }
        }
    }

    private static Process? FindTarget(int sessionId, string exe, string sid)
    {
        var candidates = Process.GetProcessesByName("BetterGI");
        Process? match = null;
        try
        {
            foreach (var process in candidates)
            {
                if (process.SessionId != sessionId || process.HasExited) continue;
                if (!BgiEditorRuntime.Equal(process.MainModule?.FileName, exe)) continue;
                if (BrokerSecurity.InspectProcess(process.Id).Sid != sid || match != null)
                {
                    match = null;
                    return null;
                }
                _ = process.SafeHandle;
                match = process;
            }
            return match;
        }
        catch { match = null; throw; }
        finally
        {
            foreach (var process in candidates)
                if (process != match) process.Dispose();
        }
    }

    internal static bool Matches(Process process, Request request)
        => !process.HasExited && process.Id == request.ProcessId && process.SessionId == request.SessionId
            && process.StartTime.ToUniversalTime().Ticks == request.StartTicksUtc
            && BgiEditorRuntime.Equal(process.MainModule?.FileName, request.ExePath)
            && BrokerSecurity.InspectProcess(process.Id).Sid == request.OwnerSid;

    internal static async Task<int> RunInSessionAsync(string endpoint, int parentPid)
    {
        if (parentPid <= 0 || !endpoint.StartsWith(PipePrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(endpoint[PipePrefix.Length..], "N", out _)) return 2;
        try
        {
            using var host = Process.GetProcessById(parentPid);
            _ = host.SafeHandle;
            var parentIdentity = BrokerSecurity.InspectProcess(parentPid);
            if (!parentIdentity.Elevated || !parentIdentity.Administrator
                || !BgiEditorRuntime.Equal(host.MainModule?.FileName, Environment.ProcessPath)) return 2;

            using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous);
            (Result Reply, BgiQueueControl.Lease? Lease) work;
            BgiQueueControl.GroupWait? groupWait = null;
            bool report;
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(52)))
            {
                await pipe.ConnectAsync(9000, deadline.Token).ConfigureAwait(false);
                if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != parentPid)
                    return 2;
                var request = await BgiQueuePipe.ReadAsync<Request>(pipe, deadline.Token).ConfigureAwait(false);
                using var identity = WindowsIdentity.GetCurrent();
                using var current = Process.GetCurrentProcess();
                using var process = Process.GetProcessById(request.ProcessId);
                if (current.SessionId != request.SessionId || identity.User?.Value != request.OwnerSid
                    || !ValidTasks(request.Groups, request.OneDragonName, request.Mode) || !Matches(process, request))
                {
                    await BgiQueuePipe.WriteAsync(pipe, new Result(false, "BetterGI 实例已改变，未提交任务"), deadline.Token)
                        .ConfigureAwait(false);
                    return 2;
                }
                if (request.Mode == BgiQueueMode.AfterGroup)
                {
                    var prepared = await BgiQueueControl.PrepareAfterGroupAsync(request, deadline.Token).ConfigureAwait(false);
                    work = (prepared.Reply, null);
                    groupWait = prepared.Wait;
                }
                else
                    work = await BgiQueueControl.SubmitAsync(request, deadline.Token, sendStopHotkey: async ct =>
                    {
                        await BgiQueuePipe.WriteAsync(pipe, new Result(false, "", NeedsStopHotkey: true), ct).ConfigureAwait(false);
                        var stop = await BgiQueuePipe.ReadAsync<StopHotkeyResult>(pipe, ct).ConfigureAwait(false);
                        return (stop.Sent, stop.Message);
                    }).ConfigureAwait(false);
                report = groupWait != null || request.ResumeAfterPreempt && work.Lease != null;
                await BgiQueuePipe.WriteAsync(pipe, work.Reply with { FollowUp = report }, deadline.Token).ConfigureAwait(false);
            }
            if (groupWait != null)
            {
                work = await BgiQueueControl.SubmitAfterGroupAsync(groupWait, host).ConfigureAwait(false);
                if (!host.HasExited)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try { await BgiQueuePipe.WriteAsync(pipe, work.Reply, deadline.Token).ConfigureAwait(false); }
                    catch (IOException) { }
                    catch (OperationCanceledException) { }
                }
                report = false;
            }
            if (work.Lease != null)
            {
                var outcome = await BgiQueueControl.ReleaseAfterAsync(work.Lease, host).ConfigureAwait(false);
                if (report && !host.HasExited)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await BgiQueuePipe.WriteAsync(pipe, outcome, deadline.Token).ConfigureAwait(false);
                }
            }
            return work.Reply.Ok ? 0 : 1;
        }
        catch (Exception)
        {
            return 1;
        }
    }
}
