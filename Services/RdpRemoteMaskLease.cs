using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SoulLink.Models;
using SoulLink.Relay;
using SoulLink.RdpRemoteMask;
using Marker = SoulLink.Services.RdpRemoteMaskSession.Marker;
using Status = SoulLink.Services.RdpRemoteMaskSession.Status;

namespace SoulLink.Services;

internal static class RdpWakeClock
{
    // The FreeRDP viewer uses the same Windows tick clock.
    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern long GetTickCount64();
}

internal sealed class RdpRemoteMaskLease(IRdpRemoteMaskRole role, Func<FileStream> openHelper, bool manual = false)
{
    private const byte StopCommand = 0, Visible = 1, Unavailable = 2, Hidden = 3, Hello = 4;
    // The helper counts 4.5 seconds from receipt. Expire our acknowledgement a little earlier.
    private const int ConfirmedLeaseMilliseconds = 4000;
    private const int RepaintIdle = 0, RepaintQueued = 1, RepaintInFlight = 2, RepaintConfirmed = 3;
    private sealed class Lease(int sessionId, bool frontendOnly, RdpPauseMaskOptions style, bool confirmPresentation)
    {
        internal readonly int SessionId = sessionId;
        internal readonly bool FrontendOnly = frontendOnly;
        internal readonly RdpPauseMaskOptions Style = style;
        internal readonly bool ConfirmPresentation = confirmPresentation;
        internal bool CanRepaint => FrontendOnly || ConfirmPresentation;
        internal readonly CancellationTokenSource Stop = new();
        internal readonly Removal Removal = new();
        internal Task<bool> Work => Removal.Work;
        internal volatile Status State = Status.Waiting;
        internal volatile Marker? Marker;
        internal volatile string? Failure;
        internal bool Retryable;
        internal long VisibleUntil;
        internal volatile bool PendingPaint;
        internal int RepaintState;
        internal long RepaintSentAt;
        internal SafeProcessHandle? UnconfirmedPeer;
        internal volatile RdpRemoteMaskBinding? RecoverFrom;
        private bool _peerExited;

        internal bool IsHidden()
        {
            // RunAsync may fault during renewal and still receive Hidden in its finally block.
            // Never infer removal from a fault, cancellation, timeout, or a stop request alone.
            if (!Work.IsCompleted) return false;
            if (Work.IsCompletedSuccessfully && Work.Result || Removal.HasHiddenProof) return true;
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
    private readonly RdpRemoteMaskRetry _retry = new();
    private long? _bindingDeadline;

    internal void ObserveReady(bool hasGraphics) => role.ObserveReady(hasGraphics);
    internal RdpSessionOperation.Session? BoundLogin => role.BoundLogin;
    internal string? Failure => _lease?.Failure ?? _retiring?.Failure;
    internal bool PreviouslyConfirmed => _lease is { } lease && Volatile.Read(ref lease.VisibleUntil) != 0;
    internal bool ConfirmedHiddenAfterFailure => PreviouslyConfirmed && _lease is { Failure: not null } lease &&
        lease.Work.IsCompletedSuccessfully && lease.Work.Result;
    internal Removal? PendingRemoval => _retiring?.Removal;
    internal long PresentationRepaintSentAt => _lease is { } lease ? Volatile.Read(ref lease.RepaintSentAt) : 0;

    internal void RequestPresentationRepaint(long notBefore)
    {
        if (_lease is not { CanRepaint: true, State: Status.Visible } lease) return;
        int state = Volatile.Read(ref lease.RepaintState);
        // Only an idle or completed request may be queued for a new capture.
        if ((state is RepaintIdle or RepaintConfirmed) && Volatile.Read(ref lease.RepaintSentAt) < notBefore)
            Interlocked.CompareExchange(ref lease.RepaintState, RepaintQueued, state);
    }

    internal sealed class Removal
    {
        internal Task<bool> Work { get; set; } = Task.FromResult(true);
        internal long StopSentAt { get; set; }
        internal long HiddenAckAt { get; set; }
        internal bool VerifiedPeerExited { get; set; }
        internal bool HasHiddenProof => VerifiedPeerExited || StopSentAt > 0 && HiddenAckAt >= StopSentAt;
    }

    // Keep the entry point used by installed FreeRDP modules.
    internal Status Update(bool requested, int sessionId, bool frontendOnly, RdpPauseMaskOptions style,
        out Marker? marker, out Removal? confirmedRemoval) =>
        Update(requested, sessionId, frontendOnly, style, out marker, out confirmedRemoval, null);

    // Marker coordinates are relative to the RDP framebuffer, including on desktops with negative Windows coordinates.
    internal Status Update(bool requested, int sessionId, bool frontendOnly, RdpPauseMaskOptions style,
        out Marker? marker, out Removal? confirmedRemoval, Action? preparePresentation)
        => Update(requested, sessionId, frontendOnly, style, out marker, out confirmedRemoval, preparePresentation,
            confirmPresentation: false);

    internal Status Update(bool requested, int sessionId, bool frontendOnly, RdpPauseMaskOptions style,
        out Marker? marker, out Removal? confirmedRemoval, Action? preparePresentation, bool confirmPresentation)
    {
        marker = null;
        confirmedRemoval = null;
        requested &= style.Enabled;
        if (!requested || _lease is { } existing && (existing.SessionId != sessionId ||
            existing.FrontendOnly != frontendOnly || existing.Style != style ||
            existing.ConfirmPresentation != confirmPresentation)) Stop();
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

        RdpRemoteMaskBinding? recoverFrom = null;
        if (_lease is { Work.IsCompletedSuccessfully: true, RecoverFrom: { } previous } expired)
        {
            if (!expired.IsHidden()) return Status.Removing;
            recoverFrom = previous;
            Stop();
            _retiring = null;
        }
        else if (_lease is { ConfirmPresentation: true, Work.IsCompletedSuccessfully: true, Retryable: true } failed &&
            _retry.TryRestart(Environment.TickCount64, failed.IsHidden()))
        {
            // Re-enter the full TryBind/authorization sequence. Never reuse a
            // stale peer or launch a second helper before the first is gone.
            confirmedRemoval = failed.Removal;
            _lease = null;
            failed.Stop.Dispose();
        }
        if (_lease is null)
        {
            preparePresentation?.Invoke();
            var lease = new Lease(sessionId, frontendOnly, style, confirmPresentation);
            _lease = lease;
            lease.Removal.Work = Task.Run(() => RunAsync(lease, role, openHelper, manual, recoverFrom));
        }

        var state = _lease.State;
        if (state != Status.Visible) return state;
        if (Environment.TickCount64 >= Volatile.Read(ref _lease.VisibleUntil))
            return _lease.PendingPaint ? Status.Waiting : Status.Unavailable;
        marker = _lease.Marker;
        if (marker != null) _retry.ObserveVisible(Environment.TickCount64);
        return marker is null ? Status.Unavailable : Status.Visible;
    }

    internal void Stop()
    {
        _retry.Reset();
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
        await ((Task)retiring.Work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        bool hidden = retiring.IsHidden();
        retiring.ReleasePeer();
        return hidden;
    }

    private async Task DisposeCancellationAfterExitAsync(Lease lease)
    {
        try { await lease.Work.ConfigureAwait(false); }
        catch (Exception ex)
        {
            ApplicationLog.Write("RDP", $"遮罩租约异常 · 会话 {lease.SessionId} · {ex.GetType().Name} · " +
                (lease.Removal.HasHiddenProof ? "已核实撤罩" : "等待撤罩证据"), role.User);
        }
        finally { lease.Stop.Dispose(); }
    }

    private static async Task<RdpRemoteMaskBinding?> WaitForReplacementAsync(IRdpRemoteMaskRole role,
        RdpRemoteMaskBinding previous, CancellationToken token)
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

    private static async Task<bool> RunAsync(Lease lease, IRdpRemoteMaskRole role, Func<FileStream> openHelper,
        bool manual, RdpRemoteMaskBinding? recoverFrom)
    {
        var token = lease.Stop.Token;
        string userName = role.User;
        string stage = "核对目标 RDP 会话";
        void ReportFailure(string reason, bool retryable = false)
        {
            if (!token.IsCancellationRequested)
            {
                lease.Failure = reason;
                lease.Retryable = retryable;
                ApplicationLog.Write("RDP", $"远端遮罩不可用 · 会话 {lease.SessionId} · {stage} · {reason}", userName);
            }
        }

        NamedPipeServerStream? pipe = null;
        SafeProcessHandle? peer = null;
        string? scheduledTask = null;
        bool mayBeVisible = false;
        bool replyComplete = false;
        bool hidden = true;
        bool wasVisible = false;
        bool fastRenewal = false;

        try
        {
            string reason;
            RdpRemoteMaskBinding? target;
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

            if (!manual && target.Relay?.RemoteMaskSupported != true)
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
            string maskKind = lease.FrontendOnly ? "前端渲染暂停" : manual && !lease.ConfirmPresentation ? "手动" : "远端画面";
            token.ThrowIfCancellationRequested();
            stage = "准备内置遮罩助手";
            Guid pipeId = Guid.NewGuid();
            string pipeName = SessionExplorer.RemoteMaskPipe(pipeId);
            bool transportRepaint = lease.ConfirmPresentation && !lease.FrontendOnly;
            // Only the bundled helper is guaranteed to support the new transport repaint.
            // Older FreeRDP modules keep their existing renewal and marker protocol.
            using (var image = manual || style.UseImage || transportRepaint ? RdpRemoteMaskHelper.Open() : openHelper())
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                string path = image.Name;
                var version = FileVersionInfo.GetVersionInfo(path);
                fastRenewal = (version.FileMajorPart, version.FileMinorPart, version.FileBuildPart).CompareTo((1, 2, 2)) >= 0;
                if (transportRepaint)
                {
                    if (version.FileMajorPart < 1 || version.FileMajorPart == 1 && version.FileMinorPart < 2)
                    {
                        ReportFailure("内置遮罩助手不支持停传遮罩重绘。");
                        return true;
                    }
                }
                string? digestReference = null;
                if (style.UseImage && !RdpPauseMaskArtwork.TryPublishShared(style.ImageRevision, target.Owner, out digestReference))
                {
                    ReportFailure("无法准备此会话的本机遮罩图片，请检查图片和共享目录权限。");
                    return true;
                }
                stage = "创建会话管道";
                pipe = SessionExplorer.CreatePipe(pipeName, binding.OwnerSid);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                long requestedAt = DateTime.UtcNow.ToFileTimeUtc();
                string digest = Path.GetFileName(Path.GetDirectoryName(path))!;
                uint child = 0;
                if (target.Relay is { AccountId: { Length: > 0 } accountId } relay)
                {
                    stage = "通过角色代理直启遮罩助手";
                    child = await relay.StartRemoteMaskAsync(new(accountId, binding, pipeId, digest),
                        Authorized, deadline.Token).ConfigureAwait(false);
                    if (child == 0)
                    {
                        ReportFailure("角色代理未确认遮罩助手已启动。", retryable: true);
                        return true;
                    }
                }
                else if (manual && Authorized())
                {
                    stage = "在指定登录会话中启动遮罩助手";
                    string task = $"SoulLink.Rdp.RemoteMask.{pipeId:N}";
                    string account = target.Owner.Translate(typeof(NTAccount)).Value;
                    string args = FormattableString.Invariant($"--scheduled --pipe {pipeName} --host-pid {Environment.ProcessId}");
                    BgiSessionHelperBootstrap.RegisterDesktopTask(task, path, args, binding.SessionId, account,
                        () => scheduledTask = task, () => !deadline.IsCancellationRequested && Authorized(), "PT0S");
                    if (scheduledTask == null || !Authorized()) return true;
                }
                else
                {
                    ReportFailure("目标 Windows 登录已变化或无法启动遮罩助手。");
                    return true;
                }

                stage = "等待遮罩助手连接";
                await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
                stage = "校验遮罩助手";
                string? rejection = !Authorized() ? "目标登录会话已变化"
                    : !BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)
                        ? $"无法获取管道客户端 PID（Windows 错误 {Marshal.GetLastWin32Error()}）"
                        : child != 0 && pid != child ? "管道客户端不是角色代理创建的遮罩助手"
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
                var appearance = new RdpMaskAppearance(color, style.ShowText ? captionText : " ", TextRgb: textColor);
                byte expectedReply = RdpMaskAppearance.Configure;
                if (digestReference != null)
                {
                    expectedReply = RdpMaskAppearance.ConfigureCached;
                    await appearance.WriteCachedAsync(pipe, digestReference, deadline.Token).ConfigureAwait(false);
                }
                else
                {
                    await appearance.WriteAsync(pipe, deadline.Token).ConfigureAwait(false);
                }
                if (await pipe.ReadAsync(hello, deadline.Token).ConfigureAwait(false) != 1 || hello[0] != expectedReply)
                {
                    ReportFailure(digestReference != null ? "远端助手未能读取本机共享的遮罩图片。" : "远端助手未能应用遮罩图片或文字。");
                    return true;
                }
                string background = digestReference != null ? "本机图片引用 · 管道图片数据 0 字节"
                    : "纯色";
                string caption = !style.ShowText || captionText.Length > 0 && string.IsNullOrWhiteSpace(captionText)
                    ? "隐藏文字" : textColor == RdpMaskAppearance.DefaultColor ? "默认文字色" : $"文字色 #{textColor:X6}";
                ApplicationLog.Write("RDP", $"远端遮罩样式已送达 · {maskKind} · {background} · {caption}", userName);
            }

            stage = "续订遮罩租约";
            bool manualRenewal = manual && !lease.ConfirmPresentation;
            byte[] show = new byte[fastRenewal ? 1 + sizeof(long) : 1];
            long repaintId = 0, firstPendingAt = 0;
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
                // The first desktop composition can take longer than a steady-state renewal under GPU load.
                using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(wasVisible ? 2000 : ConfirmedLeaseMilliseconds));
                long renewStarted = Environment.TickCount64;
                replyComplete = false;
                mayBeVisible = true;
                if (lease.CanRepaint &&
                    Interlocked.CompareExchange(ref lease.RepaintState, RepaintInFlight, RepaintQueued) == RepaintQueued)
                    repaintId = renewStarted;
                bool repaint = repaintId != 0;
                if (fastRenewal)
                {
                    show[0] = RdpMaskAppearance.WriteFastRenewal(lease.FrontendOnly, manualRenewal);
                    BinaryPrimitives.WriteInt64LittleEndian(show.AsSpan(1), repaintId);
                }
                else show[0] = RdpMaskAppearance.WriteRenewal(lease.FrontendOnly, manualRenewal, repaint);
                await pipe.WriteAsync(show, deadline.Token).ConfigureAwait(false);
                if (await pipe.ReadAsync(response, deadline.Token).ConfigureAwait(false) != 1)
                {
                    ReportFailure("遮罩助手已关闭管道", retryable: true);
                    break;
                }

                if (fastRenewal && response[0] == RdpMaskAppearance.Painting)
                {
                    replyComplete = true;
                    lease.PendingPaint = true;
                    if (firstPendingAt == 0) firstPendingAt = renewStarted;
                    if (Environment.TickCount64 - firstPendingAt >= RdpMaskAppearance.PendingPaintLimitMilliseconds)
                    {
                        ReportFailure("远端助手未能在时限内确认绘制", retryable: true);
                        break;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
                    continue;
                }
                firstPendingAt = 0;
                lease.PendingPaint = false;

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
                if (repaint)
                {
                    if (marker != null)
                    {
                        Volatile.Write(ref lease.RepaintSentAt, repaintId);
                        Volatile.Write(ref lease.RepaintState, RepaintConfirmed);
                        ApplicationLog.Write("RDP", $"远端遮罩重绘已确认 · {maskKind} · 会话 {lease.SessionId}", userName);
                    }
                    else Volatile.Write(ref lease.RepaintState, RepaintIdle);
                    repaintId = 0;
                }
                if (marker != null && !wasVisible && manual)
                    ApplicationLog.Write("RDP", $"远端遮罩显示已确认 · 会话 {lease.SessionId}", userName);
                wasVisible |= marker != null;
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException) { ReportFailure("等待超时", retryable: true); }
        catch (Win32Exception ex) { ReportFailure($"Windows 错误 {ex.NativeErrorCode}"); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException or COMException or IdentityNotMappedException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            ReportFailure(ex is UnauthorizedAccessException && stage == "准备内置遮罩助手"
                ? "遮罩助手的引擎目录缺失或未通过保护校验，请修复引擎组件。"
                : stage + "失败（" + ex.GetType().Name + "）。", retryable: ex is IOException && pipe != null);
        }
        finally
        {
            if (mayBeVisible && pipe != null && peer != null)
            {
                lease.State = Status.Removing;
                hidden = await ConfirmHiddenAsync(pipe, peer, replyComplete, lease.Removal).ConfigureAwait(false);
                ApplicationLog.Write("RDP", (hidden ? "远端遮罩已确认撤销" : "远端遮罩撤销未确认") + $" · 会话 {lease.SessionId}", userName);
            }
            pipe?.Dispose();
            if (scheduledTask != null) BgiSessionHelperBootstrap.DeleteTask(scheduledTask);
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
        removal.VerifiedPeerExited = WaitForSingleObject(peer, 2800) == 0;
        return removal.VerifiedPeerExited;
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

            ApplicationLog.Write("RDP", $"远端遮罩已校验会话及助手进程身份 · 会话 {binding.SessionId}", userName);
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
