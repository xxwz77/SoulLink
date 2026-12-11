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
        var message=NativeRdpWorkerWire.Require(await channel.ReceiveAsync(lifetime),NativeRdpWorkerOperation.Open);
        var request=message.ReadJson<NativeRdpWorkerOpen>();
        var plan=request.Approval;
        if(plan==null || plan.Target==null || !plan.ValidFor(plan.Target) || !request.Evidence.Valid ||
            plan.PeerSha256!=request.Evidence.PeerSha256 ||
            NativeDeferredEnrollment.Slot(plan.Target) != context.Slot ||
            !NativeRdpTargetConfiguration.IsExact(plan.Target) ||
            !string.Equals(plan.Target.Login,context.Login,StringComparison.OrdinalIgnoreCase) ||
            request.Graphics!=(request.RasterSection==0) || request.Graphics!=(request.WakeEvent==0))
            throw new InvalidDataException("Invalid exact RDP worker scope");

#if NATIVE_A3_RETAINED_GPU
        if(request.Graphics && !A3TabGraphicsDiagnostic.SupportsSavedGpuScope(plan.Target))
            throw new InvalidDataException("GPU is unavailable for this RDP target");
        using var window=request.Graphics
            ?await Application.Current.Dispatcher.InvokeAsync(()=>new NativeRdpWorkerGpuWindow(request.GpuParent,context.HostPid))
            :null;
#else
        if(request.Graphics)throw new InvalidDataException("GPU RDP worker was not built");
#endif
        using var raster=request.Graphics?null:NativeRdpWorkerRaster.Receive(request.RasterSection,plan.Requested);
        using var wake=request.Graphics?null:NativeRdpWorkerInputWake.Receive(request.WakeEvent);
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
            NativeRdpWorkerStarted result=new(NativePeerOutcome.Rejected,NativeLoginOutcome.Unknown);
            A3PinnedNativeBundle? bundle=null;
            nint native=0;
            try
            {
                string folder=context.PackageDirectory;
                var target=plan.Target;
                bundle=A3PinnedNativeBundle.OpenDeferred(folder,context.Slot);
                if(bundle==null || bundle.SnapshotDeferredPeer(target)!=request.Evidence || !Current())return;
#if NATIVE_A3_RETAINED_GPU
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
                ApplicationLog.Write("rdp-native-startup",$"worker attempt={context.Attempt:N} stage=verified-transport-open rendering={(request.Graphics?"GPU":"CPU")}");
#if NATIVE_A3_RETAINED_GPU
                if(window!=null)
                {
                    var login=bundle.StartApprovedGpu(target,plan.Requested,request.Evidence,socket,auth,
                        request.AdapterLow,request.AdapterHigh,window.Handle,request.Offer,Current,token);
                    native=login.Session;
                    if(native==0)
                    {
                        if(login.Status==0x30c)result=new(NativePeerOutcome.Unknown,NativeLoginOutcome.SizeMismatch,login.Negotiated);
                        return;
                    }
                    var manual=bundle.BindGpuManual(native,context.Attempt,plan.Requested);
                    var setReduced=bundle.BindGpuReduction();
                    var repaint=bundle.BindGpuFrozenRepaint();
                    var output=bundle.BindGpuOutput();
                    var readWindows=bundle.BindGpuWindowsSession(native);
                    if(manual==null)return;
                    result=new(NativePeerOutcome.Verified,NativeLoginOutcome.Authenticated,login.Negotiated,
                        window.Handle,true,setReduced!=null,repaint!=null,output!=null);
                    started.TrySetResult(result);
                    startPolling.Task.WaitAsync(token).GetAwaiter().GetResult();
                    PumpGpu(bundle,native,window,manual,setReduced,repaint,output,readWindows,channel,token);
                    return;
                }
#endif
                var bitmap=bundle.StartApprovedDeferred(target,plan.Requested,request.Evidence,socket,auth,Current,token,false);
                native=bitmap.Session;
                ApplicationLog.Write("rdp-native-startup",
                    $"worker attempt={context.Attempt:N} stage=cpu-activation status=0x{bitmap.Status:X} retained={(native!=0?1:0)}");
                if(native==0)
                {
                    result=bitmap.Status==0x30c
                        ?new(NativePeerOutcome.Unknown,NativeLoginOutcome.SizeMismatch,bitmap.Negotiated)
                        :new(NativePeerOutcome.Rejected,NativeLoginOutcome.Unknown);
                    return;
                }
                using var raw=bundle.HoldSustained(native,false);
                native=0;bundle=null; // the sustained lease now owns the DLL and transport
                if(raw is not IDevSustainOutputNative owned || raster==null)return;
                var writer=owned as IDevSustainManualWriter;
                var windows=owned as IExactWindowsSessionHint;
                using var wakeListener=wake?.Subscribe((owned as IDevInputWakeHint)?.WakeOnInput);
                result=new(NativePeerOutcome.Verified,NativeLoginOutcome.Authenticated,bitmap.Negotiated,
                    Manual:writer is {HasManualWriter:true},Output:true,InputWake:wakeListener!=null);
                started.TrySetResult(result);
                startPolling.Task.WaitAsync(token).GetAwaiter().GetResult();
                PumpBitmap(context.Attempt,owned,raster,writer,windows,channel,token);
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
        IExactWindowsSessionHint? windows,NativeRdpWorkerChannel channel,CancellationToken token)
    {
        var pixels=new byte[raster.Capacity];
        bool receivedPoll=false,reportedTerminal=false;
        try
        {
            while(Read(channel,token) is {} request)
            {
                switch((NativeRdpWorkerOperation)request.Kind)
                {
                    case NativeRdpWorkerOperation.BitmapPoll:
                        var poll=NativeRdpWorkerWire.Unpack<NativeRdpBitmapPoll>(request.Payload);
                        if(poll.Copy>1 || poll.Intent>1 || poll.Wait is 0 or >DevSustainSession.PollWaitMs ||
                            poll.Copy!=0 && poll.Intent!=0)throw new InvalidDataException("Invalid RDP worker poll");
                        var frame=owned.PollOutput(poll.Copy==1?pixels:null,poll.After,poll.Wait,poll.Intent);
                        var receipt=frame.Sustain;
                        bool terminal=receipt.Stop is not (1 or 2 or 3);
                        if(terminal ? !reportedTerminal : !receivedPoll)
                        {
                            string details=$"worker attempt={attempt:N} stage={(terminal?"cpu-native-ended":"cpu-native-first-poll")} " +
                                $"stop=0x{receipt.Stop:X} notice={receipt.Notice} pdus={receipt.AcceptedPdus} bitmap_updates={frame.BitmapUpdatePdus} " +
                                $"frame_bytes={receipt.FrameBytes} path={receipt.DiagnosticPath} class={receipt.DiagnosticClass} " +
                                $"kind=0x{receipt.ProtocolKind:X} flags=0x{receipt.HeaderFlags:X} profile={receipt.ProfileMode} " +
                                $"bitmap_reason={receipt.BitmapReason} rectangles={receipt.RectangleCount} bpp={receipt.BitmapBpp} bitmap_flags=0x{receipt.BitmapFlags:X}";
                            if(terminal)ApplicationLog.WriteCritical("rdp-native-startup",details);
                            else ApplicationLog.Write("rdp-native-startup",details);
                        }
                        receivedPoll=true;
                        reportedTerminal|=terminal;
                        if(poll.Copy==1 && receipt.Stop==1 && receipt.FrameBytes==pixels.Length)raster.Publish(pixels);
                        SameStreamSessionHint hint = default;
                        if (frame.Sustain.Stop is 1 or 2 or 3 && frame.Sustain.Notice == 1)
                        {
                            try { hint = windows?.ReadWindowsSessionHint() ?? default; }
                            catch (Exception) { /* An unavailable proof must not end the bitmap transport. */ }
                        }
                        Reply(channel,new NativeRdpBitmapPollResult(frame,hint),token);
                        break;
                    case NativeRdpWorkerOperation.Input:
                        var input=NativeRdpWorkerWire.Unpack<NativeManualRequest>(request.Payload);
                        Reply(channel,writer?.WriteInput(in input)??0x400u,token);
                        break;
                    case NativeRdpWorkerOperation.Stop:
                        return;
                    default:
                        throw new InvalidDataException("Unknown RDP bitmap worker request");
                }
            }
        }
        finally{CryptographicOperations.ZeroMemory(pixels);}
    }

#if NATIVE_A3_RETAINED_GPU
    private static void PumpGpu(A3PinnedNativeBundle bundle,nint native,NativeRdpWorkerGpuWindow window,
        IExactNativeManualInput manual,Func<nint,uint,uint>? setReduced,Func<nint,uint>? repaint,
        Func<nint,ulong,uint,DevNativeOutputReply>? output,Func<SameStreamSessionHint?>? windows,
        NativeRdpWorkerChannel channel,CancellationToken token)
    {
        long paint=0;
        while(Read(channel,token) is {} request)
        {
            switch((NativeRdpWorkerOperation)request.Kind)
            {
                case NativeRdpWorkerOperation.GpuPoll:
                    var poll=NativeRdpWorkerWire.Unpack<NativeRdpGpuPoll>(request.Payload);
                    if(poll.Intent>2 || !window.Resize())throw new InvalidDataException("Invalid RDP GPU slot");
                    var frame=output?.Invoke(native,poll.After,poll.Intent)??
                        new DevNativeOutputReply{Sustain=bundle.PollGpu(native,poll.After,poll.Intent==0)};
                    var requestedPaint=window.Repaint;
                    if(repaint!=null && requestedPaint!=paint && window.IsShown)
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
                    Reply(channel,repaint?.Invoke(native)??0x104u,token);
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
                    return;
                default:
                    throw new InvalidDataException("Unknown RDP GPU worker request");
            }
        }
    }
#endif
}
#endif
