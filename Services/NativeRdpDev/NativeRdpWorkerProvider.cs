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

namespace SoulLink.Services;

internal sealed class NativeRdpWorkerProvider(NativeDeferredEnrollment enroll,SoulLinkNativeTarget exact,ContentControl mount,
    Func<SoulLinkNativeTarget,(string? Device,RdpGraphicsCodecMode Codec)>? readGraphics) : IVerifiedNativeTabProvider
{
    public NativeTabApproval? ReadApproval(SoulLinkNativeTarget request)=>request==exact?enroll.ReadApproval(exact):null;
    public NativeTabApproval? ReadBackgroundApproval(SoulLinkNativeTarget request)=>request==exact?enroll.ReadStartupApproval(exact):null;

    public async Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval approval,CancellationToken ct)
    {
        if(approval.Target!=exact || ct.IsCancellationRequested || !enroll.TryBeginDial(approval,out var evidence))
            return new(NativePeerOutcome.Rejected);
        bool Current()=>!ct.IsCancellationRequested && enroll.TryPeer(approval,out var found) && found==evidence;
        if(!Current() || enroll.Current(exact) is not {} identity)return new(NativePeerOutcome.Rejected);
        var stream=new Stream(approval,evidence,mount,enroll.PackageRoot,Current,ct);
        bool keep=false;
        try
        {
            var outcome=await stream.OpenAsync(identity.DisplayName,readGraphics?.Invoke(exact)??default).ConfigureAwait(false);
            if(outcome!=NativePeerOutcome.Verified || !Current())
                return new(outcome==NativePeerOutcome.Verified?NativePeerOutcome.Rejected:outcome);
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
        Func<bool> current,CancellationToken lifetime) : IVerifiedNativeRdpStream
    {
        private readonly EnduranceSlot _slot=NativeDeferredEnrollment.Slot(approval.Target);
        internal Guid Attempt {get;}=Guid.NewGuid();
        private readonly UTF8Encoding _utf8=new(false,true);
        private NativeRdpWorkerClient? _client;
        private NativeRdpWorkerRaster? _section;
        private NativeRdpWorkerInputWake? _wake;
        private NativePeerProof _proof;
        private bool _tryCpuGfx;
        private int _used;
#if NATIVE_A3_RETAINED_GPU
        private NativeGpuTabConnection? _gpu;
        private NativeGpuAdapter? _adapter;
        private nint _gpuSlot;
        private uint _offer;
#endif
        public NativePeerProof Proof=>_proof;
        internal bool Current()=>!lifetime.IsCancellationRequested && current();

        internal async Task<NativePeerOutcome> OpenAsync(string? display,(string? Device,RdpGraphicsCodecMode Codec) graphics)
        {
            long sectionHandle=0,wakeHandle=0,graphicsParent=0;
            uint adapterLow=0,offer=0;
            int adapterHigh=0;
#if NATIVE_A3_RETAINED_GPU
            var choice=A3TabGraphicsDiagnostic.ReadRetainedGpu(approval,graphics.Device,graphics.Codec);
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
                            ()=>A3TabGraphicsDiagnostic.ReportRetainedGpuFault(approval.Target.AccountId,gpu),lifetime).ConfigureAwait(false);
                    }
                    catch
                    {
                        reservation.Dispose();
                        throw;
                    }
                    graphicsParent=_gpuSlot;
                    (adapterLow,adapterHigh,offer,_offer)=(adapter.Low,adapter.High,gpu.Offer,gpu.Offer);
                }
                else if(!automatic)
                    return NativePeerOutcome.GraphicsUnavailable;
            }
            else if(requiresGpu)return NativePeerOutcome.GraphicsUnavailable;
            // The worker rechecks target, file hash, ABI and peer before dialing.
            _tryCpuGfx=graphicsParent==0 && graphics.Device==A3TabGraphicsDiagnostic.SoftwareDevice &&
                A3TabGraphicsDiagnostic.SupportsSavedGpuScope(approval.Target);
#endif
            if(!Current())return NativePeerOutcome.Rejected;
            var process=await NativeRdpWorkerProcess.StartAsync(_slot,approval.Target.Login,display,Attempt,packageRoot,lifetime).ConfigureAwait(false);
            _client=new(process);
            if(graphicsParent==0)
            {
                _section=NativeRdpWorkerRaster.CreateForSession(approval.Requested);
                sectionHandle=_section.DuplicateFor(process.ChildHandle);
                _wake=new NativeRdpWorkerInputWake();
                wakeHandle=_wake.DuplicateFor(process.ChildHandle);
            }
            var channel=_client.Channel;
            if(!Current())return NativePeerOutcome.Rejected;
            await channel.SendJsonAsync((byte)NativeRdpWorkerOperation.Open,
                new NativeRdpWorkerOpen(approval,evidence,sectionHandle,wakeHandle,graphicsParent,adapterLow,adapterHigh,offer,_tryCpuGfx,_section?.Slots??1),
                lifetime).ConfigureAwait(false);
            var opening=await channel.ReceiveAsync(lifetime).ConfigureAwait(false);
            if(opening?.Kind==(byte)NativeRdpWorkerOperation.Started)
                return opening.Value.ReadJson<NativeRdpWorkerStarted>().Peer;
            var proof=NativeRdpWorkerWire.Require(opening,NativeRdpWorkerOperation.Peer).ReadJson<NativePeerProof>();
            if(proof.Approval!=approval || proof.TransportId!=Attempt || proof.PeerSha256!=evidence.PeerSha256 || !Current())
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
                if(!sent || !Fresh())return default;
                var result=NativeRdpWorkerWire.Require(await client.Channel.ReceiveAsync(ct).ConfigureAwait(false),
                    NativeRdpWorkerOperation.Started).ReadJson<NativeRdpWorkerStarted>();
                if(result.Login!=NativeLoginOutcome.Authenticated)return new(result.Login,Negotiated:result.Raster);
                if(result.Peer!=NativePeerOutcome.Verified || result.Raster!=approval.Requested || !Fresh())return default;
                if(result.RasterSlots is not (1 or NativeRdpWorkerRaster.BufferedSlots) ||
                    result.RasterSlots>(_section?.Slots??1))return default;
                if(result.CpuGfx && (!_tryCpuGfx || !result.Manual))return default;
#if NATIVE_A3_RETAINED_GPU
                if(_gpu is {} gpu && _adapter is {} adapter)
                {
                    if(!result.Manual || !result.Reduced || !result.Repaint ||
                        !NativeRdpWorkerGpuWindow.OwnedChild(result.GpuWindow,_gpuSlot,client.Process.ProcessId))return NativeGpuTabConnection.Fallback;
                    var ready=gpu.StartWorkerAsync(client,result,_proof,adapter,_offer,Fresh);
                    _gpu=null;
                    _client=null;
                    return Wrap(await ready.ConfigureAwait(false),client);
                }
#endif
                if(_section is not {} section || _wake is not {} wake || result.GpuWindow!=0 || !result.Output)return default;
                var attempt=new EnduranceAttempt(_slot,Attempt);
                string cpuMode=result.CpuGfx?"CPU GFX":"CPU 位图";
                using var frameDeadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                frameDeadline.CancelAfter(TimeSpan.FromSeconds(12));
                IDevEnduranceSession? native=new DevSustainSession(attempt,
                    new NativeRdpWorkerBitmap(client,section,wake,result.Manual,result.InputWake,result.CpuGfx,
                        result.RasterSlots==NativeRdpWorkerRaster.BufferedSlots),approval.Requested.Width,
                    approval.Requested.Height);
                _section=null;
                _wake=null;
                _client=null;
                try
                {
                    while(Fresh())
                    {
                        var poll=await Task.Run(async ()=>await native!.ReadNextAsync(new(true,0),frameDeadline.Token)
                            .ConfigureAwait(false),frameDeadline.Token).ConfigureAwait(false);
                        using var frame=poll.Frame;
                        if(poll.Attempt!=attempt)return default;
                        if(poll.Kind==EndurancePollKind.Ended)
                        {
                            ApplicationLog.Write("rdp-native-startup",
                                $"{cpuMode} 首帧前连接已结束，请按连接编号核对原生停止码。worker attempt={Attempt:N} stage=parent-cpu-first-frame-ended stop=0x{poll.Stop:X} named={(poll.NamedLogin?1:0)}");
                            return new(NativeLoginOutcome.CpuPicturePresentationFailed);
                        }
                        if(poll.Kind!=EndurancePollKind.NewFrame || !poll.NamedLogin || frame is not {IsBounded:true})continue;
                        if(frame.Width!=approval.Requested.Width || frame.Height!=approval.Requested.Height)
                            return new(NativeLoginOutcome.SizeMismatch,Negotiated:DevRdpRasterSize.Observed(frame.Width,frame.Height));
                        if(!Fresh())return default;
                        var connection=await mount.Dispatcher.InvokeAsync(()=>new NativeDeferredFrameConnection(
                            mount,_proof,approval.Requested,native!,frame,cpuGfx:result.CpuGfx),DispatcherPriority.Background,
                            frameDeadline.Token).Task.ConfigureAwait(false);
                        ApplicationLog.Write("rdp-native-startup",$"worker attempt={Attempt:N} stage=parent-cpu-first-frame-ready mode={cpuMode}");
                        native=null;
                        return Wrap(new(NativeLoginOutcome.Authenticated,connection),client);
                    }
                    return default;
                }
                catch (OperationCanceledException) when (frameDeadline.IsCancellationRequested && Fresh())
                {
                    ApplicationLog.Write("rdp-native-startup",$"{cpuMode} 等待首帧超过 12 秒。worker attempt={Attempt:N} stage=parent-cpu-first-frame-timeout");
                    return new(NativeLoginOutcome.CpuFirstPictureTimedOut);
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
    public Task<NativeTabDisconnect> Disconnected=>connection.Disconnected;
    public ValueTask DisposeAsync()=>connection.DisposeAsync();
}
#endif
