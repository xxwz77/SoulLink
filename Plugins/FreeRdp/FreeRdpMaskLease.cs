using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SoulLink.Models;
using SoulLink.Relay;
using SoulLink.Services;
using Marker = SoulLink.Services.RdpRemoteMaskSession.Marker;
using Status = SoulLink.Services.RdpRemoteMaskSession.Status;

namespace SoulLink.Plugins.FreeRdp;

internal sealed class FreeRdpMaskLease(string userName)
{
    private const string PipePrefix = "SoulLink.Rdp.RemoteMask.v2.";
    private const byte StopCommand = 0, Renew = 1, Visible = 1, Unavailable = 2, Hidden = 3, Hello = 4;
    // The helper counts 4.5 seconds from receipt. Expire our acknowledgement a little earlier.
    private const int ConfirmedLeaseMilliseconds = 4000;
    internal static bool IsAvailable => CloudUpdater.IsDevelopmentBuild
        && File.Exists(Path.Combine(AppIdentity.ExeDir, ".soullink-dev")) && FreeRdpMaskHelper.IsEmbedded;

    private sealed class Lease(int sessionId)
    {
        internal readonly int SessionId = sessionId;
        internal readonly CancellationTokenSource Stop = new();
        internal Task<bool> Work = Task.FromResult(true);
        internal volatile Status State = Status.Waiting;
        internal volatile Marker? Marker;
        internal long VisibleUntil;
        internal SafeProcessHandle? UnconfirmedPeer;

        internal bool IsHidden()
        {
            if (!Work.IsCompletedSuccessfully) return false;
            if (Work.Result) return true;
            lock (this)
            {
                if (UnconfirmedPeer is not { } peer) return true;
                if (WaitForSingleObject(peer, 0) != 0) return false;
                peer.Dispose();
                UnconfirmedPeer = null;
                return true;
            }
        }
    }

    private Lease? _lease;
    private Lease? _retiring;

    internal Status Update(bool requested, int sessionId) => Update(requested, sessionId, out _);

    // Marker coordinates are relative to the RDP framebuffer, including on desktops with negative Windows coordinates.
    internal Status Update(bool requested, int sessionId, out Marker? marker)
    {
        marker = null;
        if (!requested || _lease?.SessionId != sessionId) Stop();
        if (_retiring is { } retiring)
        {
            if (!retiring.IsHidden())
                return retiring.Work.IsCompleted ? Status.Unavailable : Status.Removing;
            _retiring = null;
        }
        if (!requested) return Status.Off;
        if (sessionId <= 0) return Status.Waiting;

        if (_lease is null)
        {
            var lease = new Lease(sessionId);
            _lease = lease;
            lease.Work = Task.Run(() => RunAsync(lease, userName));
        }

        var state = _lease.State;
        if (state != Status.Visible) return state;
        if (Environment.TickCount64 >= Volatile.Read(ref _lease.VisibleUntil)) return Status.Unavailable;
        marker = _lease.Marker;
        return marker is null ? Status.Unavailable : Status.Visible;
    }

    internal void Stop()
    {
        if (_lease is not { } lease) return;
        _lease = null;
        _retiring = lease;
        lease.Stop.Cancel();
        _ = DisposeCancellationAfterExitAsync(lease);
    }

    internal async Task<bool> StopAsync()
    {
        Stop();
        if (_retiring is not { } retiring) return true;
        await retiring.Work.ConfigureAwait(false);
        return retiring.IsHidden();
    }

    private static async Task DisposeCancellationAfterExitAsync(Lease lease)
    {
        try { await lease.Work.ConfigureAwait(false); }
        finally { lease.Stop.Dispose(); }
    }

    private static async Task<bool> RunAsync(Lease lease, string userName)
    {
        var token = lease.Stop.Token;
        string stage = "核对目标 RDP 会话";
        void ReportFailure(string reason)
        {
            if (!token.IsCancellationRequested)
                ApplicationLog.Write("RDP", $"远端遮罩不可用 · {stage} · {reason}", userName);
        }

        NamedPipeServerStream? pipe = null;
        SafeProcessHandle? peer = null;
        bool mayBeVisible = false;
        bool replyComplete = false;
        bool hidden = true;

        try
        {
            if (!IsAvailable || !string.Equals(userName, "A2", StringComparison.OrdinalIgnoreCase)
                || RdpSessionOperation.FindLocal(userName, userName, lease.SessionId).session is not { State: "Active" } session)
            {
                ReportFailure("开发版助手或 A2 活动会话不可用");
                return true;
            }

            var binding = new SessionExplorer.Binding(session.Id, session.OwnerSid, session.LogonTime);
            bool Authorized() => !token.IsCancellationRequested
                && RdpSessionOperation.Inspect(session.Id) is { State: "Active" } current
                && current.OwnerSid == binding.OwnerSid && current.LogonTime == binding.LogonTime
                && RdpSessionOperation.IsSafeRdp(current, WtsSessionQuery.WTSGetActiveConsoleSessionId());

            token.ThrowIfCancellationRequested();
            stage = "准备模块内置遮罩助手";
            string pipeName = PipePrefix + Guid.NewGuid().ToString("N");
            using (var image = FreeRdpMaskHelper.Open())
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                string path = image.Name;
                stage = "创建会话管道";
                pipe = SessionExplorer.CreatePipe(pipeName, binding.OwnerSid);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                long requestedAt = DateTime.UtcNow.ToFileTimeUtc();
                string args = FormattableString.Invariant($"--pipe {pipeName} --host-pid {Environment.ProcessId}");
                stage = "启动遮罩助手";
                var result = await SystemLauncher.LaunchQuickActionAsync(session.Id, binding.OwnerSid, false, path,
                    args, Path.GetDirectoryName(path)!, deadline.Token, Authorized,
                    bringToForeground: false, launchMode: ProgramLaunchMode.Explorer).ConfigureAwait(false);
                if (!result.Ok)
                {
                    ReportFailure(result.Message);
                    return true;
                }

                stage = "等待遮罩助手连接";
                await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
                stage = "校验遮罩助手";
                string? rejection = !Authorized() ? "目标登录会话已变化"
                    : !BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)
                        ? $"无法获取管道客户端 PID（Windows 错误 {Marshal.GetLastWin32Error()}）"
                        : ValidatePeer(pid, binding, path, requestedAt, userName, out peer);
                if (rejection != null)
                {
                    ReportFailure(rejection);
                    return true;
                }

                stage = "协商遮罩协议";
                byte[] hello = [Hello];
                await pipe.WriteAsync(hello, deadline.Token).ConfigureAwait(false);
                if (await pipe.ReadAsync(hello, deadline.Token).ConfigureAwait(false) != 1 || hello[0] != Hello)
                {
                    ReportFailure("遮罩助手协议不匹配");
                    return true;
                }
            }

            stage = "续订遮罩租约";
            byte[] show = [Renew];
            byte[] response = new byte[1];
            byte[] payload = new byte[9];
            while (!token.IsCancellationRequested)
            {
                if (WtsSessionQuery.ReadIdentity(binding.SessionId) is not { State: "Active", Protocol: 2 } identity
                    || identity.LogonTime != binding.LogonTime)
                {
                    ReportFailure("目标 RDP 登录会话已变化");
                    break;
                }

                // Finish any in-flight frame before writing Stop. Part of a marker may otherwise be mistaken for an acknowledgement.
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                long renewStarted = Environment.TickCount64;
                replyComplete = false;
                mayBeVisible = true;
                await pipe.WriteAsync(show, deadline.Token).ConfigureAwait(false);
                if (await pipe.ReadAsync(response, deadline.Token).ConfigureAwait(false) != 1)
                {
                    ReportFailure("遮罩助手已关闭管道");
                    break;
                }

                Marker? marker = null;
                if (response[0] == Visible)
                {
                    await pipe.ReadExactlyAsync(payload, deadline.Token).ConfigureAwait(false);
                    marker = new(BinaryPrimitives.ReadInt32LittleEndian(payload),
                        BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4)), payload[8]);
                }
                else if (response[0] != Unavailable)
                {
                    ReportFailure("遮罩助手返回了无法识别的租约回执");
                    break;
                }
                replyComplete = true;
                if (token.IsCancellationRequested) break;
                if (marker != null)
                    Volatile.Write(ref lease.VisibleUntil, renewStarted + ConfirmedLeaseMilliseconds);
                lease.Marker = marker;
                lease.State = marker != null ? Status.Visible : Status.Unavailable;
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException) { ReportFailure("等待超时"); }
        catch (Win32Exception ex) { ReportFailure($"Windows 错误 {ex.NativeErrorCode}"); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException)
        {
            ReportFailure(ex.GetType().Name);
        }
        finally
        {
            if (mayBeVisible && pipe != null && peer != null)
            {
                lease.State = Status.Removing;
                hidden = await ConfirmHiddenAsync(pipe, peer, replyComplete).ConfigureAwait(false);
                ApplicationLog.Write("RDP", hidden ? "远端遮罩已确认撤销" : "远端遮罩撤销未确认", userName);
            }
            pipe?.Dispose();
            if (hidden) peer?.Dispose();
            else lease.UnconfirmedPeer = peer;
            lease.State = token.IsCancellationRequested && hidden ? Status.Off : Status.Unavailable;
        }
        return hidden;
    }

    private static async Task<bool> ConfirmHiddenAsync(NamedPipeServerStream pipe, SafeProcessHandle peer, bool replyComplete)
    {
        if (replyComplete)
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(1800));
                byte[] buffer = [StopCommand];
                await pipe.WriteAsync(buffer, deadline.Token).ConfigureAwait(false);
                if (await pipe.ReadAsync(buffer, deadline.Token).ConfigureAwait(false) == 1 && buffer[0] == Hidden)
                    return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
        }

        // Close the pipe even if the final message was incomplete. Exit of this verified process also destroys its windows.
        pipe.Dispose();
        return WaitForSingleObject(peer, 2800) == 0;
    }

    private static string? ValidatePeer(uint pid, SessionExplorer.Binding binding, string path, long requestedAt,
        string userName, out SafeProcessHandle? verified)
    {
        const uint queryLimitedInformation = 0x1000, synchronize = 0x100000, stillActive = 259;
        verified = null;
        if (pid == 0 || pid > int.MaxValue) return "遮罩助手的 PID 无效";
        var process = OpenProcess(queryLimitedInformation | synchronize, false, pid);
        try
        {
            if (process.IsInvalid || !GetProcessTimes(process, out long created, out _, out _, out _))
                return $"无法读取遮罩助手创建时间（Windows 错误 {Marshal.GetLastWin32Error()}）";
            if (created < requestedAt) return "遮罩助手早于本次请求启动";
            if (!BrokerProgramProtocol.MatchesProtectedImage(process, path))
                return "遮罩助手镜像路径或保护权限不匹配";

            var owner = BrokerSecurity.InspectProcess((int)pid);
            if (owner.SessionId != binding.SessionId || owner.Sid != binding.OwnerSid || owner.Sid == BrokerSecurity.SystemSid)
                return "遮罩助手的 Windows 账号或会话不匹配";
            // Explorer uses the account's existing full token on desktops with UAC disabled.
            if (owner.Elevated && !BgiSessionLaunch.MatchesFullAdministratorProcess(pid, binding))
                return "遮罩助手的管理员令牌与目标桌面不匹配";
            if (!GetExitCodeProcess(process, out uint exit) || exit != stillActive)
                return "遮罩助手已退出或无法确认仍在运行";

            ApplicationLog.Write("RDP", owner.Elevated ? "远端遮罩已校验会话及桌面管理员身份" : "远端遮罩已校验会话及进程身份", userName);
            verified = process;
            return null;
        }
        finally
        {
            if (verified == null) process.Dispose();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
        out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
