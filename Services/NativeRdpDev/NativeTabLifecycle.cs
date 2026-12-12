using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal enum NativeTabIntent { Manual, Auto }
internal enum NativeTabState
{
    Offline, ProviderUnavailable, NeedsTargetApproval, AccountBusy, CheckingPeer, Authenticating,
    Connected, RetryWaiting, Cancelled, TargetChanged, PeerRejected, SavedCredentialUnavailable, AuthenticationRejected,
    Stopped, SizeMismatch, Failed, GraphicsDiagnosticComplete, GraphicsCandidateUnavailable, PictureRecoveryStopped,
    ReconnectBlocked, InitialNegotiationFailed, NegotiationRejectedByServer, UnexpectedDataBeforeTls, NlaProtocolRequired
}
internal enum NativePictureRecoveryReason { None, FirstFrameTimeout, WakeFrameTimeout, PresentationFailed }
internal readonly record struct NativeTabStatus(long Generation, NativeTabState State, int Attempt = 0, TimeSpan Delay = default,
    DevRdpRasterSize? Requested = null, DevRdpRasterSize? Negotiated = null, NativePictureRecoveryReason PictureRecovery = default,
    string? ReconnectRefusal = null);
internal sealed record NativeTabApproval(SoulLinkNativeTarget Target, Guid Enrollment, Guid OwnerBinding,
    Guid CredentialRevision, string PeerSha256, bool PermitUnattended, DevRdpRasterSize Requested)
{
    internal bool ValidFor(SoulLinkNativeTarget target)
    {
        if (Target != target || Enrollment == Guid.Empty || OwnerBinding == Guid.Empty || CredentialRevision == Guid.Empty || !Requested.EligibleForRequest ||
            PeerSha256 is not { Length: 64 }) return false;
        bool nonzero = false;
        foreach (char c in PeerSha256)
        {
            if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
            nonzero |= c != '0';
        }
        return nonzero;
    }
    public override string ToString() => nameof(NativeTabApproval);
}
internal enum NativePeerOutcome { Unknown, Verified, TransientBeforeCredential, Rejected, GraphicsUnavailable, FirstPictureTimedOut,
    PicturePresentationFailed, InitialNegotiationFailed, NegotiationRejectedByServer, UnexpectedDataBeforeTls, NlaProtocolRequired }
internal enum NativeLoginOutcome { Unknown, Authenticated, SavedCredentialRejected, SizeMismatch, GraphicsDiagnosticComplete, GraphicsCandidateUnavailable,
    FirstPictureTimedOut, PicturePresentationFailed, CpuFirstPictureTimedOut, CpuPicturePresentationFailed, InitialNegotiationFailed,
    NegotiationRejectedByServer, UnexpectedDataBeforeTls, NlaProtocolRequired, GraphicsDecodeFailure }

internal static class NativeRdpInitialNegotiation
{
    // Payloads through 1.0.7 also reported unexpected pre-TLS data as 0x305.
    internal static NativeLoginOutcome ReadLoginOutcome(uint status) => status switch
    {
        0x305 => NativeLoginOutcome.InitialNegotiationFailed,
        0x30e => NativeLoginOutcome.NegotiationRejectedByServer,
        0x30f => NativeLoginOutcome.UnexpectedDataBeforeTls,
        0x310 => NativeLoginOutcome.NlaProtocolRequired,
        _ => NativeLoginOutcome.Unknown
    };

    internal static NativePeerOutcome ReadPeerOutcome(NativeLoginOutcome outcome) => outcome switch
    {
        NativeLoginOutcome.InitialNegotiationFailed => NativePeerOutcome.InitialNegotiationFailed,
        NativeLoginOutcome.NegotiationRejectedByServer => NativePeerOutcome.NegotiationRejectedByServer,
        NativeLoginOutcome.UnexpectedDataBeforeTls => NativePeerOutcome.UnexpectedDataBeforeTls,
        NativeLoginOutcome.NlaProtocolRequired => NativePeerOutcome.NlaProtocolRequired,
        _ => NativePeerOutcome.Unknown
    };

    internal static NativeTabState? ReadState(NativePeerOutcome outcome) => outcome switch
    {
        NativePeerOutcome.InitialNegotiationFailed => NativeTabState.InitialNegotiationFailed,
        NativePeerOutcome.NegotiationRejectedByServer => NativeTabState.NegotiationRejectedByServer,
        NativePeerOutcome.UnexpectedDataBeforeTls => NativeTabState.UnexpectedDataBeforeTls,
        NativePeerOutcome.NlaProtocolRequired => NativeTabState.NlaProtocolRequired,
        _ => null
    };

    internal static string? ReadMessage(NativeTabState state) => state switch
    {
        NativeTabState.InitialNegotiationFailed =>
            "RDP 初始协商失败。请核对连接地址和端口是否指向目标 Windows 远程桌面，并检查网络级别身份验证（NLA）。",
        NativeTabState.NegotiationRejectedByServer =>
            "目标 Windows 远程桌面拒绝了 RDP 协议协商。请检查远程桌面的网络级别身份验证（NLA）和安全策略。",
        NativeTabState.UnexpectedDataBeforeTls =>
            "RDP 在建立 TLS 前收到多余数据。请核对连接地址、端口和中间转发配置。",
        NativeTabState.NlaProtocolRequired =>
            "目标远程桌面未选择有效的网络级别身份验证（NLA）协议。请检查目标 Windows 的远程桌面设置。",
        _ => null
    };
}
internal enum NativeTabDisconnect { Unknown, TransportLost, Ended, GraphicsUnavailable, PicturePresentationFailed }
internal readonly record struct NativePeerProof(NativeTabApproval Approval, Guid TransportId, string PeerSha256)
{
    public override string ToString() => nameof(NativePeerProof);
}
internal readonly record struct NativePeerOpen(NativePeerOutcome Outcome, IVerifiedNativeRdpStream? Stream = null);
internal readonly record struct NativeSavedLogin(NativeLoginOutcome Outcome, INativeRdpConnection? Session = null, DevRdpRasterSize? Negotiated = null);

// A product implementation must keep the same physically authenticated stream.
// This is never a separate TLS probe followed by a fresh socket for CredSSP.
internal interface IVerifiedNativeRdpStream : IAsyncDisposable
{
    NativePeerProof Proof { get; }
    string? FailureHint => null;
    Task<NativeSavedLogin> AuthenticateSavedAsync(INativeRdpCredentialTicket ticket, Func<bool> current, CancellationToken ct);
}
internal interface INativeRdpCredentialTicket : IAsyncDisposable
{
    NativePeerProof Binding { get; }
}
internal interface INativeRdpConnection : IAsyncDisposable
{
    NativePeerProof Binding { get; }
    DevRdpRasterSize? NegotiatedSize { get; }
    Task<NativeTabDisconnect> Disconnected { get; }
    RdpSessionOperation.Session? WindowsReconnectLogin => null;
}
// Installed by reviewed first-party code only. Record is independently approved,
// exact to account/owner/endpoint/backend/current credential revision. Auto intent
// is not enrollment. Do not generate it from an untrusted listener's certificate.
internal interface IVerifiedNativeTabProvider
{
    bool HasGraphicsPolicy => false;
    void BeginGraphicsSequence() { }
    bool TryNextGraphics() => false;
    NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact);
    NativeTabApproval? ReadBackgroundApproval(SoulLinkNativeTarget exact)=>
        ReadApproval(exact) is {PermitUnattended:true} authorized?authorized:null;
    Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval exact, CancellationToken ct);
    // The product obtains its existing saved credential here, not through an
    // arbitrary file or an early one-shot ABI. Ticket may be used once, only on
    // this stream. It must recheck current immediately before use.
    Task<INativeRdpCredentialTicket?> LeaseSavedAfterVerificationAsync(
        IVerifiedNativeRdpStream stream, NativePeerProof exact, Func<bool> current, CancellationToken ct);
}

internal sealed class NativeTabFence
{
    private readonly ConcurrentDictionary<string, object> _owned = new(StringComparer.Ordinal);
    internal IDisposable? Reserve(string account)
    {
        var owner = new object();
        return _owned.TryAdd(account, owner) ? new Lease(_owned, account, owner) : null;
    }
    private sealed class Lease(ConcurrentDictionary<string, object> owned, string account, object owner) : IDisposable
    {
        public void Dispose() => owned.TryRemove(new System.Collections.Generic.KeyValuePair<string, object>(account, owner));
    }
}

// One instance per native tab. Cancellation retires the old exact lease, not
// Windows logon or another client. The per-account fence spans reopened tabs.
internal sealed class NativeTabLifecycle
{
    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7)];
    private static readonly TimeSpan AttemptBudget = TimeSpan.FromSeconds(35);
    private readonly object _lock = new();
    private readonly IVerifiedNativeTabProvider _provider;
    private readonly NativeTabFence _fence;
    private readonly SoulLinkNativeTarget _target;
    private readonly Func<bool> _current;
    private readonly Func<bool> _allowAuto;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<SoulLinkNativeTarget, RdpSessionOperation.Session?, RdpReconnectSession.Stage, RdpReconnectSession.Review> _inspectWindowsReconnect;
    private NativeTabStatus _status;
    private Task<NativeTabDisconnect>? _activePictureEnd;
    private TaskCompletionSource<Func<bool>?>? _pictureRecoveryRequest;
    private long _suppressRetryAtGeneration;
    private CancellationTokenSource? _cts;
    private Task? _run;
    private long _generation;

    internal NativeTabLifecycle(IVerifiedNativeTabProvider provider, NativeTabFence fence, SoulLinkNativeTarget exact,
        Func<bool> current, Func<bool> allowAuto, Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<SoulLinkNativeTarget, RdpSessionOperation.Session?, RdpReconnectSession.Stage, RdpReconnectSession.Review>? inspectWindowsReconnect = null)
    {
        (_provider, _fence, _target, _current, _allowAuto) = (provider, fence, exact, current, allowAuto);
        _delay = delay ?? ((time, ct) => Task.Delay(time, ct));
        _inspectWindowsReconnect = inspectWindowsReconnect ?? InspectWindowsReconnect;
    }

    internal NativeTabStatus ReadStatus() { lock (_lock) return _status; }
    internal (NativeTabStatus Status,bool Ready) ReadPictureStatus()
    {
        lock(_lock)
        {
            bool ready=_status.Generation==_generation && _status.State==NativeTabState.Connected &&
                _status.Requested is {} requested && _status.Negotiated==requested &&
                _cts is {IsCancellationRequested:false} && _activePictureEnd is {IsCompleted:false};
            return (_status,ready);
        }
    }
    // Commit intent only after explicit confirmation, while this same picture
    // is active. Do not cancel the stream before the exact WTS request can recheck it.
    internal bool ReserveConfirmedLogoff(long generation,int attempt)
    {
        lock(_lock)
        {
            if(!CanReserveLocked(generation,attempt))return false;
            _suppressRetryAtGeneration=generation;
            return true;
        }
    }
    internal bool CanReserveConfirmedLogoff(long generation,int attempt)
    { lock(_lock)return CanReserveLocked(generation,attempt); }

    internal void ReleaseConfirmedLogoff(long generation, int attempt)
    {
        lock (_lock)
        {
            if (_generation == generation && _status.Generation == generation && _status.Attempt == attempt &&
                _status.State == NativeTabState.Connected && _suppressRetryAtGeneration == generation)
                _suppressRetryAtGeneration = 0;
        }
    }

    internal bool RequestWakeRecovery(long generation, int attempt, Func<bool>? stillExpected = null)
    {
        if (!Safe(_allowAuto)) return false;
        lock (_lock)
            return CanReserveLocked(generation, attempt) &&
                _pictureRecoveryRequest?.TrySetResult(stillExpected) == true;
    }

    internal bool WakeRecoveryPending(long generation, int attempt)
    {
        lock (_lock)
            return CanReserveLocked(generation, attempt) && _pictureRecoveryRequest?.Task.IsCompletedSuccessfully == true;
    }

    private bool CanReserveLocked(long generation,int attempt)=>
        _generation==generation && _status.Generation==generation && _status.Attempt==attempt &&
        _status.State==NativeTabState.Connected && _activePictureEnd is {IsCompleted:false} &&
        _cts is {IsCancellationRequested:false} && _suppressRetryAtGeneration!=generation;

    private bool ExitRequested(long generation) { lock(_lock)return _suppressRetryAtGeneration==generation; }

    internal bool TryStart(NativeTabIntent intent)
    {
        if (intent is not (NativeTabIntent.Manual or NativeTabIntent.Auto)) return false;
        lock (_lock)
        {
            if (_run is { IsCompleted: false }) return false;
            long generation = ++_generation;
            var cts = new CancellationTokenSource();
            _cts = cts;
            _run = Task.Run(() => Run(generation, intent, cts));
            return true;
        }
    }

    internal async Task<bool> StopAsync(TimeSpan wait)
    {
        try { await RetireAsync().WaitAsync(wait).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
    }

    // Final disposal waits for the transport and its worker to release the lease.
    // The caller owns any time limit for draining multiple tabs together.
    internal Task RetireAsync()
    {
        Task? run;
        CancellationTokenSource? stop;
        lock (_lock)
        {
            run = _run;
            stop = _cts;
            if (run == null || run.IsCompleted) return Task.CompletedTask;
            _status = new(_generation, NativeTabState.Cancelled);
        }
        try { stop?.Cancel(); } catch (ObjectDisposedException) { }
        return run;
    }

    private bool Safe(Func<bool> action)
    {
        try { return action(); } catch (Exception) { return false; }
    }

    private void Report(long generation, NativeTabState state, int attempt = 0, TimeSpan delay = default,
        DevRdpRasterSize? requested = null, DevRdpRasterSize? negotiated = null, Task<NativeTabDisconnect>? pictureEnd = null,
        TaskCompletionSource<Func<bool>?>? pictureRequest = null, NativePictureRecoveryReason? recovery = null,
        string? reconnectRefusal = null)
    {
        lock (_lock)
        {
            if (_generation == generation && (_status.Generation != generation ||
                _status.State != NativeTabState.Cancelled || state == NativeTabState.Cancelled))
            {
                _activePictureEnd=state==NativeTabState.Connected?pictureEnd:null;
                _pictureRecoveryRequest = state == NativeTabState.Connected ? pictureRequest : null;
                _status = new(generation, state, attempt, delay, requested ??
                    (_status.Generation == generation ? _status.Requested : null), state == NativeTabState.CheckingPeer ? null :
                    negotiated ?? (_status.Generation == generation ? _status.Negotiated : null), recovery ??
                    (_status.Generation == generation ? _status.PictureRecovery : NativePictureRecoveryReason.None), reconnectRefusal);
            }
        }
    }

    private async Task Run(long generation, NativeTabIntent intent, CancellationTokenSource owner)
    {
        var ct = owner.Token;
        try
        {
            bool background=intent==NativeTabIntent.Auto;
            bool LocalCurrent() => !ct.IsCancellationRequested && Safe(_current) &&
                (!background || Safe(_allowAuto));
            NativeTabApproval? ReadCurrent()=>background?_provider.ReadBackgroundApproval(_target):_provider.ReadApproval(_target);
            if (!LocalCurrent()) { Report(generation, NativeTabState.TargetChanged); return; }
            var approval = ReadCurrent();
            if (approval == null || !approval.ValidFor(_target) ||
                intent == NativeTabIntent.Auto && !approval.PermitUnattended)
            {
                Report(generation, NativeTabState.NeedsTargetApproval); return;
            }
            bool Current() => LocalCurrent() && Safe(() => ReadCurrent() == approval);
            using var lease = _fence.Reserve(_target.AccountId);
            if (lease == null) { Report(generation, NativeTabState.AccountBusy); return; }
            _provider.BeginGraphicsSequence();
            var verifiedStreams = new System.Collections.Generic.HashSet<Guid>();
            RdpSessionOperation.Session? reconnectLogin = null;
            bool waitForDisconnect = false;
            for (int retry = 0; ; ++retry)
            {
                if (!Current()) { Report(generation, NativeTabState.TargetChanged); return; }
                int number = retry + 1;
                var final = await OpenAndOwn(approval, number, Current, generation, verifiedStreams, ct,
                    _target.LocalDelivery, reconnectLogin, waitForDisconnect).ConfigureAwait(false);
                if(ExitRequested(generation)) { Report(generation,NativeTabState.Stopped,number); return; }
                if (_target.LocalDelivery && final.Retry && final.WindowsLogin == null &&
                    final.Recovery != NativePictureRecoveryReason.None)
                    final = final with { Retry = false, ReconnectRefusal = "无法核实原 Windows 会话，已停止画面恢复，避免重复登录。" };
                if (final.ReconnectRefusal is { } refusal)
                    ApplicationLog.Write("RDP", $"画面重连保护 · {refusal} reason={final.Recovery} generation={generation} attempt={number}", _target.Profile);
                // A renderer change before the first picture belongs to this one open
                // operation. A dropped live connection still needs background consent.
                bool continuation = final.GraphicsFailure && final.WindowsLogin != null && !background;
                if (!final.Retry || retry == Backoff.Length || (!continuation && !Safe(_allowAuto)))
                {
                    if (final.Recovery != NativePictureRecoveryReason.None)
                        ApplicationLog.Write("RDP", $"画面自动恢复已停止 · {RecoveryText(final.Recovery)}。请检查目标会话和首帧记录。reason={final.Recovery} generation={generation} attempt={number}", _target.Profile);
                    Report(generation, final.State, number, recovery: final.ReconnectRefusal == null ||
                        final.Recovery != NativePictureRecoveryReason.None ? final.Recovery : null,
                        reconnectRefusal: final.ReconnectRefusal);
                    return;
                }
                if (!continuation)
                {
                    var permitted = ReadRecoveryApproval(approval);
                    if (permitted == null)
                    { Report(generation, final.State, number, recovery: final.Recovery); return; }
                    approval=permitted;
                    background=true;
                }
                if (final.GraphicsFailure || final.LiveGraphicsFailure)
                {
                    if (!Current() || !_provider.TryNextGraphics())
                    {
                        Report(generation, NativeTabState.PictureRecoveryStopped, number, recovery: final.Recovery,
                            reconnectRefusal: "没有可用的备用画面模式，已停止尝试。");
                        return;
                    }
                }
                reconnectLogin ??= final.WindowsLogin;
                waitForDisconnect |= final.WaitForDisconnect;
                if (final.Recovery != NativePictureRecoveryReason.None)
                    ApplicationLog.Write("RDP", $"画面自动恢复排队 · {RecoveryText(final.Recovery)}，{Backoff[retry].TotalSeconds:0} 秒后重试。reason={final.Recovery} generation={generation} attempt={number} delay={Backoff[retry].TotalSeconds:0}s", _target.Profile);
                Report(generation, NativeTabState.RetryWaiting, number, Backoff[retry], recovery: final.Recovery);
                await _delay(Backoff[retry], ct).ConfigureAwait(false);
                if (!Current() || (!continuation && !Safe(_allowAuto))) { Report(generation, NativeTabState.TargetChanged); return; }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { Report(generation, NativeTabState.Cancelled); }
        catch (Exception) { Report(generation, NativeTabState.Failed); }
        finally
        {
            lock (_lock) { if (ReferenceEquals(_cts, owner)) _cts = null; }
            owner.Dispose();
        }
    }

    private static string RecoveryText(NativePictureRecoveryReason reason) => reason switch
    {
        NativePictureRecoveryReason.FirstFrameTimeout => "在限时内没有收到首帧",
        NativePictureRecoveryReason.WakeFrameTimeout => "恢复刷新后没有收到新画面",
        NativePictureRecoveryReason.PresentationFailed => "画面输出提前结束或呈现失败",
        _ => "画面未就绪"
    };

    private NativeTabApproval? ReadRecoveryApproval(NativeTabApproval approval) =>
        _provider.ReadBackgroundApproval(_target) is { PermitUnattended: true } permitted && permitted.ValidFor(_target) &&
        permitted.OwnerBinding == approval.OwnerBinding && permitted.CredentialRevision == approval.CredentialRevision &&
        permitted.PeerSha256 == approval.PeerSha256 && permitted.Requested == approval.Requested ? permitted : null;

    private static RdpReconnectSession.Review InspectWindowsReconnect(SoulLinkNativeTarget target, RdpSessionOperation.Session? expected,
        RdpReconnectSession.Stage stage) => RdpReconnectSession.Inspect(target.Login, target.Login, expected?.Id ?? 0, stage, expected);

    private readonly record struct AttemptEnd(NativeTabState State, bool Retry, NativePictureRecoveryReason Recovery = default,
        RdpSessionOperation.Session? WindowsLogin = null, string? ReconnectRefusal = null, bool WaitForDisconnect = false,
        bool GraphicsFailure = false, bool LiveGraphicsFailure = false);

    private static AttemptEnd PictureIssue(NativePictureRecoveryReason reason, RdpSessionOperation.Session? login = null) =>
        new(NativeTabState.PictureRecoveryStopped, true, reason, login, WaitForDisconnect: login != null);

    private static AttemptEnd FirstPictureIssue(SoulLinkNativeTarget target, NativePictureRecoveryReason reason) =>
        target.LocalDelivery
            ? new(NativeTabState.PictureRecoveryStopped, false, reason, ReconnectRefusal:
                "未能确认首帧，已停止自动重连，避免重复创建 Windows 会话。请检查该用户的会话和远程桌面日志。")
            : PictureIssue(reason);

    private async Task<AttemptEnd> OpenAndOwn(NativeTabApproval approval, int number,
        Func<bool> current, long generation, System.Collections.Generic.HashSet<Guid> verifiedStreams, CancellationToken lifetime,
        bool checkReconnect, RdpSessionOperation.Session? reconnectLogin, bool waitForDisconnect)
    {
        using var bootstrap = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        bootstrap.CancelAfter(AttemptBudget);
        var token = bootstrap.Token;
        bool Fresh() => !token.IsCancellationRequested && current();
        var reconnectStage = waitForDisconnect ? RdpReconnectSession.Stage.Disconnected : RdpReconnectSession.Stage.Automatic;
        RdpReconnectSession.Review InspectReconnect(RdpReconnectSession.Stage stage) => _inspectWindowsReconnect(_target, reconnectLogin, stage);
        const string unknownWindows = "等待 Windows 登录会话就绪超时，请刷新会话列表后重试。";
        const string stillConnected = "未确认原 Windows 登录已断开，已停止自动重连。";
        const string replacedLogin = "未确认新画面仍属于原 Windows 登录，已停止自动重连。";
        static AttemptEnd Blocked(string reason) => new(NativeTabState.ReconnectBlocked, false, ReconnectRefusal: reason);
        // Reopening a tab can race the previous transport leaving WTSConnected.
        // Retry only the local inspection, before opening a new peer or sending a credential.
        Task<RdpReconnectSession.Review> WaitForWindowsAsync()
        {
            var pinned = reconnectLogin;
            bool sawUnverifiedCandidate = false;
            RdpReconnectSession.Review Check()
            {
                var result = _inspectWindowsReconnect(_target, pinned, reconnectStage);
                if (result.NoLogin && (sawUnverifiedCandidate || pinned != null))
                    return new(null, "等待期间无法确认原 Windows 登录仍存在，请刷新会话列表。");
                pinned ??= result.PendingLogin;
                sawUnverifiedCandidate |= result.UnverifiedCandidate;
                return result;
            }
            return RdpReconnectSession.WaitAsync(Check, Fresh,
                reconnectStage == RdpReconnectSession.Stage.Automatic ? unknownWindows : stillConnected, token);
        }
        // A new tab resets the retry counter. Check on every local open, including
        // manual clicks and startup, and pin the observed login across peer verification.
        bool coldLogin = false;
        if (checkReconnect)
        {
            var review = await WaitForWindowsAsync().ConfigureAwait(false);
            if (!Fresh()) return new(NativeTabState.TargetChanged, false);
            if (review.Session == null && !review.NoLogin) return Blocked(review.Refusal ?? unknownWindows);
            coldLogin = review.NoLogin;
            reconnectLogin ??= review.Session;
        }
        if (!Fresh()) return new(NativeTabState.TargetChanged, false);
        Report(generation, NativeTabState.CheckingPeer, number, requested: approval.Requested);
        var opened = await _provider.VerifyPeerAsync(approval, token).ConfigureAwait(false);
        await using var peer = opened.Stream;
        if (!Fresh()) return new(NativeTabState.TargetChanged, false);
        if (opened.Outcome == NativePeerOutcome.TransientBeforeCredential && peer == null)
            return new(NativeTabState.Failed, true, WindowsLogin: reconnectLogin);
        if (opened.Outcome == NativePeerOutcome.FirstPictureTimedOut)
            return FirstPictureIssue(approval.Target, NativePictureRecoveryReason.FirstFrameTimeout);
        if (opened.Outcome == NativePeerOutcome.PicturePresentationFailed)
            return FirstPictureIssue(approval.Target, NativePictureRecoveryReason.PresentationFailed);
        if (opened.Outcome == NativePeerOutcome.GraphicsUnavailable)
            return new(NativeTabState.GraphicsCandidateUnavailable, false);
        if (NativeRdpInitialNegotiation.ReadState(opened.Outcome) is { } negotiationState)
            return new(negotiationState, false);
        if (opened.Outcome != NativePeerOutcome.Verified || peer == null)
            return new(opened.Outcome == NativePeerOutcome.Rejected ? NativeTabState.PeerRejected : NativeTabState.Failed, false);
        var proof = peer.Proof;
        if (proof.Approval != approval || proof.TransportId == Guid.Empty || proof.PeerSha256 != approval.PeerSha256 ||
            !verifiedStreams.Add(proof.TransportId))
            return new(NativeTabState.PeerRejected, false);
        if (checkReconnect)
        {
            var review = await WaitForWindowsAsync().ConfigureAwait(false);
            if (!Fresh()) return new(NativeTabState.TargetChanged, false);
            if (review.Session == null && !review.NoLogin)
                return Blocked(review.Refusal ?? (reconnectLogin == null ? unknownWindows : stillConnected));
            if (coldLogin != review.NoLogin || reconnectLogin != null &&
                (review.Session == null || !RdpReconnectSession.SameLogin(review.Session, reconnectLogin)))
                return Blocked("连接期间 Windows 登录已变化，已停止连接，请刷新会话列表。");
        }

        Report(generation, NativeTabState.Authenticating, number);
        var login = await UseSaved(approval, peer, proof, Fresh, token).ConfigureAwait(false);
        await using var connected = login.Session;
        if (!Fresh()) return new(NativeTabState.TargetChanged, false);
        if (login.Outcome == NativeLoginOutcome.GraphicsDecodeFailure && connected == null && checkReconnect)
        {
            // The native owner has retired the failed transport. Capture a unique
            // local login, then require the very same detached login before redial.
            var captured = await RdpReconnectSession.WaitAsync(() => InspectReconnect(RdpReconnectSession.Stage.Capture),
                Fresh, unknownWindows, token).ConfigureAwait(false);
            if (!Fresh()) return new(NativeTabState.TargetChanged, false);
            if (captured.Session is not { } original ||
                reconnectLogin != null && !RdpReconnectSession.SameLogin(original, reconnectLogin))
                return Blocked(captured.Refusal ?? replacedLogin);
            return PictureIssue(NativePictureRecoveryReason.PresentationFailed, original) with { GraphicsFailure = true };
        }
        if (login.Outcome is NativeLoginOutcome.CpuFirstPictureTimedOut or NativeLoginOutcome.FirstPictureTimedOut)
            return FirstPictureIssue(approval.Target, NativePictureRecoveryReason.FirstFrameTimeout);
        if (login.Outcome is NativeLoginOutcome.CpuPicturePresentationFailed or NativeLoginOutcome.PicturePresentationFailed)
            return FirstPictureIssue(approval.Target, NativePictureRecoveryReason.PresentationFailed);
        if (login.Outcome == NativeLoginOutcome.SizeMismatch)
        {
            Report(generation, NativeTabState.SizeMismatch, number, negotiated: login.Negotiated);
            return new(NativeTabState.SizeMismatch, false);
        }
        if (login.Outcome != NativeLoginOutcome.Authenticated || connected == null || connected.Binding != proof)
            return new(login.State, false, ReconnectRefusal: peer.FailureHint);
        if (connected.NegotiatedSize != approval.Requested)
        {
            Report(generation, NativeTabState.SizeMismatch, number, negotiated: connected.NegotiatedSize);
            return new(NativeTabState.SizeMismatch, false);
        }
        if (checkReconnect && reconnectLogin != null)
        {
            var review = await RdpReconnectSession.WaitAsync(() => InspectReconnect(RdpReconnectSession.Stage.Active),
                Fresh, replacedLogin, token).ConfigureAwait(false);
            if (!Fresh()) return new(NativeTabState.TargetChanged, false);
            if (review.Session == null) return Blocked(review.Refusal ?? replacedLogin);
            if (connected.WindowsReconnectLogin is { } actual && !RdpReconnectSession.SameLogin(actual, reconnectLogin))
                return Blocked(replacedLogin);
        }
        RdpSessionOperation.Session? OriginalLogin() => connected.WindowsReconnectLogin ?? reconnectLogin;
        bootstrap.CancelAfter(Timeout.InfiniteTimeSpan);
        // The production provider returns only after the exact named login and
        // independently bounded first bitmap were verified; observe this same owner.
        var disconnected = connected.Disconnected;
        var wakeRequest = new TaskCompletionSource<Func<bool>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Func<bool>?>? pendingWake = wakeRequest.Task;
        var previousRecovery = ReadStatus().PictureRecovery;
        Report(generation, NativeTabState.Connected, number, negotiated: connected.NegotiatedSize, pictureEnd: disconnected,
            pictureRequest: wakeRequest, recovery: NativePictureRecoveryReason.None);
        string connectionLabel = previousRecovery == NativePictureRecoveryReason.None ? "RDP 已连接" : "画面自动恢复已确认新连接首帧";
        ApplicationLog.Write("RDP", $"{connectionLabel} · generation={generation} attempt={number}", _target.Profile);
        while (!disconnected.IsCompleted)
        {
            if (!current()) return new(NativeTabState.TargetChanged, false);
            var check = Task.Delay(TimeSpan.FromSeconds(1), lifetime);
            var ready = pendingWake == null
                ? await Task.WhenAny(disconnected, check).ConfigureAwait(false)
                : await Task.WhenAny(disconnected, check, pendingWake).ConfigureAwait(false);
            if (disconnected.IsCompleted) break;
            if (ready == pendingWake)
            {
                var stillExpected = await wakeRequest.Task.ConfigureAwait(false);
                pendingWake = null;
                var original = OriginalLogin();
                // Missing picture evidence alone must not tear down a live transport
                // if the local Windows login cannot be pinned for a safe reconnect.
                if ((!_target.LocalDelivery || original != null) &&
                    !ExitRequested(generation) && current() && Safe(_allowAuto) &&
                    Safe(() => ReadRecoveryApproval(approval) != null) && (stillExpected == null || Safe(stillExpected)) &&
                    CanReserveConfirmedLogoff(generation, number))
                    return PictureIssue(NativePictureRecoveryReason.WakeFrameTimeout, original);
                ApplicationLog.Write("RDP", $"本次画面恢复未通过重连检查，保留现有连接。请核对会话和显示模式。reason=WakeFrameTimeout generation={generation} attempt={number}", _target.Profile);
                lock (_lock)
                {
                    if (CanReserveLocked(generation, number) && ReferenceEquals(_pictureRecoveryRequest, wakeRequest))
                    {
                        _pictureRecoveryRequest = wakeRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        pendingWake = wakeRequest.Task;
                    }
                }
            }
            else await check.ConfigureAwait(false);
        }
        var ended = await disconnected.WaitAsync(lifetime).ConfigureAwait(false);
        string detail = ended switch
        {
            NativeTabDisconnect.TransportLost => "RDP 传输已断开",
            NativeTabDisconnect.GraphicsUnavailable => "RDP 图形输出不可用",
            NativeTabDisconnect.PicturePresentationFailed => "RDP 呈现已确认失败",
            NativeTabDisconnect.Ended => "RDP 连接已结束",
            _ => "RDP 连接结束原因未确认"
        };
        ApplicationLog.Write("RDP", $"{detail} · generation={generation} attempt={number}", _target.Profile);
        if (ended is NativeTabDisconnect.GraphicsUnavailable or NativeTabDisconnect.PicturePresentationFailed &&
            _provider.HasGraphicsPolicy && OriginalLogin() is { } graphicsLogin)
            return PictureIssue(NativePictureRecoveryReason.PresentationFailed, graphicsLogin) with { LiveGraphicsFailure = true };
        if (ended == NativeTabDisconnect.GraphicsUnavailable) return new(NativeTabState.GraphicsCandidateUnavailable, false);
        if (ended == NativeTabDisconnect.PicturePresentationFailed)
            return PictureIssue(NativePictureRecoveryReason.PresentationFailed, OriginalLogin());
        if (ended == NativeTabDisconnect.TransportLost && current())
        {
            var original = OriginalLogin();
            return new(NativeTabState.Failed, true, WindowsLogin: original, WaitForDisconnect: original != null);
        }
        return new(NativeTabState.Stopped, false);
    }

    private async Task<(NativeLoginOutcome Outcome, NativeTabState State, INativeRdpConnection? Session, DevRdpRasterSize? Negotiated)> UseSaved(
        NativeTabApproval approval, IVerifiedNativeRdpStream peer, NativePeerProof proof, Func<bool> fresh,
        CancellationToken token)
    {
        bool CurrentStream() => fresh() && peer.Proof == proof && proof.Approval == approval;
        if (!CurrentStream()) return (NativeLoginOutcome.Unknown, NativeTabState.PeerRejected, null, null);
        var ticket = await _provider.LeaseSavedAfterVerificationAsync(peer, proof, CurrentStream, token)
            .ConfigureAwait(false);
        if (ticket == null) return (NativeLoginOutcome.Unknown, NativeTabState.SavedCredentialUnavailable, null, null);
        NativeSavedLogin result = default;
        try
        {
            if (!CurrentStream() || ticket.Binding != proof)
                return (NativeLoginOutcome.Unknown, NativeTabState.PeerRejected, null, null);
            result = await peer.AuthenticateSavedAsync(ticket, CurrentStream, token).ConfigureAwait(false);
            var state=result.Outcome switch
            {
                NativeLoginOutcome.SavedCredentialRejected => NativeTabState.AuthenticationRejected,
                _ when NativeRdpInitialNegotiation.ReadState(NativeRdpInitialNegotiation.ReadPeerOutcome(result.Outcome))
                    is { } negotiationState => negotiationState,
                NativeLoginOutcome.GraphicsDiagnosticComplete => NativeTabState.GraphicsDiagnosticComplete,
                NativeLoginOutcome.GraphicsCandidateUnavailable => NativeTabState.GraphicsCandidateUnavailable,
                _ => NativeTabState.Failed
            };
            return (result.Outcome, state, result.Session, result.Negotiated);
        }
        finally
        {
            try { await ticket.DisposeAsync().ConfigureAwait(false); }
            catch
            {
                if (result.Session != null) await result.Session.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }
}
