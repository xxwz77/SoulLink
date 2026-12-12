#if NATIVE_A3_TAB_GFX_DIAGNOSTIC
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace SoulLink.Services;

internal sealed partial class A3PinnedNativeBundle
{
    private const string A3TabGraphicsDll="soullink_official_login_a3_gfx.dll";
    private const string A3TabGraphicsHash="F550416D2C139C00BE92BC0E55ECDFE2D8BE32FDA2D9407BC85B532AA2174FC4";
    private const string A3AvcProbeExport="sl_native_probe_a3_avc420_d3d11_v3";
    private const string A3RenderedProbeExport="sl_native_probe_a3_rendered_cpu_v4";
    private const string A3RenderedReplySizeExport="sl_native_probe_a3_rendered_reply_size_v4";
    [StructLayout(LayoutKind.Sequential)]
    internal struct A3AvcProbeReply
    {
        public uint Status,Wire,ReceivedUnits,LastFrame,LastSurface,LastUnitLength;
        public uint GpuStage,GpuHresult,TextureWidth,TextureHeight,LuidLow;
        public int LuidHigh;
        public uint CapVersion,CapFlags,CapLength,CapDecision;
        public uint BridgeStage,BridgeHresult,TextureBind,TextureArraySize,Subresource,DirectViewHresult;
        public uint DirectFrames,GpuCopies,GpuDispatches,CpuReadbacks,BridgeSubmitUs,BridgeCompletionUs,TextureCpuAccess,TextureUsage;
        internal bool IsProven(uint low,int high)=>Status==0 && Wire==1 && GpuStage==18 &&
            ReceivedUnits>0 && TextureWidth>0 && TextureHeight>0 && LuidLow==low && LuidHigh==high &&
            BridgeStage==8 && GpuDispatches==1 && CpuReadbacks==0 && DirectFrames+GpuCopies==1;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint RunA3AvcProbe(ref StartRequest input,ref DeferredRequest authorization,
        ushort width,ushort height,uint adapterLow,int adapterHigh,out A3AvcProbeReply reply);

    [StructLayout(LayoutKind.Sequential)]
    internal struct A3RenderedProbeReply
    {
        public uint Status,Wire,CapVersion,CapFlags,CapLength,CapDecision,NativeCode,NativePhase,NativeDetail;
        public uint AvcFrames,RenderedRegions,CodecMask,LastFrame,DecodeDrops;
        public uint DropsBeforeNamed,BitmapDropsBeforeNamed,BitmapDropsAfterNamed;
        public uint FirstDropCodec,FirstDropSurface,FirstDropLc,FirstDropRegionWidth,FirstDropRegionHeight;
        public uint FirstDropStage,FirstDropCodedWidth,FirstDropCodedHeight,FirstDropMfStage,FirstDropMfHresult;
        public uint QueuedPackets,QueuedBytes,ReplayedPackets,NamedAttested;
        internal bool IsProven => Status==0 && Wire==1 && NamedAttested==1 && AvcFrames>=3 && RenderedRegions>0 && CodecMask!=0 && DecodeDrops==0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint RunA3RenderedProbe(ref StartRequest input,ref DeferredRequest authorization,
        ushort width,ushort height,out A3RenderedProbeReply reply);

    private delegate (uint Returned,T Reply) RunA3Probe<T>(ref StartRequest input,ref DeferredRequest authorization)
        where T : struct;

    internal static A3PinnedNativeBundle? OpenA3TabGraphicsProbe(string root,bool renderedCpu=false)
    {
        var bundle=OpenPinned(root,false,true,true,true,true,a3GraphicsProbe:true);
        if(bundle==null)return null;
        if(bundle.VerifyDeferredAbiWithoutSocket() && (renderedCpu
            ? bundle.Has(A3RenderedProbeExport) && bundle.Has(A3RenderedReplySizeExport)
                && bundle.Call(A3RenderedReplySizeExport)==124 && Marshal.SizeOf<A3RenderedProbeReply>()==124
            : bundle.Has(A3AvcProbeExport) && Marshal.SizeOf<A3AvcProbeReply>()==120))return bundle;
        bundle.Dispose();
        return null;
    }

    internal (uint Returned,A3AvcProbeReply Reply)? ProbeExactA3Avc(SoulLinkNativeTarget exact,
        DevRdpRasterSize requested,DeferredPeerEvidence evidence,Socket socket,NativeDeferredCredentialGate gate,
        uint low,int high,Func<bool> current,CancellationToken token)
    {
        if((low==0 && high==0) || !Has(A3AvcProbeExport))return null;
        var probe=Get<RunA3AvcProbe>(A3AvcProbeExport);
        return ProbeExactA3(target:exact,requested,evidence,socket,gate,current,token,
            (ref StartRequest input,ref DeferredRequest authorization) =>
            {
                uint status=probe(ref input,ref authorization,requested.Width,requested.Height,low,high,out var reply);
                return (status,reply);
            });
    }

    internal (uint Returned,A3RenderedProbeReply Reply)? ProbeExactA3Rendered(SoulLinkNativeTarget exact,
        DevRdpRasterSize requested,DeferredPeerEvidence evidence,Socket socket,NativeDeferredCredentialGate gate,
        Func<bool> current,CancellationToken token)
    {
        if(!Has(A3RenderedProbeExport))return null;
        var probe=Get<RunA3RenderedProbe>(A3RenderedProbeExport);
        return ProbeExactA3(target:exact,requested,evidence,socket,gate,current,token,
            (ref StartRequest input,ref DeferredRequest authorization) =>
            {
                uint status=probe(ref input,ref authorization,requested.Width,requested.Height,out var reply);
                return (status,reply);
            });
    }

    private (uint Returned,T Reply)? ProbeExactA3<T>(SoulLinkNativeTarget target,
        DevRdpRasterSize requested,DeferredPeerEvidence evidence,Socket socket,NativeDeferredCredentialGate gate,
        Func<bool> current,CancellationToken token,RunA3Probe<T> probe) where T : struct =>
        ProbeExactDeferred(target,requested,evidence,socket,gate,current,token,3,probe);

    private (uint Returned,T Reply)? ProbeExactDeferred<T>(SoulLinkNativeTarget target,
        DevRdpRasterSize requested,DeferredPeerEvidence evidence,Socket socket,NativeDeferredCredentialGate gate,
        Func<bool> current,CancellationToken token,uint role,RunA3Probe<T> probe) where T : struct
    {
        var pins=new List<GCHandle>();
        try
        {
            if(role is not (2 or 3 or 4) || ExactRole(target)!=role || !requested.EligibleForRequest || !evidence.Valid ||
                token.IsCancellationRequested || !current())return null;
            if(!IPAddress.TryParse(target.Host,out var ip) || !IPAddress.IsLoopback(ip) ||
                !new IPEndPoint(ip,target.Port).Equals(socket.RemoteEndPoint))return null;
            var envelope=BuildDeferredEnvelope(target,pins);
            NativeDeferredCredentialGate.SupplyExport callback=gate.Supply;
            var request=new DeferredRequest{Size=96,Abi=DeferredAbi,Role=role,
                Evidence=Convert.FromHexString(evidence.OsSha256+evidence.PeerSha256),
                Supply=Marshal.GetFunctionPointerForDelegate(callback)};
            var handle=socket.SafeHandle;
            if(handle.IsClosed || handle.IsInvalid || token.IsCancellationRequested || !current())return null;
            envelope.OwnedSocket=unchecked((ulong)handle.DangerousGetHandle().ToInt64());
            if(envelope.OwnedSocket is 0 or ulong.MaxValue)return null;
            handle.SetHandleAsInvalid();
            var result=probe(ref envelope,ref request);
            GC.KeepAlive(callback);
            return result;
        }
        finally {foreach(var p in pins)p.Free();}
    }
}
#endif
