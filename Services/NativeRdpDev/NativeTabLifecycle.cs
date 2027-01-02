using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal enum NativeTabIntent { Manual, Auto, Reconnect, PasswordLogin, ScopedLogin }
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
    string? ReconnectRefusal = null, RdpSessionOperation.Session? ExistingLogin = null, bool ManualOpen = false)
{
    internal bool CanOfferPasswordLogin => ManualOpen && ExistingLogin != null;
}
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
    internal bool SameConnectionBinding(NativeTabApproval other) => Target == other.Target &&
        OwnerBinding == other.OwnerBinding && CredentialRevision == other.CredentialRevision &&
        PeerSha256 == other.PeerSha256 && Requested == other.Requested;
}
internal enum NativePeerOutcome { Unknown, Verified, TransientBeforeCredential, Rejected, GraphicsUnavailable, FirstPictureTimedOut,
    PicturePresentationFailed, InitialNegotiationFailed, NegotiationRejectedByServer, UnexpectedDataBeforeTls, NlaProtocolRequired }
internal enum NativeLoginOutcome { Unknown, Authenticated, SavedCredentialRejected, SizeMismatch, GraphicsDiagnosticComplete, GraphicsCandidateUnavailable,
    FirstPictureTimedOut, PicturePresentationFailed, CpuFirstPictureTimedOut, CpuPicturePresentationFailed, InitialNegotiationFailed,
    NegotiationRejectedByServer, UnexpectedDataBeforeTls, NlaProtocolRequired, GraphicsDecodeFailure, WindowsLoginRejected,
    AuthenticationOrActivationRejected }

internal static class NativeRdpInitialNegotiation
{
    // Payloads through 1.0.7 also reported unexpected pre-TLS data as 0x305.
    internal static NativeLoginOutcome ReadLoginOutcome(uint status) => status switch
    {
        0x305 => NativeLoginOutcome.InitialNegotiationFailed,
        0x307 => NativeLoginOutcome.AuthenticationOrActivationRejected,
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
internal enum NativeTabDisconnect { Unknown, TransportLost, Ended, GraphicsUnavailable, PicturePresentationFailed, Unsupported }
internal readonly record struct NativePeerProof(NativeTabApproval Approval, Guid TransportId, string PeerSha256)
{
    public override string ToString() => nameof(NativePeerProof);
}
internal readonly record struct NativePeerOpen(NativePeerOutcome Outcome, IVerifiedNativeRdpStream? Stream = null);
internal readonly record struct NativeSavedLogin(NativeLoginOutcome Outcome, INativeRdpConnection? Session = null,
    DevRdpRasterSize? Negotiated = null, bool VerifiedGraphicsFailure = false);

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
    RdpSessionOperation.Session? CurrentWindowsLogin => WindowsReconnectLogin;
    void CheckTransportHealth() { }
    void ConfirmSameStreamInput() { }
}
// Installed by reviewed first-party code only. Record is independently approved,
// exact to account/owner/endpoint/backend/current credential revision. Auto intent
// is not enrollment. Do not generate it from an untrusted listener's certificate.
internal interface IVerifiedNativeTabProvider
{
    bool HasGraphicsPolicy => false;
    TimeSpan StartupRecoveryWindow => TimeSpan.Zero;
    void BeginGraphicsSequence() { }
    bool TryNextGraphics() => false;
    bool TryContinueGraphics(NativeTabApproval approval) => false;
    NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact);
    NativeTabApproval? ReadBackgroundApproval(SoulLinkNativeTarget exact)=>
        ReadApproval(exact) is {PermitUnattended:true} authorized?authorized:null;
    Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval exact, CancellationToken ct);
    Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval exact, RdpSessionOperation.Session? expectedLogin, CancellationToken ct) =>
        VerifyPeerAsync(exact, ct);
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
    private static readonly TimeSpan InitialLoginDelay = TimeSpan.FromSeconds(5);
    private readonly object _lock = new();
    private readonly IVerifiedNativeTabProvider _provider;
    private readonly NativeTabFence _fence;
    private readonly SoulLinkNativeTarget _target;
    private readonly Func<bool> _current;
    private readonly Func<Func<bool>, CancellationToken, Task<bool>> _checkCurrentAsync;
    private readonly Func<bool> _allowAuto;
    private readonly Func<bool> _singleSession;
    private readonly Func<SoulLinkNativeTarget, bool> _canRetryLogin;
    private readonly StartupRdpQueue? _startupQueue;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<SoulLinkNativeTarget, RdpSessionOperation.Session?, RdpReconnectSession.Stage, RdpReconnectSession.Review> _inspectWindowsReconnect;
    private NativeTabStatus _status;
    private Task<NativeTabDisconnect>? _activePictureEnd;
    private TaskCompletionSource<Func<bool>?>? _pictureRecoveryRequest;
    private long _suppressRetryAtGeneration;
    private CancellationTokenSource? _cts;
    private Task? _run;
    private long _generation;
    private (NativeTabApproval Approval, RdpSessionOperation.Session Login)? _graphicsContinuation;
    // A roster match or a selected login is insufficient. Only a verified
    // interrupted stream can pin its own desktop for this tab.
    private (NativeTabApproval Approval, RdpSessionOperation.Session Login)? _interrupted;

    internal NativeTabLifecycle(IVerifiedNativeTabProvider provider, NativeTabFence fence, SoulLinkNativeTarget exact,
        Func<bool> current, Func<bool> allowAuto, Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<SoulLinkNativeTarget, RdpSessionOperation.Session?, RdpReconnectSession.Stage, RdpReconnectSession.Review>? inspectWindowsReconnect = null,
        Func<bool>? singleSession = null,
        Func<Func<bool>, CancellationToken, Task<bool>>? checkCurrentAsync = null,
        StartupRdpQueue? startupQueue = null, Func<SoulLinkNativeTarget, bool>? canRetryLogin = null)
    {
        (_provider, _fence, _target, _current, _allowAuto) = (provider, fence, exact, current, allowAuto);
        _checkCurrentAsync = checkCurrentAsync ?? ((check, token) => Task.FromResult(!token.IsCancellationRequested && check()));
        _delay = delay ?? ((time, ct) => Task.Delay(time, ct));
        _inspectWindowsReconnect = inspectWindowsReconnect ?? InspectWindowsReconnect;
        _singleSession = singleSession ?? RdpReconnectSession.SingleSessionPerUser;
        _startupQueue = startupQueue;
        _canRetryLogin = canRetryLogin ?? LocalLoginRetry.Allowed;
    }

    internal NativeTabStatus ReadStatus() { lock (_lock) return _status; }
    internal bool IsRunning { get { lock (_lock) return _run is { IsCompleted: false }; } }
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
        lock (_lock)
            if (!CanReserveLocked(generation, attempt) || _pictureRecoveryRequest == null) return false;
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

    internal bool TryStart(NativeTabIntent intent, RdpSessionOperation.Session? passwordLogin = null,
        RdpSessionOperation.Session? expectedLogin = null)
    {
        if (intent is not (NativeTabIntent.Manual or NativeTabIntent.Auto or NativeTabIntent.Reconnect or NativeTabIntent.PasswordLogin or NativeTabIntent.ScopedLogin))
            return false;
        if (intent == NativeTabIntent.PasswordLogin && (!_target.LocalDelivery || passwordLogin == null)) return false;
        if (intent != NativeTabIntent.PasswordLogin && passwordLogin != null) return false;
        if (expectedLogin != null && (intent != NativeTabIntent.Auto || !_target.LocalDelivery || expectedLogin.State != "Disc"))
            return false;
        lock (_lock)
        {
            if (_run is { IsCompleted: false }) return false;
            long generation = ++_generation;
            var cts = new CancellationTokenSource();
            _cts = cts;
            var login = _target.LocalDelivery && intent == NativeTabIntent.Reconnect
                ? _interrupted?.Login ?? _status.ExistingLogin : passwordLogin ?? expectedLogin;
            _status = new(generation, NativeTabState.Offline, ManualOpen: intent == NativeTabIntent.Manual);
            _run = Task.Run(() => Run(generation, intent, login, cts));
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
        string? reconnectRefusal = null, RdpSessionOperation.Session? existingLogin = null)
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
                    (_status.Generation == generation ? _status.PictureRecovery : NativePictureRecoveryReason.None),
                    reconnectRefusal, existingLogin, _status.ManualOpen && state != NativeTabState.Connected);
            }
        }
    }

    private async Task Run(long generation, NativeTabIntent intent, RdpSessionOperation.Session? selectedLogin,
        CancellationTokenSource owner)
    {
        var ct = owner.Token;
        try
        {
            bool background=intent==NativeTabIntent.Auto;
            bool manual = intent is NativeTabIntent.Manual or NativeTabIntent.Reconnect or NativeTabIntent.PasswordLogin;
            bool BackgroundAllowed() => (!manual || background) && Safe(_allowAuto);
            bool LocalCurrent() => !ct.IsCancellationRequested && !RdpSessionOperation.IsDesktopExiting && Safe(_current) &&
                (!background || Safe(_allowAuto));
            NativeTabApproval? ReadCurrent()=>background?_provider.ReadBackgroundApproval(_target):_provider.ReadApproval(_target);
            NativeTabApproval? approval = null;
            bool Current() => LocalCurrent() && Safe(() => ReadCurrent() == approval);
            if (intent != NativeTabIntent.Reconnect) _interrupted = null;
            bool OwnsOriginal(RdpSessionOperation.Session login) =>
                _interrupted is { } prior && approval != null && prior.Approval.SameConnectionBinding(approval) &&
                RdpReconnectSession.SameLogin(prior.Login, login);
            async Task<string?> PinDetached(RdpSessionOperation.Session login, CancellationToken token)
            {
                if (selectedLogin != null && !RdpReconnectSession.SameLogin(login, selectedLogin))
                    return "原 Windows 登录身份已变化，已停止重连。";
                if (login.State != "Disc")
                    return "这个 Windows 桌面仍在连接中，请先检查原客户端。原会话已保留。";
                // Automatic inspection has already required a unique off-console login for
                // the configured SID. Pin that identity even when no policy value is available.
                if (login.Id <= 0 || string.IsNullOrEmpty(login.OwnerSid) || login.LogonTime <= 0)
                    return "暂时无法核对原桌面的登录身份，请刷新会话列表后重试。";
                if (_interrupted != null && !OwnsOriginal(login))
                    return "原桌面的连接授权已变化，已停止重连。";
                // A scheduled login or command may also have a single-use permit.
                // Only a user gesture can use it to resume without a saved startup grant.
                bool CanResume()
                {
                    if (!Current() || approval is not { } grant || !grant.ValidFor(_target)) return false;
                    if (background) return grant.PermitUnattended;
                    return manual ? !grant.PermitUnattended : BackgroundAllowed() && ReadRecoveryApproval(grant) != null;
                }
                if (!await _checkCurrentAsync(() => Safe(CanResume), token).ConfigureAwait(false))
                    return manual ? "本次连接请求已失效，请重新点击「打开画面」。"
                        : "无法在后台恢复原桌面。请从账号页手动打开画面。";
                selectedLogin = login;
                return null;
            }
            if (!await _checkCurrentAsync(() =>
            {
                if (!LocalCurrent()) return false;
                approval = ReadCurrent();
                return true;
            }, ct).ConfigureAwait(false)) { Report(generation, NativeTabState.TargetChanged); return; }
            if (_target.LocalDelivery && intent == NativeTabIntent.Reconnect)
            {
                // A read-only review needs neither a dial grant nor a credential ticket.
                var review = await WaitForWindowsLoginAsync(selectedLogin, Current, ct, waitForDetach: true).ConfigureAwait(false);
                if (!await _checkCurrentAsync(Current, ct).ConfigureAwait(false)) { Report(generation, NativeTabState.TargetChanged); return; }
                var refusal = review.Session is { } detached ? await PinDetached(detached, ct).ConfigureAwait(false) :
                    review.NoLogin ? RdpReconnectSession.NoExistingLogin : review.Refusal ?? UncertainWindowsLogin;
                if (refusal != null)
                {
                    ApplicationLog.Write("RDP", $"画面重连保护 · {refusal} generation={generation}", _target.Profile);
                    Report(generation, NativeTabState.ReconnectBlocked, 1, reconnectRefusal: refusal, existingLogin: review.Session);
                    return;
                }
            }
            if (approval == null || !approval.ValidFor(_target) ||
                intent == NativeTabIntent.Auto && !approval.PermitUnattended)
            {
                Report(generation, NativeTabState.NeedsTargetApproval); return;
            }
            using var lease = _fence.Reserve(_target.AccountId);
            if (lease == null) { Report(generation, NativeTabState.AccountBusy); return; }
            bool graphicsStarted = false;
            bool ConfigureGraphics()
            {
                if (graphicsStarted) return true;
                graphicsStarted = true;
                if (intent == NativeTabIntent.PasswordLogin && _graphicsContinuation is { } continuation)
                {
                    if (selectedLogin == null || !RdpReconnectSession.SameLogin(continuation.Login, selectedLogin) ||
                        !continuation.Approval.SameConnectionBinding(approval) || !_provider.TryContinueGraphics(approval))
                        return false;
                }
                else _provider.BeginGraphicsSequence();
                _graphicsContinuation = null;
                return true;
            }
            var verifiedStreams = new System.Collections.Generic.HashSet<Guid>();
            bool retriedInitialLogin = false;
            for (int retry = 0; ; ++retry)
            {
                if (!await _checkCurrentAsync(Current, ct).ConfigureAwait(false)) { Report(generation, NativeTabState.TargetChanged); return; }
                int number = retry + 1;
                var final = await OpenAndOwn(approval, number, Current, generation, verifiedStreams, ct,
                    intent, selectedLogin, ConfigureGraphics, PinDetached).ConfigureAwait(false);
                if(ExitRequested(generation)) { Report(generation,NativeTabState.Stopped,number); return; }
                if (_target.LocalDelivery && !final.BeforeCredential && (final.GraphicsFailure || final.LiveGraphicsFailure) &&
                    final.WindowsLogin is { } original && await _checkCurrentAsync(Current, ct).ConfigureAwait(false))
                    _graphicsContinuation = (approval, original);
                // A manual open can own a managed desktop. A live recovery requires
                // a separate current background grant for the same connection.
                if (final.VerifiedLiveLoss && final.WindowsLogin is { } owned)
                    _interrupted = (approval, owned);
                bool resumeOriginal = false;
                NativeTabApproval? saved = null;
                bool manualRenderer = manual && final.GraphicsFailure && !approval.PermitUnattended &&
                    (!final.VerifiedLiveLoss || Safe(_singleSession));
                bool AllowRecovery() => (final.VerifiedLiveLoss || !manual || background) && Safe(_allowAuto);
                if ((final.VerifiedGraphicsFailure || final.VerifiedLiveLoss) && intent != NativeTabIntent.PasswordLogin && !ExitRequested(generation) &&
                    final.WindowsLogin is { LogonTime: > 0 } pinned && retry < Backoff.Length &&
                    await _checkCurrentAsync(() => Current() && (manualRenderer ||
                        AllowRecovery() && (saved = ReadRecoveryApproval(approval)) != null), ct).ConfigureAwait(false))
                {
                    bool RecoveryCurrent() => Current() && !ExitRequested(generation) &&
                        (manualRenderer || AllowRecovery() && Safe(() => ReadRecoveryApproval(approval) == saved));
                    bool ownsLogin = OwnsOriginal(pinned);
                    var detached = await WaitForDetachedAsync(pinned, RecoveryCurrent, ct, owned: ownsLogin).ConfigureAwait(false);
                    if (ExitRequested(generation)) { Report(generation, NativeTabState.Stopped, number); return; }
                    if (detached.Session is { State: "Disc" } match && RdpReconnectSession.SameLogin(match, pinned) &&
                        (ownsLogin || Safe(_singleSession)) && await _checkCurrentAsync(RecoveryCurrent, ct).ConfigureAwait(false))
                    {
                        if (saved != null)
                        {
                            approval = saved;
                            background = true;
                        }
                        selectedLogin = match;
                        resumeOriginal = true;
                        string action = final.VerifiedTransportLoss ? "传输中断 · 已核实原桌面断开，准备重连" : "画面故障 · 已核实原桌面断开，准备重连";
                        ApplicationLog.Write("RDP", $"{action} session={match.Id} attempt={number}", _target.Profile);
                    }
                    else if (final.VerifiedLiveLoss) final = final with { ReconnectRefusal = detached.Refusal ?? UncertainWindowsLogin };
                }
                if (_target.LocalDelivery && final.Retry && !resumeOriginal && (!final.BeforeCredential ||
                    intent == NativeTabIntent.PasswordLogin && !final.GraphicsFailure))
                    final = final with
                    {
                        Retry = false,
                        State = final.BeforeCredential ? final.State : final.Recovery == NativePictureRecoveryReason.None
                            ? NativeTabState.ReconnectBlocked : NativeTabState.PictureRecoveryStopped,
                        ReconnectRefusal = final switch
                        {
                            { BeforeCredential: true } or { ReconnectRefusal: not null } => final.ReconnectRefusal,
                            { WindowsLogin: null } => RdpReconnectSession.UnverifiedLoginRequiresRecovery,
                            { VerifiedLiveLoss: true } when retry == Backoff.Length =>
                                "已达到自动重连上限，请点「重连画面」检查原桌面。",
                            { GraphicsFailure: true } or { LiveGraphicsFailure: true } =>
                                "Windows 已登录，但画面解码或显示失败。已保留桌面。请在 RDP 设置的图形解码设备中选择 CPU，或使用 Windows 远程桌面连接。",
                            { VerifiedTransportLoss: true } =>
                                "RDP 传输中断，当前没有有效的后台重连授权。请点「重连画面」检查原桌面。",
                            _ => RdpReconnectSession.ExistingLoginRequiresRecovery
                        }
                    };
                if (final.InitialLoginFailed)
                    final = await ReviewInitialLoginAsync(retriedInitialLogin || retry == Backoff.Length, Current, ct).ConfigureAwait(false);
                if (final.ReconnectRefusal is { } refusal)
                    ApplicationLog.Write("RDP", $"画面重连保护 · {refusal} reason={final.Recovery} generation={generation} attempt={number}", _target.Profile);
                // A renderer change during startup belongs to this one open
                // operation. A dropped live connection still needs background consent.
                bool continuation = final.GraphicsFailure && (final.BeforeCredential || final.WindowsLogin != null) && !background;
                if (!final.Retry || retry == Backoff.Length || (!continuation && !await _checkCurrentAsync(BackgroundAllowed, ct).ConfigureAwait(false)))
                {
                    if (final.Recovery != NativePictureRecoveryReason.None)
                        ApplicationLog.Write("RDP", $"画面自动恢复已停止 · {RecoveryText(final.Recovery)}。请检查目标会话和首帧记录。reason={final.Recovery} generation={generation} attempt={number}", _target.Profile);
                    Report(generation, final.State, number, recovery: final.ReconnectRefusal == null ||
                        final.Recovery != NativePictureRecoveryReason.None ? final.Recovery : null,
                        reconnectRefusal: final.ReconnectRefusal, existingLogin: final.WindowsLogin);
                    return;
                }
                if (!continuation)
                {
                    NativeTabApproval? permitted = null;
                    if (!await _checkCurrentAsync(() => (permitted = ReadRecoveryApproval(approval)) != null, ct).ConfigureAwait(false) || permitted == null)
                    { Report(generation, final.State, number, recovery: final.Recovery); return; }
                    approval=permitted;
                    background=true;
                }
                if (final.GraphicsFailure || final.LiveGraphicsFailure)
                {
                    if (!await _checkCurrentAsync(Current, ct).ConfigureAwait(false) || !_provider.TryNextGraphics())
                    {
                        Report(generation, NativeTabState.PictureRecoveryStopped, number, recovery: final.Recovery,
                            reconnectRefusal: "没有可用的备用画面模式，已停止尝试。");
                        return;
                    }
                    if (resumeOriginal) _graphicsContinuation = null;
                }
                if (final.Recovery != NativePictureRecoveryReason.None)
                    ApplicationLog.Write("RDP", $"画面自动恢复排队 · {RecoveryText(final.Recovery)}，{Backoff[retry].TotalSeconds:0} 秒后重试。reason={final.Recovery} generation={generation} attempt={number} delay={Backoff[retry].TotalSeconds:0}s", _target.Profile);
                var delay = final.InitialLoginFailed ? InitialLoginDelay : Backoff[retry];
                if (final.InitialLoginFailed)
                {
                    retriedInitialLogin = true;
                    ApplicationLog.Write("RDP", $"首次登录未完成 · 未发现 Windows 登录，等待重试一次。generation={generation} attempt={number} delay={delay.TotalSeconds:0}s", _target.Profile);
                }
                Report(generation, NativeTabState.RetryWaiting, number, delay, recovery: final.Recovery);
                await _delay(delay, ct).ConfigureAwait(false);
                if (intent == NativeTabIntent.Auto && selectedLogin == null && _startupQueue != null &&
                    (final.InitialLoginFailed || final.BeforeCredential))
                    await _startupQueue.WaitForTurnAsync(ct).ConfigureAwait(false);
                if (ExitRequested(generation)) { Report(generation, NativeTabState.Stopped, number); return; }
                if (!await _checkCurrentAsync(() => Current() && (continuation || BackgroundAllowed()), ct).ConfigureAwait(false)) { Report(generation, NativeTabState.TargetChanged); return; }
                if (retriedInitialLogin && selectedLogin == null && !Safe(() => _canRetryLogin(_target)))
                {
                    const string reason = "等待期间无法确认账号可安全登录，已停止重试。";
                    ApplicationLog.Write("RDP", $"{reason} generation={generation} attempt={number}", _target.Profile);
                    Report(generation, NativeTabState.Failed, number, reconnectRefusal: reason);
                    return;
                }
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

    // Only a verified, unattended first login with no original desktop may
    // reach this point. The previous stream has already released its ticket.
    private async Task<AttemptEnd> ReviewInitialLoginAsync(bool exhausted, Func<bool> current, CancellationToken ct)
    {
        if (exhausted)
            return new(NativeTabState.Failed, false, ReconnectRefusal: "首次登录已达到重试上限，请核对账号和 Windows 登录状态。");
        var review = await WaitForWindowsLoginAsync(null, current, ct).ConfigureAwait(false);
        if (!review.NoLogin)
            return new(NativeTabState.ReconnectBlocked, false, WindowsLogin: review.Session,
                ReconnectRefusal: review.Refusal ?? RdpReconnectSession.ExistingLoginRequiresRecovery);
        if (!Safe(() => _canRetryLogin(_target)))
            return new(NativeTabState.Failed, false, ReconnectRefusal: "无法确认本机账号可安全重试，请核对账号状态和保存的凭据。");
        return new(NativeTabState.Failed, true, InitialLoginFailed: true);
    }

    private NativeTabApproval? ReadRecoveryApproval(NativeTabApproval approval) =>
        _provider.ReadBackgroundApproval(_target) is { PermitUnattended: true } permitted && permitted.ValidFor(_target) &&
        (approval.PermitUnattended ? permitted == approval : permitted.SameConnectionBinding(approval)) ? permitted : null;

    private static RdpReconnectSession.Review InspectWindowsReconnect(SoulLinkNativeTarget target, RdpSessionOperation.Session? expected,
        RdpReconnectSession.Stage stage) => RdpReconnectSession.Inspect(target.Profile, target.Login, expected?.Id ?? 0, stage, expected);

    private const string UncertainWindowsLogin = "等待 Windows 登录会话就绪超时，请刷新会话列表后重试。";
    private const string UncertainSingleSession = "无法确认 Windows 单会话策略，已保留原桌面。";

    private Task<RdpReconnectSession.Review> WaitForDetachedAsync(RdpSessionOperation.Session pinned,
        Func<bool> fresh, CancellationToken cancellationToken, TimeSpan? limit = null, bool owned = false) =>
        RdpReconnectSession.WaitAsync(
            () => owned || Safe(_singleSession) ? _inspectWindowsReconnect(_target, pinned, RdpReconnectSession.Stage.Disconnected)
                : new(null, UncertainSingleSession),
            fresh, "尚未确认原 Windows 桌面已断开，请检查原客户端后重试。", cancellationToken, limit, _checkCurrentAsync);

    private async Task<RdpReconnectSession.Review> WaitForWindowsLoginAsync(RdpSessionOperation.Session? expected,
        Func<bool> fresh, CancellationToken cancellationToken, bool waitForDetach = false)
    {
        var pinned = expected;
        bool sawUnverifiedCandidate = false;
        RdpReconnectSession.Review Check()
        {
            var result = _inspectWindowsReconnect(_target, pinned, RdpReconnectSession.Stage.Automatic);
            if (result.NoLogin && (sawUnverifiedCandidate || pinned != null))
                return new(null, "等待期间无法确认原 Windows 登录仍存在，请刷新会话列表。");
            pinned ??= result.PendingLogin;
            sawUnverifiedCandidate |= result.UnverifiedCandidate;
            return result;
        }
        var review = await RdpReconnectSession.WaitAsync(Check, fresh, UncertainWindowsLogin, cancellationToken,
            checkCurrentAsync: _checkCurrentAsync).ConfigureAwait(false);
        if (waitForDetach && review.Session is { State: "Active" } active && Safe(_singleSession))
            return await WaitForDetachedAsync(active, fresh, cancellationToken, TimeSpan.FromMilliseconds(750)).ConfigureAwait(false);
        return review;
    }

    private readonly record struct AttemptEnd(NativeTabState State, bool Retry, NativePictureRecoveryReason Recovery = default,
        RdpSessionOperation.Session? WindowsLogin = null, string? ReconnectRefusal = null, bool BeforeCredential = false,
        bool GraphicsFailure = false, bool LiveGraphicsFailure = false, bool VerifiedGraphicsFailure = false,
        bool VerifiedLiveLoss = false, bool InitialLoginFailed = false)
    {
        internal bool VerifiedTransportLoss => VerifiedLiveLoss && Recovery == NativePictureRecoveryReason.None;
    }

    private static AttemptEnd PictureIssue(NativePictureRecoveryReason reason, RdpSessionOperation.Session? login = null) =>
        new(NativeTabState.PictureRecoveryStopped, true, reason, login);

    private static AttemptEnd FirstPictureIssue(SoulLinkNativeTarget target, NativePictureRecoveryReason reason) =>
        target.LocalDelivery
            ? new(NativeTabState.PictureRecoveryStopped, false, reason, ReconnectRefusal:
                "未能确认首帧，已停止自动重连，避免重复创建 Windows 会话。请检查该用户的会话和远程桌面日志。")
            : PictureIssue(reason);

    private async Task<AttemptEnd> OpenAndOwn(NativeTabApproval approval, int number,
        Func<bool> current, long generation, System.Collections.Generic.HashSet<Guid> verifiedStreams, CancellationToken lifetime,
        NativeTabIntent intent, RdpSessionOperation.Session? reconnectLogin, Func<bool> configureGraphics,
        Func<RdpSessionOperation.Session, CancellationToken, Task<string?>> pinDetached)
    {
        using var bootstrap = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        bootstrap.CancelAfter(AttemptBudget);
        var token = bootstrap.Token;
        bool Fresh() => !token.IsCancellationRequested && current();
        // The tab, auto-connect setting and enrollment are UI-owned. Queue one
        // live check under the attempt deadline, including after the first frame.
        // The synchronous predicate remains mandatory at credential handoff.
        Task<bool> CheckFreshAsync() => _checkCurrentAsync(Fresh, token);
        bool checkReconnect = _target.LocalDelivery;
        RdpReconnectSession.Review InspectReconnect(RdpReconnectSession.Stage stage) => _inspectWindowsReconnect(_target, reconnectLogin, stage);
        const string replacedLogin = "未确认新画面仍属于原 Windows 登录，已停止自动重连。";
        static AttemptEnd Blocked(string reason, RdpSessionOperation.Session? login = null) =>
            new(NativeTabState.ReconnectBlocked, false, WindowsLogin: login, ReconnectRefusal: reason);
        // Reopening a tab can race the previous transport leaving WTSConnected.
        // Retry only the local inspection, before opening a new peer or sending a credential.
        // A new tab resets the retry counter. Check on every local open, including
        // manual clicks and startup, and pin the observed login across peer verification.
        // Run already reviewed and pinned the first manual reconnect. Never carry
        // that snapshot across a retry, peer verification or credential handoff.
        bool reviewed = intent == NativeTabIntent.Reconnect && number == 1 && reconnectLogin != null;
        if (checkReconnect && !reviewed)
        {
            var review = await WaitForWindowsLoginAsync(reconnectLogin, Fresh, token,
                waitForDetach: intent == NativeTabIntent.Manual && number == 1).ConfigureAwait(false);
            if (!await CheckFreshAsync().ConfigureAwait(false)) return new(NativeTabState.TargetChanged, false);
            if (review.Session == null && !review.NoLogin) return Blocked(review.Refusal ?? UncertainWindowsLogin);
            if (review.Session is { } existing)
            {
                if (intent != NativeTabIntent.PasswordLogin)
                {
                    if (number > 1 && reconnectLogin == null)
                        return Blocked(RdpReconnectSession.ExistingLoginRequiresRecovery, existing);
                    if (await pinDetached(existing, token).ConfigureAwait(false) is { } refusal) return Blocked(refusal, existing);
                    reconnectLogin = existing;
                    ApplicationLog.Write("RDP", $"恢复已断开的桌面 · session={existing.Id} attempt={number}", _target.Profile);
                }
                if (reconnectLogin == null || !RdpReconnectSession.SameLogin(existing, reconnectLogin))
                    return Blocked(replacedLogin);
            }
            else if (reconnectLogin != null || intent == NativeTabIntent.PasswordLogin)
                return Blocked(RdpReconnectSession.NoExistingLogin);
        }
        if (!await CheckFreshAsync().ConfigureAwait(false)) return new(NativeTabState.TargetChanged, false);
        if (!configureGraphics())
            return Blocked("图形配置已变化或备用画面模式已用尽。请检查账号的图形设置，再从账号的「打开画面」重新应用设置。");
        Report(generation, NativeTabState.CheckingPeer, number, requested: approval.Requested);
        var opened = await _provider.VerifyPeerAsync(approval, reconnectLogin, token).ConfigureAwait(false);
        await using var peer = opened.Stream;
        if (!await CheckFreshAsync().ConfigureAwait(false)) return new(NativeTabState.TargetChanged, false);
        if (opened.Outcome == NativePeerOutcome.TransientBeforeCredential && peer == null)
            return new(NativeTabState.Failed, true, BeforeCredential: true);
        if (opened.Outcome == NativePeerOutcome.FirstPictureTimedOut)
            return FirstPictureIssue(approval.Target, NativePictureRecoveryReason.FirstFrameTimeout);
        if (opened.Outcome == NativePeerOutcome.PicturePresentationFailed)
            return FirstPictureIssue(approval.Target, NativePictureRecoveryReason.PresentationFailed);
        if (opened.Outcome == NativePeerOutcome.GraphicsUnavailable)
            return new(NativeTabState.GraphicsCandidateUnavailable, _provider.HasGraphicsPolicy,
                BeforeCredential: true, GraphicsFailure: _provider.HasGraphicsPolicy);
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
            var review = await WaitForWindowsLoginAsync(reconnectLogin, Fresh, token).ConfigureAwait(false);
            if (!await CheckFreshAsync().ConfigureAwait(false)) return new(NativeTabState.TargetChanged, false);
            if (review.Session == null && !review.NoLogin)
                return Blocked(review.Refusal ?? UncertainWindowsLogin);
            if (reconnectLogin == null && review.Session is { } existing)
                return Blocked(RdpReconnectSession.ExistingLoginRequiresRecovery, existing);
            if (reconnectLogin != null &&
                (review.Session == null || !RdpReconnectSession.SameLogin(review.Session, reconnectLogin) ||
                 intent != NativeTabIntent.PasswordLogin && await pinDetached(review.Session, token).ConfigureAwait(false) != null))
                return Blocked("连接期间 Windows 登录已变化，已停止连接，请刷新会话列表。");
        }

        Report(generation, NativeTabState.Authenticating, number);
        // A credential lease can outlive the preceding roster check. Never switch from
        // a cold login to a resume (or vice versa) while waiting for the ticket.
        async Task<bool> VerifyLoginBeforeUse()
        {
            var review = await WaitForWindowsLoginAsync(reconnectLogin, Fresh, token).ConfigureAwait(false);
            if (reconnectLogin == null) return review.NoLogin;
            if (review.Session is not { } same || !RdpReconnectSession.SameLogin(same, reconnectLogin)) return false;
            if (intent == NativeTabIntent.PasswordLogin)
                return same.State == "Disc" || same.State == reconnectLogin.State;
            return await pinDetached(same, token).ConfigureAwait(false) == null;
        }
        var login = await UseSaved(approval, peer, proof, Fresh, token,
            checkReconnect ? VerifyLoginBeforeUse : null).ConfigureAwait(false);
        await using var connected = login.Session;
        if (!await CheckFreshAsync().ConfigureAwait(false)) return new(NativeTabState.TargetChanged, false);
        if (login.Outcome == NativeLoginOutcome.WindowsLoginRejected) return Blocked(replacedLogin);
        if (login.Outcome == NativeLoginOutcome.AuthenticationOrActivationRejected && connected == null &&
            checkReconnect && reconnectLogin == null && intent == NativeTabIntent.Auto && approval.PermitUnattended)
            return new(NativeTabState.Failed, false, InitialLoginFailed: true);
        if (login.Outcome == NativeLoginOutcome.GraphicsDecodeFailure && connected == null && checkReconnect)
        {
            // The native owner has retired the failed transport. Capture a unique
            // local login, then require the very same detached login before redial.
            var captured = await RdpReconnectSession.WaitAsync(() => InspectReconnect(RdpReconnectSession.Stage.Capture),
                Fresh, UncertainWindowsLogin, token, checkCurrentAsync: _checkCurrentAsync).ConfigureAwait(false);
            if (!await CheckFreshAsync().ConfigureAwait(false)) return new(NativeTabState.TargetChanged, false);
            if (captured.Session is not { } original ||
                reconnectLogin != null && !RdpReconnectSession.SameLogin(original, reconnectLogin))
                return Blocked(captured.Refusal ?? replacedLogin);
            return PictureIssue(NativePictureRecoveryReason.PresentationFailed, original) with
                { GraphicsFailure = true, VerifiedGraphicsFailure = login.VerifiedGraphicsFailure };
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
            RdpReconnectSession.Review VerifyOriginal()
            {
                var review = InspectReconnect(RdpReconnectSession.Stage.Active);
                if (review.Session == null) return review;
                if (connected.Disconnected.IsCompleted) return new(null, replacedLogin);
                if (connected.CurrentWindowsLogin is not { } actual) return default;
                return actual is { State: "Active", Protocol: 2 } && RdpReconnectSession.SameLogin(actual, reconnectLogin) &&
                    RdpReconnectSession.SameLogin(review.Session, reconnectLogin) &&
                    (connected.WindowsReconnectLogin is not { } first || RdpReconnectSession.SameLogin(first, reconnectLogin))
                    ? review : new(null, replacedLogin);
            }
            var review = await RdpReconnectSession.WaitAsync(VerifyOriginal, Fresh, replacedLogin, token, checkCurrentAsync: _checkCurrentAsync).ConfigureAwait(false);
            if (!await CheckFreshAsync().ConfigureAwait(false)) return new(NativeTabState.TargetChanged, false);
            if (review.Session == null) return Blocked(review.Refusal ?? replacedLogin);
            connected.ConfirmSameStreamInput();
        }
        // Some transports have no Windows session hint on the first frame.
        // Resolve the user while this authenticated stream is still live. Never
        // infer the original login from a disconnected replacement afterwards.
        RdpSessionOperation.Session? activeByName = null;
        if (checkReconnect && reconnectLogin == null && connected.WindowsReconnectLogin == null &&
            !connected.Disconnected.IsCompleted)
        {
            var candidate = InspectReconnect(RdpReconnectSession.Stage.Active).Session;
            if (!connected.Disconnected.IsCompleted && candidate is { State: "Active", Protocol: 2 } &&
                (connected.CurrentWindowsLogin is not { } currentOwner || RdpReconnectSession.SameLogin(candidate, currentOwner)))
                activeByName = candidate;
        }
        _interrupted = null;
        RdpSessionOperation.Session? OriginalLogin() => connected.WindowsReconnectLogin ?? reconnectLogin;
        bootstrap.CancelAfter(Timeout.InfiniteTimeSpan);
        // The production provider returns only after the exact named login and
        // independently bounded first bitmap were verified; observe this same owner.
        var disconnected = connected.Disconnected;
        long firstPicture = TimeProvider.System.GetTimestamp();
        var wakeRequest = new TaskCompletionSource<Func<bool>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Func<bool>?>? pendingWake = wakeRequest.Task;
        var previousRecovery = ReadStatus().PictureRecovery;
        Report(generation, NativeTabState.Connected, number, negotiated: connected.NegotiatedSize, pictureEnd: disconnected,
            pictureRequest: intent == NativeTabIntent.Auto ? wakeRequest : null, recovery: NativePictureRecoveryReason.None);
        string connectionLabel = previousRecovery == NativePictureRecoveryReason.None ? "RDP 已连接" : "画面自动恢复已确认新连接首帧";
        ApplicationLog.Write("RDP", $"{connectionLabel} · generation={generation} attempt={number}", _target.Profile);
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        while (!disconnected.IsCompleted)
        {
            // One outstanding check per tab. A closing tab or a lost stream
            // must not wait behind a busy UI, or post stale work on reconnect.
            var validity = _checkCurrentAsync(current, pending.Token);
            if (!validity.IsCompleted && await Task.WhenAny(validity, disconnected).ConfigureAwait(false) == disconnected)
            {
                pending.Cancel();
                break;
            }
            if (!await validity.ConfigureAwait(false)) return new(NativeTabState.TargetChanged, false);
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
                if (!_target.LocalDelivery &&
                    await _checkCurrentAsync(() => !ExitRequested(generation) && current() && Safe(_allowAuto) &&
                        Safe(() => ReadRecoveryApproval(approval) != null) && (stillExpected == null || Safe(stillExpected)), lifetime).ConfigureAwait(false) &&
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
            else
            {
                await check.ConfigureAwait(false);
                connected.CheckTransportHealth();
            }
        }
        var ended = await disconnected.WaitAsync(lifetime).ConfigureAwait(false);
        string detail = ended switch
        {
            NativeTabDisconnect.TransportLost => "RDP 传输已断开",
            NativeTabDisconnect.Unsupported => "RDP 接收中断 · Unsupported (0x5)",
            NativeTabDisconnect.GraphicsUnavailable => "RDP 图形输出不可用",
            NativeTabDisconnect.PicturePresentationFailed => "RDP 呈现已确认失败",
            NativeTabDisconnect.Ended => "RDP 连接已结束",
            _ => "RDP 连接结束原因未确认"
        };
        ApplicationLog.Write("RDP", $"{detail} · generation={generation} attempt={number}", _target.Profile);
        // Unsupported ends the reader, not the Windows logon. Reuse the
        // bounded transport recovery, never start a new login for this stop.
        if (ended == NativeTabDisconnect.Unsupported && !checkReconnect)
            return new(NativeTabState.Stopped, false);
        if (ended is NativeTabDisconnect.TransportLost or NativeTabDisconnect.Unsupported or
            NativeTabDisconnect.GraphicsUnavailable or NativeTabDisconnect.PicturePresentationFailed)
        {
            // The requested login alone cannot establish which desktop this
            // stream owned. Its first proof and any later proof must agree.
            var original = connected.WindowsReconnectLogin ??
                (ended == NativeTabDisconnect.Unsupported ? activeByName : null);
            bool verified = checkReconnect && connected.Binding == proof &&
                (ended != NativeTabDisconnect.Unsupported || activeByName == null ||
                    original != null && RdpReconnectSession.SameLogin(activeByName, original)) &&
                original is { Id: > 0, OwnerSid.Length: > 0, LogonTime: > 0, Protocol: 2, State: "Active" } &&
                (reconnectLogin == null || RdpReconnectSession.SameLogin(original, reconnectLogin)) &&
                (connected.CurrentWindowsLogin is not { } currentLogin || RdpReconnectSession.SameLogin(currentLogin, original));
            if (ended is NativeTabDisconnect.TransportLost or NativeTabDisconnect.Unsupported)
                return await _checkCurrentAsync(current, lifetime).ConfigureAwait(false)
                    ? new(NativeTabState.Failed, true, WindowsLogin: verified ? original : null, VerifiedLiveLoss: verified)
                    : new(NativeTabState.Stopped, false);
            if (!verified && ended == NativeTabDisconnect.GraphicsUnavailable && !_provider.HasGraphicsPolicy)
                return new(NativeTabState.GraphicsCandidateUnavailable, false);
            // Never extend a permit or turn a manual gesture into unattended access.
            // The provider independently limits transitions and rechecks the original binding.
            var window = _provider.StartupRecoveryWindow;
            bool startup = verified && _provider.HasGraphicsPolicy && ended == NativeTabDisconnect.GraphicsUnavailable &&
                intent is (NativeTabIntent.Manual or NativeTabIntent.Reconnect) &&
                !approval.PermitUnattended &&
                window > TimeSpan.Zero && window <= TimeSpan.FromSeconds(5) &&
                TimeProvider.System.GetElapsedTime(firstPicture) <= window;
            return PictureIssue(NativePictureRecoveryReason.PresentationFailed, verified ? original : null) with
                { GraphicsFailure = startup, LiveGraphicsFailure = !startup && _provider.HasGraphicsPolicy, VerifiedLiveLoss = verified };
        }
        return new(NativeTabState.Stopped, false);
    }

    private async Task<(NativeLoginOutcome Outcome, NativeTabState State, INativeRdpConnection? Session, DevRdpRasterSize? Negotiated, bool VerifiedGraphicsFailure)> UseSaved(
        NativeTabApproval approval, IVerifiedNativeRdpStream peer, NativePeerProof proof, Func<bool> fresh,
        CancellationToken token, Func<Task<bool>>? verifyLogin)
    {
        bool CurrentStream() => fresh() && peer.Proof == proof && proof.Approval == approval;
        if (!await _checkCurrentAsync(CurrentStream, token).ConfigureAwait(false)) return (NativeLoginOutcome.Unknown, NativeTabState.PeerRejected, null, null, false);
        var ticket = await _provider.LeaseSavedAfterVerificationAsync(peer, proof, CurrentStream, token)
            .ConfigureAwait(false);
        if (ticket == null) return (NativeLoginOutcome.Unknown, NativeTabState.SavedCredentialUnavailable, null, null, false);
        NativeSavedLogin result = default;
        try
        {
            if (verifyLogin != null && !await verifyLogin().ConfigureAwait(false))
                return (NativeLoginOutcome.WindowsLoginRejected, NativeTabState.ReconnectBlocked, null, null, false);
            if (!await _checkCurrentAsync(CurrentStream, token).ConfigureAwait(false) || ticket.Binding != proof)
                return (NativeLoginOutcome.Unknown, NativeTabState.PeerRejected, null, null, false);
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
            return (result.Outcome, state, result.Session, result.Negotiated, result.VerifiedGraphicsFailure);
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
