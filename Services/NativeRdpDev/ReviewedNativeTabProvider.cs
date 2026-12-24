using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using SoulLink.Models;

namespace SoulLink.Services;

internal sealed class ReviewedNativeTabPresentation(NativeDeferredEnrollment enrollment,
    Func<SoulLinkNativeTarget,(string? Device,RdpGraphicsCodecMode Codec)>? readGraphics=null) : IVerifiedNativeTabPresentation
{
    public NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact)=>enrollment.ReadApproval(exact);
    public IVerifiedNativeTabProvider Bind(SoulLinkNativeTarget exact,ContentControl presentation)
    {
#if NATIVE_RDP_CONNECTION_WORKER
        // Standalone graphics probes keep their intentionally separate entry.
        if(!A3TabGraphicsDiagnosticProbeRequested())
            return new NativeRdpWorkerProvider(enrollment,exact,presentation,readGraphics);
#endif
        return new ReviewedNativeTabProvider(enrollment,exact,presentation,readGraphics);
    }

#if NATIVE_RDP_CONNECTION_WORKER
    private static bool A3TabGraphicsDiagnosticProbeRequested()
    {
#if NATIVE_A3_TAB_GFX_DIAGNOSTIC
        string option="--"+A3TabGraphicsDiagnostic.OptionName;
        foreach(string argument in Environment.GetCommandLineArgs())
            if(argument==option || argument.StartsWith(option+"=",StringComparison.Ordinal))return true;
#endif
        return false;
    }
#endif
}

internal sealed class ReviewedNativeTabProvider(NativeDeferredEnrollment enroll,SoulLinkNativeTarget exact,ContentControl mount,
    Func<SoulLinkNativeTarget,(string? Device,RdpGraphicsCodecMode Codec)>? readGraphics=null)
    : IVerifiedNativeTabProvider
{
    public NativeTabApproval? ReadApproval(SoulLinkNativeTarget request)=>request==exact?enroll.ReadApproval(exact):null;
    public NativeTabApproval? ReadBackgroundApproval(SoulLinkNativeTarget request)=>request==exact?enroll.ReadStartupApproval(exact):null;
    private bool CurrentApproval(NativeTabApproval plan)=>
        (plan.PermitUnattended?ReadBackgroundApproval(exact):ReadApproval(exact))==plan;

    public Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval approval,CancellationToken ct) =>
        VerifyPeerAsync(approval,null,ct);

    public async Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval approval,
        RdpSessionOperation.Session? expectedLogin,CancellationToken ct)
    {
        if(approval.Target!=exact || ct.IsCancellationRequested || !enroll.TryBeginDial(approval,out var evidence))
        {
            if(approval.PermitUnattended)ApplicationLog.Write("rdp-native-startup","pre-dial-current-approval-refused");
            return new(NativePeerOutcome.Rejected);
        }
        var pending=new OwnedStream(enroll,approval,evidence,mount,ct,expectedLogin
#if NATIVE_A3_RETAINED_GPU
            ,A3TabGraphicsDiagnostic.SupportsSavedGpuScope(exact)?readGraphics?.Invoke(exact)??default:default
#endif
            );
        bool keep=false;
        try
        {
            var proof=await pending.ReadProofAsync(ct).ConfigureAwait(false);
            if(proof is {} live && live.Approval==approval && CurrentApproval(approval) && !ct.IsCancellationRequested)
            {
                keep=true;
                return new(NativePeerOutcome.Verified,pending);
            }
            var end=await pending.EndAsync().ConfigureAwait(false);
            return new(end.Peer);
        }
        finally{if(!keep)await pending.DisposeAsync().ConfigureAwait(false);}
    }

    public Task<INativeRdpCredentialTicket?> LeaseSavedAfterVerificationAsync(IVerifiedNativeRdpStream stream,NativePeerProof proof,
        Func<bool> current,CancellationToken ct)
    {
        if(stream is not OwnedStream owned || owned.Proof!=proof || proof.Approval.Target!=exact ||
            ct.IsCancellationRequested || !current() || !CurrentApproval(proof.Approval) ||
            enroll.Current(exact) is not {} live || live.CredentialRevision!=proof.Approval.CredentialRevision ||
            live.Owner!=proof.Approval.OwnerBinding)
            return Task.FromResult<INativeRdpCredentialTicket?>(null);
        // Reading the original secret is deferred; the ticket only closes over the exact
        // current credential getter, and owns a new one-shot context for this transport.
        return Task.FromResult<INativeRdpCredentialTicket?>(new Ticket(owned,proof,new(live.ConsumeExisting,current)));
    }

    private sealed class Ticket(OwnedStream owner,NativePeerProof scope,ExistingRdpCredentialContext credentials) : INativeRdpCredentialTicket
    {
        private int _armed;
        public NativePeerProof Binding=>scope;
        internal bool Authorize(OwnedStream self,NativeDeferredCredentialGate gate,Func<bool> current) =>
            owner==self && Interlocked.CompareExchange(ref _armed,1,0)==0 &&
            gate.Authorize(scope,credentials,current);
        public ValueTask DisposeAsync(){credentials.Close();return ValueTask.CompletedTask;}
    }

    private readonly record struct Terminal(NativePeerOutcome Peer,NativeSavedLogin Login);

    private sealed class OwnedStream : IVerifiedNativeRdpStream
    {
        private readonly NativeDeferredEnrollment _enroll;
        private readonly NativeTabApproval _plan;
        private readonly DeferredPeerEvidence _evidence;
        private readonly ContentControl _mount;
        private readonly CancellationTokenSource _lifetime;
        private readonly NativeDeferredCredentialGate _gate;
        private readonly NativeTabConnectTiming? _timing;
        private readonly Guid _attempt;
        private readonly RdpSessionOperation.Session? _expectedLogin;
#if NATIVE_A3_RETAINED_GPU
        private readonly (string? Device,RdpGraphicsCodecMode Codec) _graphics;
#endif
        private readonly Task<Terminal> _work;
        private int _returned,_disposed,_auth;
        private NativePeerProof _proof;
        public NativePeerProof Proof=>_proof;

        internal OwnedStream(NativeDeferredEnrollment enroll,NativeTabApproval plan,DeferredPeerEvidence evidence,
            ContentControl mount,CancellationToken caller,RdpSessionOperation.Session? expectedLogin
#if NATIVE_A3_RETAINED_GPU
            ,(string? Device,RdpGraphicsCodecMode Codec) graphics
#endif
            )
        {
            (_enroll,_plan,_evidence,_mount)=(enroll,plan,evidence,mount);
            _expectedLogin=expectedLogin;
#if NATIVE_A3_RETAINED_GPU
            _graphics=graphics;
#endif
            _lifetime=CancellationTokenSource.CreateLinkedTokenSource(caller);
            Guid attempt=Guid.NewGuid();
            _gate=new(plan,attempt,_lifetime.Token);
            _timing=NativeTabConnectTiming.Create(attempt);
            _attempt=attempt;
            _work=Task.Run(Run);
        }

        internal async Task<NativePeerProof?> ReadProofAsync(CancellationToken ct)
        {
            var v=await _gate.ReadHeldPeerAsync(ct).ConfigureAwait(false);
            if(v!=null)
            {
                _proof=v.Value;
                _timing?.Record(NativeTabConnectStage.PeerVerified);
            }
            return v;
        }
        internal Task<Terminal> EndAsync()=>_work;
        private bool Current()=>!_lifetime.IsCancellationRequested && _enroll.TryPeer(_plan,out var current) && current==_evidence;

        public async Task<NativeSavedLogin> AuthenticateSavedAsync(INativeRdpCredentialTicket ticket,Func<bool> current,CancellationToken ct)
        {
            if(ticket is not Ticket aligned || aligned.Binding!=_proof || Interlocked.CompareExchange(ref _auth,1,0)!=0 ||
                ct.IsCancellationRequested || !Fresh() || !aligned.Authorize(this,_gate,Fresh))return default;
            var done=await _work.ConfigureAwait(false);
            if(done.Login.Session==null || !Fresh())return done.Login with{Session=null};
            if(Interlocked.CompareExchange(ref _returned,1,0)!=0)return default;
            return done.Login;
            bool Fresh()=>!ct.IsCancellationRequested && current() && Current();
        }

        private async Task<Terminal> Run()
        {
            var token=_lifetime.Token;
            A3PinnedNativeBundle? bundle=null;
            IDevEnduranceSession? owned=null;
            nint pending=0;
            bool transferred=false,retainedGfx=false;
            string retainedStage="preflight";
            try
            {
                if(!Current())return new(NativePeerOutcome.Rejected,default);
                var target=_plan.Target;
                var slot=NativeDeferredEnrollment.Slot(target);
                bundle=A3PinnedNativeBundle.OpenDeferred(_enroll.PackageRoot,slot);
                // Re-read the configured certificate or independently verified local scope.
                // The held TLS connection must match before credentials become available.
                if(bundle==null || bundle.SnapshotDeferredPeer(target)!=_evidence || !Current())
                {
                    if(_plan.PermitUnattended)ApplicationLog.Write("rdp-native-startup","pre-dial-peer-proof-refused");
                    return new(NativePeerOutcome.Rejected,default);
                }
#if NATIVE_A3_TAB_GFX_DIAGNOSTIC
#if NATIVE_A3_RETAINED_GPU
                var gpuChoice=A3TabGraphicsDiagnostic.ReadRetainedGpu(_plan,_graphics.Device,_graphics.Codec);
                bool requireGpu=_plan.PermitUnattended && A3TabGraphicsDiagnostic.RequiresSavedGpuAtStartup(target,_graphics.Device);
                if(requireGpu && gpuChoice==null)
                {
                    ApplicationLog.Write("rdp-native-startup",$"gfx_gpu attempt={_attempt:N} stage=startup-gpu-choice-unavailable");
                    return new(NativePeerOutcome.GraphicsUnavailable,NativeGpuTabConnection.Fallback);
                }
#endif
                retainedGfx=A3TabGraphicsDiagnostic.TryClaimRetainedCpu(_plan);
                if(retainedGfx)
                {
                    var retained=A3PinnedNativeBundle.OpenA3TabGraphicsProbe(_enroll.PackageRoot,renderedCpu:true);
                    if(retained==null || retained.SnapshotDeferredPeer(target)!=_evidence || !Current())
                    {
                        retained?.Dispose();
                        ApplicationLog.Write("rdp-native-startup",$"gfx_retained attempt={_attempt:N} stage=preflight-rejected");
                        return new(NativePeerOutcome.Rejected,default);
                    }
                    bundle.Dispose();
                    bundle=retained;
                }
#endif
                _timing?.Record(NativeTabConnectStage.ListenerReady);
                Socket transport;
                using(var dial=CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    dial.CancelAfter(TimeSpan.FromSeconds(4));
                    try
                    {
                        if(_plan.PermitUnattended)ApplicationLog.Write("rdp-native-startup","verified-target-dial-started");
                        transport=await NativeRdpTargetConfiguration.ConnectAsync(target,dial.Token).ConfigureAwait(false);
                        _timing?.Record(NativeTabConnectStage.TcpConnected);
                    }
                    catch(OperationCanceledException) when(!token.IsCancellationRequested && dial.IsCancellationRequested)
                    {return new(NativePeerOutcome.TransientBeforeCredential,default);}
                    catch(SocketException e) when(e.SocketErrorCode is SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.NetworkDown or SocketError.ConnectionReset)
                    {return new(NativePeerOutcome.TransientBeforeCredential,default);}
                }
                using var socket=transport;
                if(!Current())return new(NativePeerOutcome.Rejected,default);
#if NATIVE_A3_TAB_GFX_DIAGNOSTIC
                if(A3TabGraphicsDiagnostic.TryClaimRenderedCpu(_plan))
                {
                    using var diagnostic=A3PinnedNativeBundle.OpenA3TabGraphicsProbe(_enroll.PackageRoot,renderedCpu:true);
                    if(diagnostic==null)
                        A3TabGraphicsDiagnostic.PreflightRendered(_attempt,"bundle-unavailable");
                    else if(diagnostic.SnapshotDeferredPeer(target)!=_evidence)
                        A3TabGraphicsDiagnostic.PreflightRendered(_attempt,"independent-proof-unavailable");
                    else if(diagnostic.ProbeExactA3Rendered(target,_plan.Requested,_evidence,socket,_gate,Current,token) is {} result)
                    {
                        A3TabGraphicsDiagnostic.RecordRendered(_attempt,result.Returned,result.Reply);
                        return new(NativePeerOutcome.Unknown,new(NativeLoginOutcome.GraphicsDiagnosticComplete));
                    }
                    else
                        A3TabGraphicsDiagnostic.PreflightRendered(_attempt,"before-socket-transfer");
                }
                if(A3TabGraphicsDiagnostic.TryClaim(_plan) is {} adapter)
                {
                    using var diagnostic=A3PinnedNativeBundle.OpenA3TabGraphicsProbe(_enroll.PackageRoot);
                    if(diagnostic==null)
                        A3TabGraphicsDiagnostic.Preflight(_attempt,adapter,"bundle-unavailable");
                    else if(diagnostic.SnapshotDeferredPeer(target)!=_evidence)
                        A3TabGraphicsDiagnostic.Preflight(_attempt,adapter,"independent-proof-unavailable");
                    else if(diagnostic.ProbeExactA3Avc(target,_plan.Requested,_evidence,socket,_gate,
                        adapter.Low,adapter.High,Current,token) is {} result)
                    {
                        A3TabGraphicsDiagnostic.Record(_attempt,adapter,result.Returned,result.Reply);
                        return new(NativePeerOutcome.Unknown,new(NativeLoginOutcome.GraphicsDiagnosticComplete));
                    }
                    else
                        A3TabGraphicsDiagnostic.Preflight(_attempt,adapter,"before-socket-transfer");
                }
                if(!Current())return new(NativePeerOutcome.Rejected,default);
#if NATIVE_A3_RETAINED_GPU
                if(gpuChoice is {} gpu)
                {
                    void ReportFault()=>A3TabGraphicsDiagnostic.ReportRetainedGpuFault(_plan.Target.AccountId,gpu);
                    var reservation=NativeGpuAdapter.Reserve(gpu);
                    A3PinnedNativeBundle? candidate=null;
                    try
                    {
                        if(reservation!=null)candidate=A3PinnedNativeBundle.OpenRetainedGpu(_enroll.PackageRoot,slot);
                        bool agrees=candidate?.SnapshotDeferredPeer(target)==_evidence;
                        if(!Current())return new(NativePeerOutcome.Rejected,default);
                        if(!agrees || candidate==null || reservation==null)
                        {
                            ApplicationLog.Write("rdp-native-startup",$"gfx_gpu attempt={_attempt:N} stage=gpu-preflight-refused adapter_found={(reservation!=null?1:0)}");
                            if(gpu.SavedDevice!=A3TabGraphicsDiagnostic.AutomaticDevice)
                            {
                                ReportFault();
                                return new(NativePeerOutcome.GraphicsUnavailable,NativeGpuTabConnection.Fallback);
                            }
                        }
                        else
                        {
                            var handoff=candidate;
                            candidate=null;
                            var gpuLogin=await NativeGpuTabConnection.OpenAsync(_mount,_attempt,_plan,_evidence,_gate,
                                handoff,socket,reservation,gpu.Offer,ReportFault,Current,token,_expectedLogin).ConfigureAwait(false);
                            reservation=null;
                            transferred=gpuLogin.Session!=null;
                            var gpuOutcome=transferred ? NativePeerOutcome.Verified : gpuLogin.Outcome switch
                            {
                                NativeLoginOutcome.GraphicsCandidateUnavailable => NativePeerOutcome.GraphicsUnavailable,
                                NativeLoginOutcome.FirstPictureTimedOut => NativePeerOutcome.FirstPictureTimedOut,
                                NativeLoginOutcome.PicturePresentationFailed => NativePeerOutcome.PicturePresentationFailed,
                                _ => NativeRdpInitialNegotiation.ReadPeerOutcome(gpuLogin.Outcome),
                            };
                            return new(gpuOutcome,gpuLogin);
                        }
                    }
                    finally
                    {
                        reservation?.Dispose();
                        candidate?.Dispose();
                    }
                }
#endif
#endif
                retainedStage="authenticating";
                var native=bundle.StartApprovedDeferred(target,_plan.Requested,_evidence,socket,_gate,Current,token,retainedGfx);
                if(retainedGfx)ApplicationLog.Write("rdp-native-startup",
                    $"gfx_retained attempt={_attempt:N} stage=login native=0x{native.Status:X} held={(native.Session!=0?1:0)}");
                pending=native.Session;
                if(pending==0 || !Current())
                {
                    if(native.Status==0x30c)return new(NativePeerOutcome.Unknown,
                        new(NativeLoginOutcome.SizeMismatch,Negotiated:native.Negotiated));
                    var outcome = NativeRdpInitialNegotiation.ReadLoginOutcome(native.Status);
                    return new(native.Status switch
                    {
                        0x306 or 0x309 or 0x30a => NativePeerOutcome.Rejected,
                        _ => NativeRdpInitialNegotiation.ReadPeerOutcome(outcome)
                    }, new(outcome));
                }
                _timing?.Record(NativeTabConnectStage.NativeActivated);
                var negotiated=_plan.Requested;
                var peer=await _gate.ReadHeldPeerAsync(token).ConfigureAwait(false);
                if(peer==null || peer.Value.Approval!=_plan || native.Negotiated!=negotiated)return default;
                var attempt=new EnduranceAttempt(slot,peer.Value.TransportId);
                retainedStage="waiting-for-frame";
                var active=bundle.HoldSustained(pending,retainedGfx);
                pending=0; bundle=null;
                try{owned=new DevSustainSession(attempt,active,negotiated.Width,negotiated.Height,startupTiming:_timing);}
                catch{active.Dispose();throw;}
                using var frameDeadline=CancellationTokenSource.CreateLinkedTokenSource(token);
                frameDeadline.CancelAfter(TimeSpan.FromSeconds(12));
                while(Current())
                {
                    var latest=await owned.ReadNextAsync(new(true,0),frameDeadline.Token).ConfigureAwait(false);
                    using var first=latest.Frame;
                    if(latest.Attempt!=attempt || latest.Kind==EndurancePollKind.Ended)break;
                    if(latest.NamedLogin)_timing?.Record(NativeTabConnectStage.NamedLogin);
                    if(latest.Kind!=EndurancePollKind.NewFrame || !latest.NamedLogin || first==null || !first.IsBounded)continue;
                    if(first.Width!=negotiated.Width || first.Height!=negotiated.Height)
                        return new(NativePeerOutcome.Unknown,new(NativeLoginOutcome.SizeMismatch,
                            Negotiated:DevRdpRasterSize.Observed(first.Width,first.Height)));
                    // Captured independently validated named login and complete new pixels.
                    _timing?.Record(NativeTabConnectStage.CompleteBitmap);
                    if(retainedGfx)ApplicationLog.Write("rdp-native-startup",
                        $"gfx_retained attempt={_attempt:N} stage=first-owned-frame revision={first.Revision}");
                    retainedStage="attaching-wpf";
                    var nativeView=await _mount.Dispatcher.InvokeAsync(()=>
                        new NativeDeferredFrameConnection(_mount,peer.Value,negotiated,owned,first,_timing,retainedGfx,
                            expectedWindowsLogin:_expectedLogin),
                        DispatcherPriority.Background,frameDeadline.Token).Task.ConfigureAwait(false);
                    if(retainedGfx)ApplicationLog.Write("rdp-native-startup",$"gfx_retained attempt={_attempt:N} stage=wpf-attached");
                    owned=null;
                    transferred=true;
                    return new(NativePeerOutcome.Verified,new(NativeLoginOutcome.Authenticated,nativeView));
                }
                return default;
            }
            catch(Exception error)
            {
                if(retainedGfx)ApplicationLog.Write("rdp-native-startup",
                    $"gfx_retained attempt={_attempt:N} stage={retainedStage} error={error.GetType().Name}");
                return default;
            }
            finally
            {
                _gate.Retire();
                if(!transferred)_timing?.Finish();
                try{if(owned!=null)await owned.DisposeAsync().ConfigureAwait(false);}
                finally
                {
                    try{if(pending!=0)bundle?.ReleaseOwned(pending);}
                    finally{bundle?.Dispose();}
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if(Interlocked.Exchange(ref _disposed,1)!=0)return;
            _lifetime.Cancel();
            _gate.Retire();
            try
            {
                var end=await _work.ConfigureAwait(false);
                if(Volatile.Read(ref _returned)==0 && end.Login.Session is {} connection)
                    await connection.DisposeAsync().ConfigureAwait(false);
            }
            finally{_lifetime.Dispose();}
        }
    }
}
