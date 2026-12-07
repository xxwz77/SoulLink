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
using SoulLink.RdpRemoteMask;
using SoulLink.Services;
using Marker = SoulLink.Services.RdpRemoteMaskSession.Marker;
using Status = SoulLink.Services.RdpRemoteMaskSession.Status;

namespace SoulLink.Plugins.FreeRdp;

internal sealed class FreeRdpMaskLease(FreeRdpMaskRole role)
{
    private const byte StopCommand = 0, Renew = 1, Visible = 1, Unavailable = 2, Hidden = 3, Hello = 4, RenewFrontend = 5;
    // The helper counts 4.5 seconds from receipt. Expire our acknowledgement a little earlier.
    private const int ConfirmedLeaseMilliseconds = 4000;
    internal static FreeRdpMaskLease? Create(Account account, string host) =>
        FreeRdpMaskHelper.IsEmbedded && FreeRdpMaskRole.CanUseHost(account, host)
            ? new(new(account)) : null;

    private sealed class Lease(int sessionId, bool frontendOnly, RdpPauseMaskOptions style)
    {
        internal readonly int SessionId = sessionId;
        internal readonly bool FrontendOnly = frontendOnly;
        internal readonly RdpPauseMaskOptions Style = style;
        internal readonly CancellationTokenSource Stop = new();
        internal readonly Removal Removal = new();
        internal Task<bool> Work => Removal.Work;
        internal volatile Status State = Status.Waiting;
        internal volatile Marker? Marker;
        internal long VisibleUntil;
        internal SafeProcessHandle? UnconfirmedPeer;
        internal volatile FreeRdpMaskRole.Binding? RecoverFrom;
        private bool _peerExited;

        internal bool IsHidden()
        {
            if (!Work.IsCompletedSuccessfully) return false;
            if (Work.Result) return true;
            lock (this)
            {
                if (UnconfirmedPeer is not { } peer) return _peerExited;
                if (WaitForSingleObject(peer, 0) != 0) return false;
                peer.Dispose();
                UnconfirmedPeer = null;
                return _peerExited = true;
            }
        }

        internal void ReleasePeer()
        {
            lock (this)
            {
                UnconfirmedPeer?.Dispose();
                UnconfirmedPeer = null;
            }
        }
    }

    private Lease? _lease;
    private Lease? _retiring;
    private long? _bindingDeadline;

    internal void ObserveReady(bool hasGraphics) => role.ObserveReady(hasGraphics);
    internal RdpSessionOperation.Session? BoundLogin => role.BoundLogin;
    internal Removal? PendingRemoval => _retiring?.Removal;

    internal sealed class Removal
    {
        internal Task<bool> Work { get; set; } = Task.FromResult(true);
        internal long StopSentAt { get; set; }
        internal long HiddenAckAt { get; set; }
    }

    // Marker coordinates are relative to the RDP framebuffer, including on desktops with negative Windows coordinates.
    internal Status Update(bool requested, int sessionId, bool frontendOnly, RdpPauseMaskOptions style,
        out Marker? marker, out Removal? confirmedRemoval)
    {
        marker = null;
        confirmedRemoval = null;
        requested &= style.Enabled;
        if (!requested || _lease is { } existing && (existing.SessionId != sessionId ||
            existing.FrontendOnly != frontendOnly || existing.Style != style)) Stop();
        if (_retiring is { } retiring)
        {
            if (!retiring.IsHidden())
                return retiring.Work.IsCompleted ? Status.Unavailable : Status.Removing;
            confirmedRemoval = retiring.Removal;
            _retiring = null;
        }
        if (!requested)
        {
            _bindingDeadline = null;
            return Status.Off;
        }

        if (sessionId <= 0 || !role.HasBoundLogin)
        {
            long now = Environment.TickCount64;
            _bindingDeadline ??= now + 10000;
            return now < _bindingDeadline ? Status.Waiting : Status.Unavailable;
        }
        _bindingDeadline = null;

        FreeRdpMaskRole.Binding? recoverFrom = null;
        if (_lease is { Work.IsCompletedSuccessfully: true, RecoverFrom: { } previous } expired)
        {
            if (!expired.IsHidden()) return Status.Removing;
            recoverFrom = previous;
            Stop();
            _retiring = null;
        }
        if (_lease is null)
        {
            var lease = new Lease(sessionId, frontendOnly, style);
            _lease = lease;
            lease.Removal.Work = Task.Run(() => RunAsync(lease, role, recoverFrom));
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
        bool hidden = retiring.IsHidden();
        retiring.ReleasePeer();
        return hidden;
    }

    private static async Task DisposeCancellationAfterExitAsync(Lease lease)
    {
        try { await lease.Work.ConfigureAwait(false); }
        finally { lease.Stop.Dispose(); }
    }

    private static async Task<FreeRdpMaskRole.Binding?> WaitForReplacementAsync(FreeRdpMaskRole role,
        FreeRdpMaskRole.Binding previous, CancellationToken token)
    {
        foreach (int delay in new[] { 2, 4, 8, 16 })
        {
            await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
            if (!role.IsSameAuthorizedLogin(previous, token)) return null;
            var candidate = role.TryBind(previous.Login.Id, token, out _);
            if (candidate is { Relay.RemoteMaskSupported: true } && candidate.Login == previous.Login &&
                candidate.AgentPid != previous.AgentPid && !ReferenceEquals(candidate.Relay, previous.Relay)) return candidate;
        }
        return null;
    }

    private static async Task<bool> RunAsync(Lease lease, FreeRdpMaskRole role, FreeRdpMaskRole.Binding? recoverFrom)
    {
        var token = lease.Stop.Token;
        string userName = role.User;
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
        bool wasVisible = false;

        try
        {
            string reason;
            FreeRdpMaskRole.Binding? target;
            if (recoverFrom == null) target = role.TryBind(lease.SessionId, token, out reason);
            else
            {
                stage = "等待同一登录的会话代理恢复";
                reason = "未找到可用的新会话代理，或会话授权已变化。";
                target = await WaitForReplacementAsync(role, recoverFrom, token).ConfigureAwait(false);
            }
            if (target == null)
            {
                ReportFailure(reason);
                return true;
            }

            var session = target.Login;
            var binding = new SessionExplorer.Binding(session.Id, session.OwnerSid, session.LogonTime);
            bool Authorized() => role.StillAuthorized(target, token);
            void ObserveAgentLoss()
            {
                if (wasVisible && role.RelayChanged(target) && role.IsSameAuthorizedLogin(target, token))
                    lease.RecoverFrom = target;
            }

            if (!target.Relay.RemoteMaskSupported || target.Relay.AccountId is not { Length: > 0 } accountId)
            {
                ReportFailure("目标角色代理不支持安全的遮罩直启。");
                return true;
            }
            stage = "准备遮罩外观";
            var style = lease.Style;
            int color = ColorText.TryParse(style.Color) is { A: 255 } rgb
                ? (rgb.R << 16) | (rgb.G << 8) | rgb.B : RdpMaskAppearance.DefaultColor;
            int textColor = ColorText.TryParse(style.TextColor) is { A: 255 } textRgb
                ? (textRgb.R << 16) | (textRgb.G << 8) | textRgb.B : RdpMaskAppearance.DefaultColor;
            byte[]? jpeg = style.UseImage ? RdpPauseMaskArtwork.Read(style.ImageRevision) : null;
            string maskKind = lease.FrontendOnly ? "前端渲染暂停" : "RDP 暂停";
            if (style.UseImage && jpeg == null)
                ApplicationLog.Write("RDP", $"远端遮罩样式 · {maskKind} · 图片不可用，回退纯色", userName);
            token.ThrowIfCancellationRequested();
            stage = "准备模块内置遮罩助手";
            Guid pipeId = Guid.NewGuid();
            string pipeName = SessionExplorer.RemoteMaskPipe(pipeId);
            using (var image = FreeRdpMaskHelper.Open())
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                string path = image.Name;
                stage = "创建会话管道";
                pipe = SessionExplorer.CreatePipe(pipeName, binding.OwnerSid);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                long requestedAt = DateTime.UtcNow.ToFileTimeUtc();
                string digest = Path.GetFileName(Path.GetDirectoryName(path))!;
                stage = "通过角色代理直启遮罩助手";
                uint child = await target.Relay.StartRemoteMaskAsync(new(accountId, binding, pipeId, digest),
                    Authorized, deadline.Token).ConfigureAwait(false);
                if (child == 0)
                {
                    ReportFailure("角色代理未确认遮罩助手已启动。");
                    return true;
                }

                stage = "等待遮罩助手连接";
                await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
                stage = "校验遮罩助手";
                string? rejection = !Authorized() ? "目标登录会话已变化"
                    : !BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)
                        ? $"无法获取管道客户端 PID（Windows 错误 {Marshal.GetLastWin32Error()}）"
                        : pid != child ? "管道客户端不是角色代理创建的遮罩助手"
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
                stage = "发送遮罩外观";
                string captionText = style.Text ?? "";
                await new RdpMaskAppearance(color, style.ShowText ? captionText : " ", jpeg, textColor)
                    .WriteAsync(pipe, deadline.Token).ConfigureAwait(false);
                if (await pipe.ReadAsync(hello, deadline.Token).ConfigureAwait(false) != 1 || hello[0] != RdpMaskAppearance.Configure)
                {
                    ReportFailure("遮罩助手未确认外观设置");
                    return true;
                }
                string background = jpeg == null ? "纯色" : $"图片 {jpeg.Length} 字节";
                string caption = !style.ShowText || captionText.Length > 0 && string.IsNullOrWhiteSpace(captionText)
                    ? "隐藏文字" : textColor == RdpMaskAppearance.DefaultColor ? "默认文字色" : $"文字色 #{textColor:X6}";
                ApplicationLog.Write("RDP", $"远端遮罩样式已送达 · {maskKind} · {background} · {caption}", userName);
            }

            stage = "续订遮罩租约";
            byte[] show = [lease.FrontendOnly ? RenewFrontend : Renew];
            byte[] response = new byte[1];
            byte[] payload = new byte[9];
            while (!token.IsCancellationRequested)
            {
                if (!Authorized())
                {
                    ObserveAgentLoss();
                    ReportFailure("目标 RDP 登录或角色远控授权已变化");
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
                if (!ApplyRenewal(lease, marker, renewStarted, Authorized))
                {
                    ObserveAgentLoss();
                    break;
                }
                wasVisible |= marker != null;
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
                hidden = await ConfirmHiddenAsync(pipe, peer, replyComplete, lease.Removal).ConfigureAwait(false);
                ApplicationLog.Write("RDP", hidden ? "远端遮罩已确认撤销" : "远端遮罩撤销未确认", userName);
            }
            pipe?.Dispose();
            if (hidden) peer?.Dispose();
            else lease.UnconfirmedPeer = peer;
            lease.State = token.IsCancellationRequested && hidden ? Status.Off
                : lease.RecoverFrom != null ? Status.Removing : Status.Unavailable;
        }
        return hidden;
    }

    private static bool ApplyRenewal(Lease lease, Marker? marker, long renewStarted, Func<bool> authorized)
    {
        if (!authorized())
        {
            lease.Marker = null;
            lease.State = Status.Removing;
            return false;
        }

        if (marker != null) Volatile.Write(ref lease.VisibleUntil, renewStarted + ConfirmedLeaseMilliseconds);
        lease.Marker = marker;
        lease.State = marker != null ? Status.Visible : Status.Unavailable;
        return true;
    }

    private static async Task<bool> ConfirmHiddenAsync(NamedPipeServerStream pipe, SafeProcessHandle peer,
        bool replyComplete, Removal removal)
    {
        if (replyComplete)
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(1800));
                byte[] buffer = [StopCommand];
                await pipe.WriteAsync(buffer, deadline.Token).ConfigureAwait(false);
                removal.StopSentAt = RdpWakeClock.GetTickCount64();
                if (await pipe.ReadAsync(buffer, deadline.Token).ConfigureAwait(false) == 1 && buffer[0] == Hidden)
                {
                    removal.HiddenAckAt = RdpWakeClock.GetTickCount64();
                    return true;
                }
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
            if (owner.Elevated) return "遮罩助手未使用普通权限令牌";
            if (!GetExitCodeProcess(process, out uint exit) || exit != stillActive)
                return "遮罩助手已退出或无法确认仍在运行";

            ApplicationLog.Write("RDP", "远端遮罩已校验会话及角色代理子进程身份", userName);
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
