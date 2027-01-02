#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Plugins;

namespace SoulLink.Services;

internal sealed class NativeRdpWorkerProvider(NativeDeferredEnrollment enroll,SoulLinkNativeTarget exact,ContentControl mount,
    Func<SoulLinkNativeTarget,(string? Device,RdpGraphicsCodecMode Codec)>? readGraphics) : IVerifiedNativeTabProvider
{
    // Per-tab, per-open state. The lifecycle owns the account fence and
    // serializes changes. Never persist a transient choice to account settings.
    private ISoulLinkRdpGraphicsPolicy? _policy;
    private RdpRenderer _preferred, _renderer, _tried;
    private NativeTabApproval? _sequenceApproval;
    private (string? Device,RdpGraphicsCodecMode Codec) _sequenceGraphics;
    private bool _continuation;
    public bool HasGraphicsPolicy => _policy != null;
    public TimeSpan StartupRecoveryWindow => _policy?.StartupRecoveryWindow ?? TimeSpan.Zero;
    public void BeginGraphicsSequence()
    {
        _policy = SoulLinkRdpModule.Active is { } module && module.PackageDirectory == enroll.PackageRoot
            ? module as ISoulLinkRdpGraphicsPolicy : null;
        _preferred = _renderer = _tried = RdpRenderer.None;
        _sequenceApproval = null;
        _continuation = false;
    }

    public bool TryNextGraphics() => Advance("decode", true);

    public bool TryContinueGraphics(NativeTabApproval approval)
    {
        // A new explicit gesture issues its own single-use permit. Only carry over
        // renderer history, never the previous permit or a background grant.
        if (approval.PermitUnattended || _sequenceApproval?.SameConnectionBinding(approval) != true ||
            (readGraphics?.Invoke(exact) ?? default) != _sequenceGraphics) return false;
        return Advance("confirmed-decode", false);
    }

    private bool Advance(string reason, bool redial)
    {
        if (_policy == null || _renderer == RdpRenderer.None || !ReferenceEquals(_policy, SoulLinkRdpModule.Active)) return false;
        _tried |= _renderer;
        var next = _policy.NextRenderer(_renderer, _tried);
        if (next is not (RdpRenderer.CpuGfx or RdpRenderer.Bitmap) || (next & _tried) != 0)
        {
            ApplicationLog.Write("RDP", $"画面兼容模式已用尽 · preferred={_preferred} tried={_tried}", exact.Profile);
            return false;
        }
        ApplicationLog.Write("RDP", $"画面模式切换 · preferred={_preferred} from={_renderer} to={next} reason={reason}", exact.Profile);
        _renderer = next;
        _continuation = redial;
        return true;
    }

    public NativeTabApproval? ReadApproval(SoulLinkNativeTarget request)=>request==exact?enroll.ReadApproval(exact):null;
    public NativeTabApproval? ReadBackgroundApproval(SoulLinkNativeTarget request)=>request==exact?enroll.ReadStartupApproval(exact):null;

    public Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval approval,CancellationToken ct) =>
        VerifyPeerAsync(approval,null,ct);

    public async Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval approval,
        RdpSessionOperation.Session? expectedLogin,CancellationToken ct)
    {
        var continuation = _continuation;
        _continuation = false;
        if(approval.Target!=exact || ct.IsCancellationRequested || !enroll.TryBeginDial(approval,out var evidence, continuation))
            return new(NativePeerOutcome.Rejected);
        bool Current()=>!ct.IsCancellationRequested && enroll.TryPeer(approval,out var found) && found==evidence;
        if(!Current() || enroll.Current(exact) is not {} identity)return new(NativePeerOutcome.Rejected);
        var stream=new Stream(approval,evidence,mount,enroll.PackageRoot,Current,ct,this,expectedLogin);
        bool keep=false;
        try
        {
            var graphics = readGraphics?.Invoke(exact) ?? default;
            if (_sequenceApproval == null)
            {
                _sequenceApproval = approval;
                _sequenceGraphics = graphics;
            }
            else if (_policy != null && !ReferenceEquals(_policy,SoulLinkRdpModule.Active))
                return new(NativePeerOutcome.Rejected);
            else if (graphics != _sequenceGraphics)
            {
                // An adapter preference may have changed while this tab was live. A
                // downgrade must not silently switch back to GPU or adopt new settings.
                if (!continuation || _renderer != RdpRenderer.Bitmap || !_sequenceApproval.SameConnectionBinding(approval))
                    return new(NativePeerOutcome.Rejected);
                graphics = _sequenceGraphics;
                ApplicationLog.Write("rdp-native-startup",$"worker attempt={stream.Attempt:N} stage=bitmap-continuation preferences_changed=True");
            }
            var outcome=await stream.OpenAsync(identity.DisplayName,graphics,identity.ClipboardEnabled,identity.AudioMode).ConfigureAwait(false);
            if(outcome!=NativePeerOutcome.Verified)return new(outcome);
            if(!await NativeRdpReadyCheck.IsCurrentAsync(mount.Dispatcher,Current,ct).ConfigureAwait(false))
                return new(NativePeerOutcome.Rejected);
            keep=true;
            return new(NativePeerOutcome.Verified,stream);
        }
        catch(Exception error) when(error is not OperationCanceledException)
        {
            ApplicationLog.Write("rdp-native-startup",$"worker attempt={stream.Attempt:N} stage=parent-open error={error.GetType().Name}");
            return new(NativePeerOutcome.Rejected);
        }
        finally{if(!keep)await stream.DisposeAsync().ConfigureAwait(false);}
    }

    public Task<INativeRdpCredentialTicket?> LeaseSavedAfterVerificationAsync(IVerifiedNativeRdpStream stream,NativePeerProof proof,
        Func<bool> current,CancellationToken ct)
    {
        if(stream is not Stream aligned || aligned.Proof!=proof || proof.Approval.Target!=exact ||
            ct.IsCancellationRequested || !current() || !aligned.Current() ||
            enroll.Current(exact) is not {} live || live.CredentialRevision!=proof.Approval.CredentialRevision ||
            live.Owner!=proof.Approval.OwnerBinding)
            return Task.FromResult<INativeRdpCredentialTicket?>(null);
        return Task.FromResult<INativeRdpCredentialTicket?>(new Ticket(aligned,proof,new(live.ConsumeExisting,current)));
    }

    private sealed class Ticket(Stream owner,NativePeerProof binding,ExistingRdpCredentialContext credential)
        : INativeRdpCredentialTicket
    {
        public NativePeerProof Binding=>binding;
        internal ExistingRdpCredentialContext? For(Stream candidate)=>owner==candidate?credential:null;
        public ValueTask DisposeAsync(){credential.Close();return ValueTask.CompletedTask;}
    }

    private sealed class Stream(NativeTabApproval approval,DeferredPeerEvidence evidence,ContentControl mount,string packageRoot,
        Func<bool> current,CancellationToken lifetime,NativeRdpWorkerProvider owner,RdpSessionOperation.Session? expectedLogin) : IVerifiedNativeRdpStream
    {
        private readonly EnduranceSlot _slot=NativeDeferredEnrollment.Slot(approval.Target);
        private ISoulLinkRdpModule? ActivePolicy =>
            SoulLinkRdpModule.Active is { } module && module.PackageDirectory == packageRoot ? module : null;
        internal Guid Attempt {get;}=Guid.NewGuid();
        private readonly UTF8Encoding _utf8=new(false,true);
        private NativeRdpWorkerClient? _client;
        private NativeRdpWorkerRaster? _section;
        private NativeRdpWorkerInputWake? _wake;
        private NativePeerProof _proof;
        private bool _tryCpuGfx;
        public string? FailureHint { get; private set; }
        private int _used;
#if NATIVE_A3_RETAINED_GPU
        private NativeGpuTabConnection? _gpu;
        private NativeGpuAdapter? _adapter;
        private nint _gpuSlot;
        private uint _offer;
        private A3TabGraphicsDiagnostic.GpuChoice? _gpuChoice;
#endif
        public NativePeerProof Proof=>_proof;
        internal bool Current()=>!lifetime.IsCancellationRequested && current();

        internal async Task<NativePeerOutcome> OpenAsync(string? display,(string? Device,RdpGraphicsCodecMode Codec) graphics,
            Func<bool>? clipboardEnabled,int audioMode)
        {
            long sectionHandle=0,wakeHandle=0,graphicsParent=0;
            uint adapterLow=0,offer=0;
            int adapterHigh=0;
#if NATIVE_A3_RETAINED_GPU
            if (owner._renderer == RdpRenderer.None)
                owner._preferred = owner._renderer = graphics.Device switch
                {
                    null or "" => RdpRenderer.Bitmap,
                    A3TabGraphicsDiagnostic.SoftwareDevice => RdpRenderer.CpuGfx,
                    _ => RdpRenderer.Gpu
                };
            var choice=owner._renderer == RdpRenderer.Gpu
                ? A3TabGraphicsDiagnostic.ReadRetainedGpu(approval,graphics.Device,graphics.Codec) : null;
            bool requiresGpu=approval.PermitUnattended && A3TabGraphicsDiagnostic.RequiresSavedGpuAtStartup(approval.Target,graphics.Device);
            if(choice is {} gpu)
            {
                bool automatic=gpu.SavedDevice==A3TabGraphicsDiagnostic.AutomaticDevice;
                var reservation=!automatic || A3PinnedNativeBundle.HasStagedGpu(packageRoot)?NativeGpuAdapter.Reserve(gpu):null;
                if(reservation!=null)
                {
                    var adapter=reservation.Adapter;
                    _adapter=adapter;
                    try
                    {
                        (_gpu,_gpuSlot)=await NativeGpuTabConnection.PrepareWorkerAsync(mount,Attempt,approval.Requested,reservation,
                            ()=>
                            {
                                // New modules track failures for this connection only.
                                if (!owner.HasGraphicsPolicy)
                                    A3TabGraphicsDiagnostic.ReportRetainedGpuFault(approval.Target.AccountId,gpu);
                            },lifetime,expectedLogin,ActivePolicy?.ManualInputPollTimeout ?? default).ConfigureAwait(false);
                    }
                    catch (Exception error) when (owner.HasGraphicsPolicy && !lifetime.IsCancellationRequested &&
                        error is TimeoutException or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
                    {
                        // PrepareWorkerAsync has already retired the failed viewport and its reservation.
                        _adapter=null;
                        ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=gpu-prepare error={error.GetType().Name}");
                    }
                    graphicsParent=_gpuSlot;
                    _gpuChoice=gpu;
                    (adapterLow,adapterHigh,offer,_offer)=(adapter.Low,adapter.High,gpu.Offer,gpu.Offer);
                }
                else if(!automatic && owner._policy == null)
                    return NativePeerOutcome.GraphicsUnavailable;
            }
            if (owner._renderer == RdpRenderer.Gpu && graphicsParent == 0)
            {
                if (!owner.Advance("adapter-unavailable", false))
                {
                    if (requiresGpu || owner.HasGraphicsPolicy) return NativePeerOutcome.GraphicsUnavailable;
                    owner._renderer = RdpRenderer.Bitmap;
                }
            }
            _tryCpuGfx=graphicsParent==0 && owner._renderer==RdpRenderer.CpuGfx &&
                A3TabGraphicsDiagnostic.SupportsSavedGpuScope(approval.Target);
            if (_tryCpuGfx && SoulLinkRdpModule.Active is { } module && module.PackageDirectory == packageRoot)
                _tryCpuGfx = module.SupportsCpuGfx;
            if (graphicsParent==0 && !_tryCpuGfx && (owner._tried & RdpRenderer.Bitmap)!=0)
                return NativePeerOutcome.GraphicsUnavailable;
            ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=renderer-selection preferred={owner._preferred} selected={owner._renderer}");
#endif
            if(!await NativeRdpReadyCheck.IsCurrentAsync(mount.Dispatcher,Current,lifetime).ConfigureAwait(false))
                return NativePeerOutcome.Rejected;
            var process=await NativeRdpWorkerProcess.StartAsync(_slot,approval.Target.Login,display,Attempt,packageRoot,lifetime).ConfigureAwait(false);
            _client=new(process);
            bool enableInputWake=ActivePolicy?.SupportsInputWake==true;
            if(graphicsParent==0)
            {
                _section=NativeRdpWorkerRaster.CreateForSession(approval.Requested);
                sectionHandle=_section.DuplicateFor(process.ChildHandle);
            }
            if(graphicsParent==0 || enableInputWake)
            {
                try
                {
                    _wake=new NativeRdpWorkerInputWake();
                    wakeHandle=_wake.DuplicateFor(process.ChildHandle);
                }
                catch(System.ComponentModel.Win32Exception error)
                {
                    _wake?.Dispose();
                    _wake=null;
                    enableInputWake=false;
                    ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=input-wake-unavailable code={error.NativeErrorCode}");
                }
            }
            var channel=_client.Channel;
            // Worker bootstrap resumes on a pool thread. Module activation can occupy
            // the UI longer than the legacy synchronous projection timeout. Re-read
            // the same grant on the UI owner under the attempt cancellation budget.
            long requested=Environment.TickCount64;
            bool active=await NativeRdpReadyCheck.IsCurrentAsync(mount.Dispatcher,Current,lifetime).ConfigureAwait(false);
            long waited=Environment.TickCount64-requested;
            ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=before-open current={active} ui_wait_ms={waited}");
            if(!active)return NativePeerOutcome.Rejected;
            await channel.SendJsonAsync((byte)NativeRdpWorkerOperation.Open,
                new NativeRdpWorkerOpen(approval,evidence,sectionHandle,wakeHandle,graphicsParent,adapterLow,adapterHigh,offer,_tryCpuGfx,_section?.Slots??1,
                    (owner._tried & RdpRenderer.Bitmap)!=0,enableInputWake,_client.PrepareClipboard(clipboardEnabled),audioMode),
                lifetime).ConfigureAwait(false);
            var opening=await channel.ReceiveAsync(lifetime).ConfigureAwait(false);
            if(opening?.Kind==(byte)NativeRdpWorkerOperation.Started)
                return opening.Value.ReadJson<NativeRdpWorkerStarted>().Peer;
            var proof=NativeRdpWorkerWire.Require(opening,NativeRdpWorkerOperation.Peer).ReadJson<NativePeerProof>();
            if(proof.Approval!=approval || proof.TransportId!=Attempt || proof.PeerSha256!=evidence.PeerSha256 ||
                !await NativeRdpReadyCheck.IsCurrentAsync(mount.Dispatcher,Current,lifetime).ConfigureAwait(false))
                return NativePeerOutcome.Rejected;
            _proof=proof;
            return NativePeerOutcome.Verified;
        }

        public async Task<NativeSavedLogin> AuthenticateSavedAsync(INativeRdpCredentialTicket ticket,Func<bool> isCurrent,
            CancellationToken ct)
        {
            var client=_client;
            if(ticket is not Ticket exact || exact.Binding!=_proof || exact.For(this) is not {} credential ||
                client==null || !Fresh() || Interlocked.Exchange(ref _used,1)!=0)return default;
            try
            {
                bool sent=await credential.ConsumeAsync(async (value,token)=>
                {
                    int count=_utf8.GetByteCount(value.Span);
                    if(count is 0 or >1024 || !Fresh())return false;
                    byte[] bytes=new byte[count];
                    try
                    {
                        if(_utf8.GetBytes(value.Span,bytes)!=count || !Fresh())return false;
                        await client.Channel.SendAsync((byte)NativeRdpWorkerOperation.Credential,bytes,token).ConfigureAwait(false);
                        return true;
                    }
                    finally{CryptographicOperations.ZeroMemory(bytes);}
                },ct).ConfigureAwait(false);
                if(!sent || !await NativeRdpReadyCheck.IsCurrentAsync(mount.Dispatcher,Fresh,ct).ConfigureAwait(false))
                    return default;
                var result=NativeRdpWorkerWire.Require(await client.Channel.ReceiveAsync(ct).ConfigureAwait(false),
                    NativeRdpWorkerOperation.Started).ReadJson<NativeRdpWorkerStarted>();
                if(result.Login!=NativeLoginOutcome.Authenticated)
                {
                    if (result.ModuleStatus != 0 && Fresh() && owner._policy is { } policy)
                    {
                        FailureHint = policy.DescribeFailure(result.ModuleStatus);
                        bool retryable = policy.IsGraphicsFailure(result.ModuleStatus);
                        ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=graphics-refused preferred={owner._preferred} selected={owner._renderer} status=0x{result.ModuleStatus:X} graphicsFailure={retryable} {FailureHint}");
                        if (retryable)
                        {
#if NATIVE_A3_RETAINED_GPU
                            // Reopening a tab must not select the same failed adapter again.
                            // The fault is scoped to this account and choice, and cleared on settings change.
                            if (result.ModuleStatus == 0x314 && _gpuChoice is { } failedGpu && _gpuSlot != 0)
                                A3TabGraphicsDiagnostic.ReportRetainedGpuFault(approval.Target.AccountId,failedGpu);
#endif
                            return new(NativeLoginOutcome.GraphicsDecodeFailure, VerifiedGraphicsFailure: result.ModuleStatus == 0x314);
                        }
                    }
                    return new(result.Login,Negotiated:result.Raster);
                }
                if(result.Peer!=NativePeerOutcome.Verified || result.Raster!=approval.Requested)
                {
                    ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=parent-ready rejected=peer-or-raster peer={result.Peer} size_matches={result.Raster==approval.Requested}");
                    return default;
                }
                long queued = Environment.TickCount64;
                bool accepted = await NativeRdpReadyCheck.IsCurrentAsync(mount.Dispatcher,Fresh,ct).ConfigureAwait(false);
                long waited = Environment.TickCount64 - queued;
                if (!accepted || waited >= 650)
                    ApplicationLog.Write("rdp-native-startup",
                        $"worker attempt={Attempt:N} stage=parent-ready scope_current={accepted} ui_wait_ms={waited}");
                if (!accepted) return default;
                if(result.RasterSlots is not (1 or NativeRdpWorkerRaster.BufferedSlots) ||
                    result.RasterSlots>(_section?.Slots??1))return default;
                if(result.CpuGfx && (!_tryCpuGfx || !result.Manual))return default;
                if(result.InputWake && (_wake==null || !result.Manual))return default;
                ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=input-ready wake={result.InputWake} gpu={result.GpuWindow!=0} cpu_gfx={result.CpuGfx}");
#if NATIVE_A3_RETAINED_GPU
                if(_gpu is {} gpu && _adapter is {} adapter)
                {
                    if(!result.Manual || !result.Reduced || !result.Repaint ||
                        !NativeRdpWorkerGpuWindow.OwnedChild(result.GpuWindow,_gpuSlot,client.Process.ProcessId))
                    {
                        ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=parent-ready rejected=gpu-binding manual={result.Manual} reduced={result.Reduced} repaint={result.Repaint}");
                        return NativeGpuTabConnection.Fallback;
                    }
                    var ready=gpu.StartWorkerAsync(client,result,_proof,adapter,_offer,Fresh,_wake);
                    _wake=null;
                    _gpu=null;
                    _client=null;
                    var login = await ready.ConfigureAwait(false);
                    ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=parent-gpu-first-frame outcome={login.Outcome}");
                    if (owner.HasGraphicsPolicy && login.Session == null && login.Outcome is
                        NativeLoginOutcome.GraphicsCandidateUnavailable or NativeLoginOutcome.PicturePresentationFailed or NativeLoginOutcome.FirstPictureTimedOut)
                        return new(NativeLoginOutcome.GraphicsDecodeFailure);
                    return Wrap(login,client);
                }
#endif
                if(_section is not {} section || result.GpuWindow!=0 || !result.Output)return default;
                var attempt=new EnduranceAttempt(_slot,Attempt);
                owner._renderer = result.CpuGfx ? RdpRenderer.CpuGfx : RdpRenderer.Bitmap;
                string cpuMode=result.CpuGfx?"CPU GFX":"CPU 位图";
                using var frameDeadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                frameDeadline.CancelAfter(TimeSpan.FromSeconds(12));
                IDevEnduranceSession? native=new DevSustainSession(attempt,
                    new NativeRdpWorkerBitmap(client,section,_wake,result.Manual,result.InputWake,result.CpuGfx,
                        result.RasterSlots==NativeRdpWorkerRaster.BufferedSlots),approval.Requested.Width,
                    approval.Requested.Height);
                _section=null;
                _wake=null;
                _client=null;
                bool named = false;
                try
                {
                    while(await NativeRdpReadyCheck.IsCurrentAsync(mount.Dispatcher,Fresh,frameDeadline.Token)
                        .ConfigureAwait(false))
                    {
                        var poll=await Task.Run(async ()=>await native!.ReadNextAsync(new(true,0),frameDeadline.Token)
                            .ConfigureAwait(false),frameDeadline.Token).ConfigureAwait(false);
                        using var frame=poll.Frame;
                        if(poll.Attempt!=attempt)return default;
                        named |= poll.NamedLogin;
                        if(poll.Kind==EndurancePollKind.Ended)
                        {
                            ApplicationLog.Write("rdp-native-startup",
                                $"{cpuMode} 首帧前连接已结束，请按连接编号核对原生停止码。worker attempt={Attempt:N} stage=parent-cpu-first-frame-ended stop=0x{poll.Stop:X} named={(poll.NamedLogin?1:0)}");
                            if (owner.HasGraphicsPolicy && poll.GraphicsFailure)
                                return new(NativeLoginOutcome.GraphicsDecodeFailure, VerifiedGraphicsFailure: poll.NamedLogin);
                            return new(NativeLoginOutcome.CpuPicturePresentationFailed);
                        }
                        if(poll.Kind!=EndurancePollKind.NewFrame || !poll.NamedLogin || frame is not {IsBounded:true})continue;
                        if(frame.Width!=approval.Requested.Width || frame.Height!=approval.Requested.Height)
                            return new(NativeLoginOutcome.SizeMismatch,Negotiated:DevRdpRasterSize.Observed(frame.Width,frame.Height));
                        var policy = ActivePolicy;
                        var pollTimeout = policy?.PollStallTimeout ?? default;
                        var paintWarning = policy?.PresentationWarningDelay ?? default;
                        var manualPollTimeout = policy?.ManualInputPollTimeout ?? default;
                        client.UseBitmapPollMonitor(pollTimeout);
                        var connection=await mount.Dispatcher.InvokeAsync(()=>Fresh() ? new NativeDeferredFrameConnection(
                            mount,_proof,approval.Requested,native!,frame,cpuGfx:result.CpuGfx,
                            pollTimeout:pollTimeout, paintWarning:paintWarning,
                            retireWorker:client.RetireUnresponsiveAsync,expectedWindowsLogin:expectedLogin,
                            manualPollTimeout:manualPollTimeout,clipboardAccess:client.ClipboardAccess) : null,DispatcherPriority.Background,
                            frameDeadline.Token).Task.ConfigureAwait(false);
                        if(connection==null)return default;
                        ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=parent-cpu-first-frame-ready mode={cpuMode}");
                        native=null;
                        return Wrap(new(NativeLoginOutcome.Authenticated,connection),client);
                    }
                    return default;
                }
                catch (OperationCanceledException) when (frameDeadline.IsCancellationRequested && Fresh())
                {
                    ApplicationLog.Write("rdp-native-startup",$"{cpuMode} 等待首帧超过 12 秒。worker attempt={Attempt:N} stage=parent-cpu-first-frame-timeout");
                    return new(owner.HasGraphicsPolicy && named ? NativeLoginOutcome.GraphicsDecodeFailure : NativeLoginOutcome.CpuFirstPictureTimedOut);
                }
                finally{if(native!=null)await native.DisposeAsync().ConfigureAwait(false);}
            }
            catch(OperationCanceledException) when(!ct.IsCancellationRequested){return default;}
            catch(Exception error) when(error is not OperationCanceledException)
            {
                ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=parent-authentication error={error.GetType().Name}");
                return default;
            }

            bool Fresh()=>!ct.IsCancellationRequested && isCurrent() && Current();
        }

        private static NativeSavedLogin Wrap(NativeSavedLogin login,NativeRdpWorkerClient client)=>
            login.Session is {} ready?login with
            {
                Session=new NativeRdpWorkerConnection(ready,client.Process.ProcessId,client.Process.ImageName)
            }:login;

        public async ValueTask DisposeAsync()
        {
            try
            {
                if(_client is {} worker)
                {
                    _client=null;
                    await worker.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _wake?.Dispose();
                _wake=null;
                _section?.Dispose();
                _section=null;
#if NATIVE_A3_RETAINED_GPU
                if(_gpu is {} gpu)
                {
                    _gpu=null;
                    await gpu.CancelWorkerPreparationAsync().ConfigureAwait(false);
                }
#endif
            }
        }
    }
}

internal sealed class NativeRdpWorkerConnection(INativeRdpConnection connection,int processId,string imageName)
    : INativeRdpConnection
{
    internal int ProcessId {get;}=processId;
    internal string ImageName {get;}=imageName;
    public NativePeerProof Binding=>connection.Binding;
    public DevRdpRasterSize? NegotiatedSize=>connection.NegotiatedSize;
    public RdpSessionOperation.Session? WindowsReconnectLogin=>connection.WindowsReconnectLogin;
    public RdpSessionOperation.Session? CurrentWindowsLogin=>connection.CurrentWindowsLogin;
    public Task<NativeTabDisconnect> Disconnected=>connection.Disconnected;
    public void CheckTransportHealth()=>connection.CheckTransportHealth();
    public void ConfirmSameStreamInput()=>connection.ConfirmSameStreamInput();
    public ValueTask DisposeAsync()=>connection.DisposeAsync();
}
#endif
