#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
#if NATIVE_A3_RETAINED_GPU
using System.Windows;
#endif

namespace SoulLink.Services;

internal static class NativeRdpWorkerEndpoint
{
    internal static async Task RunAsync(NativeRdpWorkerContext context,CancellationToken lifetime)
    {
        var channel=context.Channel;
        var first=await channel.ReceiveAsync(lifetime);
        if(first is { Kind:(byte)NativeRdpWorkerOperation.Stop,Payload.Length:0 })
        {
            // The owner withdrew the attempt before opening a transport.
            ApplicationLog.Write("rdp-native-startup",$"worker attempt={context.Attempt:N} stage=cancelled-before-open");
            return;
        }
        var message=NativeRdpWorkerWire.Require(first,NativeRdpWorkerOperation.Open);
        var request=message.ReadJson<NativeRdpWorkerOpen>();
        var plan=request.Approval;
        if(plan==null || plan.Target==null || !plan.ValidFor(plan.Target) || !request.Evidence.Valid ||
            plan.PeerSha256!=request.Evidence.PeerSha256 ||
            NativeDeferredEnrollment.Slot(plan.Target) != context.Slot ||
            !NativeRdpTargetConfiguration.IsExact(plan.Target) ||
            !string.Equals(plan.Target.Login,context.Login,StringComparison.OrdinalIgnoreCase) ||
            request.RasterSlots is not (1 or NativeRdpWorkerRaster.BufferedSlots) ||
            request.Graphics && request.RasterSlots!=1 ||
            request.Graphics!=(request.RasterSection==0) ||
            request.EnableInputWake && request.WakeEvent==0 ||
            request.Graphics && !request.EnableInputWake && request.WakeEvent!=0)
            throw new InvalidDataException("Invalid exact RDP worker scope");

#if NATIVE_A3_RETAINED_GPU
        if(request.Graphics && request.CpuGfx || (request.Graphics || request.CpuGfx) &&
            !A3TabGraphicsDiagnostic.SupportsSavedGpuScope(plan.Target))
            throw new InvalidDataException("GPU is unavailable for this RDP target");
        using var window=request.Graphics
            ?await Application.Current.Dispatcher.InvokeAsync(()=>new NativeRdpWorkerGpuWindow(request.GpuParent,context.HostPid))
            :null;
#else
        if(request.Graphics || request.CpuGfx)throw new InvalidDataException("Graphics RDP worker was not built");
#endif
        using var raster=request.Graphics?null:NativeRdpWorkerRaster.Receive(request.RasterSection,plan.Requested,request.RasterSlots);
        using var wake=request.WakeEvent==0?null:NativeRdpWorkerInputWake.Receive(request.WakeEvent);
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token=stop.Token;
        var auth=new NativeDeferredCredentialGate(plan,context.Attempt,token);
        var started=new TaskCompletionSource<NativeRdpWorkerStarted>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startPolling=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(RunOwner){IsBackground=true,Name="SoulLink RDP connection owner"};
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        byte[]? credential=null;
        try
        {
            var proof=await auth.ReadHeldPeerAsync(token);
            if(proof is {} verified)
            {
                await channel.SendJsonAsync((byte)NativeRdpWorkerOperation.Peer,verified,token);
                credential=NativeRdpWorkerWire.Require(await channel.ReceiveAsync(token),
                    NativeRdpWorkerOperation.Credential).Payload;
                if(!auth.AuthorizeWorker(verified,credential,Current))auth.Retire();
            }
            var result=await started.Task.WaitAsync(token);
            if(credential!=null)CryptographicOperations.ZeroMemory(credential);
            if(result.Login!=NativeLoginOutcome.Authenticated)
                ApplicationLog.Write("rdp-native-startup",$"worker attempt={context.Attempt:N} stage=activation-ended peer_verified={proof!=null} login={result.Login} status=0x{result.ModuleStatus:X}");
            await channel.SendJsonAsync((byte)NativeRdpWorkerOperation.Started,result,token);
            startPolling.TrySetResult();
            await ended.Task;
        }
        finally
        {
            stop.Cancel();
            auth.Retire();
            await ended.Task;
            if(credential!=null)CryptographicOperations.ZeroMemory(credential);
        }

        bool Current()=>!token.IsCancellationRequested;

        void RunOwner()
        {
            using var audio=new NativeRdpAudio(request.AudioMode,context.Attempt,token);
            using var clipboard = request.ClipboardGate == 0 ? null :
                new NativeRdpClipboard(request.ClipboardGate, context.HostPid, token);
            NativeRdpWorkerStarted result=new(NativePeerOutcome.Rejected,NativeLoginOutcome.Unknown);
            A3PinnedNativeBundle? bundle=null;
            nint native=0;
            try
            {
                string folder=context.PackageDirectory;
                var target=plan.Target;
                bool cpuGfx=false;
                bundle=A3PinnedNativeBundle.OpenDeferred(folder,context.Slot);
                if(bundle==null || bundle.SnapshotDeferredPeer(target)!=request.Evidence || !Current())return;
#if NATIVE_A3_RETAINED_GPU
                // Choose the module's decoder before opening a socket. Older versions
                // keep the verified bitmap transport and never attempt a second login.
                if(request.CpuGfx)
                {
                    var candidate=A3PinnedNativeBundle.OpenCpuGfx(folder,context.Slot);
                    if(candidate!=null && candidate.SnapshotDeferredPeer(target)==request.Evidence)
                    {
                        bundle.Dispose();
                        bundle=candidate;
                        cpuGfx=true;
                    }
                    else candidate?.Dispose();
                    ApplicationLog.Write("rdp-native-startup",$"worker attempt={context.Attempt:N} stage=cpu-gfx-preflight accepted={cpuGfx} bitmap_tried={request.BitmapAlreadyTried}");
                    if (!cpuGfx && request.BitmapAlreadyTried)
                    {
                        result = new(NativePeerOutcome.GraphicsUnavailable, NativeLoginOutcome.GraphicsCandidateUnavailable);
                        return;
                    }
                }
                if(window!=null)
                {
                    result=new(NativePeerOutcome.GraphicsUnavailable,NativeLoginOutcome.GraphicsCandidateUnavailable);
                    // The parent resolves the saved preference; native DXGI in
                    // this process independently matches the exact adapter LUID.
                    if(request.Offer is not(1 or 2) || (request.AdapterLow==0 && request.AdapterHigh==0))return;
                    var gpu=A3PinnedNativeBundle.OpenRetainedGpu(folder,context.Slot);
                    if(gpu==null || gpu.SnapshotDeferredPeer(target)!=request.Evidence)
                    { gpu?.Dispose();return; }
                    bundle.Dispose();
                    bundle=gpu;
                }
#endif
                Socket transport;
                using(var dial=CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    dial.CancelAfter(TimeSpan.FromSeconds(4));
                    try{transport=NativeRdpTargetConfiguration.ConnectAsync(target,dial.Token).GetAwaiter().GetResult();}
                    catch(OperationCanceledException) when(!token.IsCancellationRequested)
                    {result=new(NativePeerOutcome.TransientBeforeCredential,NativeLoginOutcome.Unknown);return;}
                    catch(SocketException e) when(e.SocketErrorCode is SocketError.ConnectionRefused or SocketError.TimedOut or
                        SocketError.NetworkDown or SocketError.ConnectionReset)
                    {result=new(NativePeerOutcome.TransientBeforeCredential,NativeLoginOutcome.Unknown);return;}
                }
                using var socket=transport;
                if(!Current() || bundle.SnapshotDeferredPeer(target)!=request.Evidence)return;
                bool audioBound=bundle.TryBindAudio(audio);
                ApplicationLog.Write("rdp-native-startup",$"worker attempt={context.Attempt:N} stage=audio-bind mode={audio.Mode} bound={(audioBound?1:0)}");
                if (clipboard != null && !bundle.TryBindClipboard(clipboard))
                    ApplicationLog.Write("rdp-native-startup","当前 SoulLink RDP 原生组件不支持剪贴板重定向，请更新组件后重连。");
                ApplicationLog.Write("rdp-native-startup",$"worker attempt={context.Attempt:N} stage=verified-transport-open rendering={(request.Graphics?"GPU":"CPU")}");
#if NATIVE_A3_RETAINED_GPU
                if(window!=null)
                {
                    var login=bundle.StartApprovedGpu(target,plan.Requested,request.Evidence,socket,auth,
                        request.AdapterLow,request.AdapterHigh,window.Handle,request.Offer,Current,token);
                    native=login.Session;
                    // The failed-attempt status is thread-local. Read it before leaving the owner.
                    var status=bundle.ReadGpuStatus(native);
                    ApplicationLog.Write("rdp-native-startup",
                        $"worker attempt={context.Attempt:N} stage=gpu-activation status=0x{login.Status:X} retained={(native!=0?1:0)} " +
                        $"offer={request.Offer} caps=0x{status.CapVersion:X} flags=0x{status.CapFlags:X} codec=0x{status.LastWireCodec:X} " +
                        $"mask=0x{status.CodecMask:X} reason={status.Reason} hr=0x{status.Hresult:X8} mf_stage={status.MfStage} " +
                        $"decoded={status.DecodedUnits} present={status.PresentSequence} cancelled={token.IsCancellationRequested}");
                    if(native==0)
                    {
                        var negotiation = NativeRdpInitialNegotiation.ReadLoginOutcome(login.Status);
                        result = login.Status switch
                        {
                            _ when negotiation != NativeLoginOutcome.Unknown => new(NativeRdpInitialNegotiation.ReadPeerOutcome(negotiation), negotiation),
                            0x30c => new(NativePeerOutcome.Unknown, NativeLoginOutcome.SizeMismatch, login.Negotiated),
                            _ => result with { ModuleStatus=login.Status }
                        };
                        return;
                    }
                    var manual=bundle.BindGpuManual(native,context.Attempt,plan.Requested);
                    var setReduced=bundle.BindGpuReduction();
                    var repaint=bundle.BindGpuFrozenRepaint();
                    var output=bundle.BindGpuOutput();
                    var readWindows=bundle.BindGpuWindowsSession(native);
                    if(manual==null)
                    {
                        ApplicationLog.Write("rdp-native-startup",$"worker attempt={context.Attempt:N} stage=gpu-bind manual=unavailable");
                        return;
                    }
                    using var gpuListener=wake?.Subscribe(request.EnableInputWake ? bundle.BindSessionInputWake(native) : null);
                    result=new(NativePeerOutcome.Verified,NativeLoginOutcome.Authenticated,login.Negotiated,
                        window.Handle,true,setReduced!=null,repaint!=null,output!=null,InputWake:gpuListener!=null);
                    started.TrySetResult(result);
                    startPolling.Task.WaitAsync(token).GetAwaiter().GetResult();
                    if(audioBound) audio.Activate();
                    PumpGpu(bundle,native,window,manual,setReduced,repaint,output,readWindows,channel,token,
                        bundle.BindDisconnect(native,context.Attempt));
                    return;
                }
#endif
                var bitmap=bundle.StartApprovedDeferred(target,plan.Requested,request.Evidence,socket,auth,Current,token,cpuGfx);
                native=bitmap.Session;
                ApplicationLog.Write("rdp-native-startup",
                    $"worker attempt={context.Attempt:N} stage=cpu-activation status=0x{bitmap.Status:X} retained={(native!=0?1:0)}");
                if(native==0)
                {
                    var negotiation = NativeRdpInitialNegotiation.ReadLoginOutcome(bitmap.Status);
                    result = bitmap.Status switch
                    {
                        _ when negotiation != NativeLoginOutcome.Unknown => new(NativeRdpInitialNegotiation.ReadPeerOutcome(negotiation), negotiation),
                        0x30c => new(NativePeerOutcome.Unknown, NativeLoginOutcome.SizeMismatch, bitmap.Negotiated),
                        _ => new(NativePeerOutcome.Rejected, NativeLoginOutcome.Unknown, ModuleStatus:bitmap.Status)
                    };
                    return;
                }
                var gfxProof=cpuGfx ? bundle.BindCpuGfxProof(native) : null;
                var readCodecs=cpuGfx ? bundle.BindCpuCodecs(native) : null;
                var disconnect=bundle.BindDisconnect(native,context.Attempt);
                var boundWake=request.EnableInputWake ? bundle.BindSessionInputWake(native) : null;
                using var raw=bundle.HoldSustained(native,false);
                native=0;bundle=null; // the sustained lease now owns the DLL and transport
                if(raw is not IDevSustainOutputNative owned || raster==null)return;
                var writer=owned as IDevSustainManualWriter;
                var windows=owned as IExactWindowsSessionHint;
                using var wakeListener=wake?.Subscribe(writer is {HasManualWriter:true}
                    ? boundWake ?? (owned as IDevInputWakeHint)?.WakeOnInput : null);
                result=new(NativePeerOutcome.Verified,NativeLoginOutcome.Authenticated,bitmap.Negotiated,
                    Manual:writer is {HasManualWriter:true},Output:true,InputWake:wakeListener!=null,CpuGfx:cpuGfx,RasterSlots:raster.Slots);
                started.TrySetResult(result);
                startPolling.Task.WaitAsync(token).GetAwaiter().GetResult();
                if(audioBound) audio.Activate();
                PumpBitmap(context.Attempt,owned,raster,writer,windows,channel,token,gfxProof,readCodecs,disconnect);
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested) { }
            catch(Exception error)
            {
                ApplicationLog.Write("rdp-native-startup",
                    $"worker attempt={context.Attempt:N} stage=connection-ended error={error.GetType().Name} hresult=0x{error.HResult:X8}");
            }
            finally
            {
                auth.Retire();
                started.TrySetResult(result);
                try{if(native!=0)bundle?.ReleaseOwned(native);}
                finally
                {
                    try{bundle?.Dispose();}
                    finally{ended.TrySetResult();}
                }
            }
        }
    }

    private static NativeRdpWorkerMessage? Read(NativeRdpWorkerChannel channel,CancellationToken token)=>
        channel.ReceiveAsync(token).AsTask().GetAwaiter().GetResult();
    private static void Reply<T>(NativeRdpWorkerChannel channel,T reply,CancellationToken token) where T:unmanaged=>
        NativeRdpWorkerWire.Send(channel,NativeRdpWorkerOperation.Result,reply,token).AsTask().GetAwaiter().GetResult();

    private static void PumpBitmap(Guid attempt,IDevSustainOutputNative owned,NativeRdpWorkerRaster raster,IDevSustainManualWriter? writer,
        IExactWindowsSessionHint? windows,NativeRdpWorkerChannel channel,CancellationToken token,
        Func<A3PinnedNativeBundle.GpuManualReadout>? gfxProof,Func<uint>? readCodecs,Action disconnect)
    {
        uint codecs=0;
        bool receivedPoll=false;
        while(Read(channel,token) is {} request)
        {
            switch((NativeRdpWorkerOperation)request.Kind)
            {
                case NativeRdpWorkerOperation.BitmapPoll:
                    var poll=NativeRdpWorkerWire.Unpack<NativeRdpBitmapPoll>(request.Payload);
                    if(!poll.ValidFor(raster.Slots))throw new InvalidDataException("Invalid RDP worker poll");
                    var frame=A3PinnedNativeBundle.PollWorkerOutput(owned,raster,poll);
                    var receipt=frame.Sustain;
                    bool terminal=receipt.Stop is not (1 or 2 or 3);
                    if(terminal || !receivedPoll)
                    {
                        string details=$"worker attempt={attempt:N} stage={(terminal?"cpu-native-ended":"cpu-native-first-poll")} " +
                            $"stop=0x{receipt.Stop:X} notice={receipt.Notice} pdus={receipt.AcceptedPdus} bitmap_updates={frame.BitmapUpdatePdus} " +
                            $"frame_bytes={receipt.FrameBytes} raster_slots={raster.Slots} path={receipt.DiagnosticPath} class={receipt.DiagnosticClass} " +
                            $"kind=0x{receipt.ProtocolKind:X} flags=0x{receipt.HeaderFlags:X} profile={receipt.ProfileMode} " +
                            $"bitmap_reason={receipt.BitmapReason} rectangles={receipt.RectangleCount} bpp={receipt.BitmapBpp} bitmap_flags=0x{receipt.BitmapFlags:X}";
                        if(terminal && receipt.DiagnosticPath==5 && receipt.DiagnosticClass==2 &&
                            receipt.ProtocolKind==9 && receipt.HeaderFlags==2 && receipt.ProfileMode!=0)
                        {
                            string reason=(receipt.ProfileMode & 255) switch {
                                1=>"pdu",2=>"rlgr",3=>"srl",4=>"missing-block",5=>"tile-bounds",
                                6=>"quant-index",7=>"missing-reference",8=>"surface-size",_=>"unknown"};
                            string repair=(receipt.ProfileMode >> 8) switch {
                                1=>"deadline",2=>"refresh-unavailable",3=>"channel-error",4=>"repeat-loss",_=>"unknown"};
                            details+=$" progressive_error={reason} repair_exit={repair}";
                        }
                        if(terminal)ApplicationLog.WriteCritical("rdp-native-startup",details);
                        else ApplicationLog.Write("rdp-native-startup",details);
                    }
                    receivedPoll=true;
                    SameStreamSessionHint hint = default;
                    if (frame.Sustain.Stop is 1 or 2 or 3 && frame.Sustain.Notice == 1)
                    {
                        try { hint = windows?.ReadWindowsSessionHint() ?? default; }
                        catch (Exception) { /* An unavailable proof must not end the bitmap transport. */ }
                    }
                    var result=new NativeRdpBitmapPollResult(frame,hint);
                    if(gfxProof==null)Reply(channel,result,token);
                    else
                    {
                        if(receipt.Stop==1 && readCodecs!=null)
                        {
                            uint current=readCodecs();
                            if(current!=codecs)
                            {
                                codecs=current;
                                ApplicationLog.Write("rdp-native-startup",$"worker attempt={attempt:N} stage=cpu-gfx-codecs mask=0x{codecs:X}");
                            }
                        }
                        Reply(channel,new NativeRdpGfxPollResult(result,terminal?default:gfxProof(),codecs),token);
                    }
                    // A terminal receipt already closed the RDP stream. The last reply
                    // belongs to the pending poll; no further Stop command is required.
                    if(terminal)return;
                    break;
                case NativeRdpWorkerOperation.Input:
                    var input=NativeRdpWorkerWire.Unpack<NativeManualRequest>(request.Payload);
                    Reply(channel,writer?.WriteInput(in input)??0x400u,token);
                    break;
                case NativeRdpWorkerOperation.Stop:
                    disconnect();
                    return;
                default:
                    throw new InvalidDataException("Unknown RDP bitmap worker request");
            }
        }
    }

#if NATIVE_A3_RETAINED_GPU
    private static void PumpGpu(A3PinnedNativeBundle bundle,nint native,NativeRdpWorkerGpuWindow window,
        IExactNativeManualInput manual,Func<nint,uint,uint>? setReduced,Func<nint,uint>? repaint,
        Func<nint,ulong,uint,uint,DevNativeOutputReply>? output,Func<SameStreamSessionHint?>? windows,
        NativeRdpWorkerChannel channel,CancellationToken token,Action disconnect)
    {
        long paint=0;
        bool terminal=false,presentationAllowed=false;
        while(Read(channel,token) is {} request)
        {
            switch((NativeRdpWorkerOperation)request.Kind)
            {
                case NativeRdpWorkerOperation.GpuPoll:
                    var poll=NativeRdpWorkerWire.Unpack<NativeRdpGpuPoll>(request.Payload);
                    if(!poll.Valid || !window.Resize())throw new InvalidDataException("Invalid RDP GPU slot");
                    presentationAllowed |= poll.Intent==0;
                    var frame=output?.Invoke(native,poll.After,poll.Intent,poll.Wait)??
                        new DevNativeOutputReply{Sustain=bundle.PollGpu(native,poll.After,poll.Intent==0,poll.Wait)};
                    terminal|=frame.Sustain.Stop is not (1 or 2 or 3);
                    var requestedPaint=window.Repaint;
                    if(presentationAllowed && repaint!=null && requestedPaint!=paint && window.IsShown)
                    {
                        if(poll.Intent==0 && frame.Sustain.PublishedSequence>poll.After || repaint(native)!=1)
                            paint=requestedPaint;
                    }
                    Reply(channel,new NativeRdpGpuPollResult(frame,bundle.ReadGpuStatus(native)),token);
                    break;
                case NativeRdpWorkerOperation.GpuReduction:
                    uint cadence=NativeRdpWorkerWire.Unpack<uint>(request.Payload);
                    Reply(channel,cadence<=1?setReduced?.Invoke(native,cadence)??0x104u:0x100u,token);
                    break;
                case NativeRdpWorkerOperation.GpuRepaint:
                    Reply(channel,presentationAllowed ? repaint?.Invoke(native)??0x104u : 0x104u,token);
                    break;
                case NativeRdpWorkerOperation.GpuStatus:
                    Reply(channel,bundle.ReadGpuStatus(native),token);
                    break;
                case NativeRdpWorkerOperation.GpuManualScope:
                    var facts=NativeRdpWorkerWire.Unpack<NativeRdpManualProbe>(request.Payload);
                    Reply(channel,manual.ReadManualScope(facts.PresenterEpoch,facts.Painted)??default,token);
                    break;
                case NativeRdpWorkerOperation.Input:
                    var input=NativeRdpWorkerWire.Unpack<NativeManualRequest>(request.Payload);
                    Reply(channel,manual.WriteManualInput(in input),token);
                    break;
                case NativeRdpWorkerOperation.WindowsSession:
                    Reply(channel,windows?.Invoke()??default,token);
                    break;
                case NativeRdpWorkerOperation.Stop:
                    if(!terminal)disconnect();
                    return;
                default:
                    throw new InvalidDataException("Unknown RDP GPU worker request");
            }
        }
    }
#endif
}
#endif
