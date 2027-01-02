#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal enum NativeRdpWorkerOperation : byte
{
    Open=16,Peer,Credential,Started,BitmapPoll,GpuPoll,GpuStatus,GpuReduction,GpuRepaint,
    GpuManualScope,Input,WindowsSession,Stop,Result
}

internal sealed record NativeRdpWorkerOpen(NativeTabApproval Approval,DeferredPeerEvidence Evidence,
    long RasterSection,long WakeEvent,long GpuParent,uint AdapterLow,int AdapterHigh,uint Offer,bool CpuGfx=false,int RasterSlots=1,
    bool BitmapAlreadyTried=false,bool EnableInputWake=false,long ClipboardGate=0,int AudioMode=2)
{
    internal bool Graphics => GpuParent!=0;
}

// Use the positional constructor so a legacy reply missing RasterSlots means one slot.
[method: System.Text.Json.Serialization.JsonConstructor]
internal readonly record struct NativeRdpWorkerStarted(NativePeerOutcome Peer,NativeLoginOutcome Login,
    DevRdpRasterSize? Raster=null,long GpuWindow=0,bool Manual=false,bool Reduced=false,bool Repaint=false,bool Output=false,
    bool InputWake=false,bool CpuGfx=false,int RasterSlots=1,uint ModuleStatus=0);

// Copy=0 pumps without a raster. Otherwise it selects a negotiated slot (1..RasterSlots).
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct NativeRdpBitmapPoll(ulong After,uint Wait,uint Intent,uint Copy)
{
    internal bool ValidFor(int slots)=>Copy<=slots && Intent<=1 &&
        Wait is >=NativeManualInputController.MinimumPollMs and <=DevSustainSession.PollWaitMs &&
        (Copy==0 || Intent==0);
}
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct NativeRdpBitmapPollResult(DevNativeOutputReply Output, SameStreamSessionHint Windows);
#if NATIVE_A3_RETAINED_GPU
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct NativeRdpGfxPollResult(NativeRdpBitmapPollResult Frame,A3PinnedNativeBundle.GpuManualReadout Proof,uint CodecMask);
#endif
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct NativeRdpGpuPoll(ulong After,uint Intent,uint Wait)
{
    internal bool Valid => Intent<=2 && Wait is >=NativeManualInputController.MinimumPollMs and <=DevSustainSession.PollWaitMs;
}
#if NATIVE_A3_RETAINED_GPU
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct NativeRdpGpuPollResult(DevNativeOutputReply Poll,A3PinnedNativeBundle.GpuReadout Status);
#endif
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct NativeRdpManualProbe(long PresenterEpoch,ulong Painted);

internal static class NativeRdpWorkerWire
{
    internal static async ValueTask Send<T>(NativeRdpWorkerChannel channel, NativeRdpWorkerOperation kind,
        T value, CancellationToken token) where T:unmanaged =>
        await channel.SendAsync((byte)kind,Pack(value),token).ConfigureAwait(false);

    internal static byte[] Pack<T>(T value) where T:unmanaged =>
        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value,1)).ToArray();

    internal static T Unpack<T>(ReadOnlyMemory<byte> payload) where T:unmanaged
    {
        if(payload.Length!=Unsafe.SizeOf<T>())throw new InvalidDataException("Wrong RDP worker response size");
        return MemoryMarshal.Read<T>(payload.Span);
    }

    internal static NativeRdpWorkerMessage Require(NativeRdpWorkerMessage? incoming,NativeRdpWorkerOperation operation)
    {
        if(incoming is not {} message) throw new EndOfStreamException("RDP worker closed its connection.");
        if(message.Kind!=(byte)operation)
            throw new InvalidDataException("Unexpected RDP worker response");
        return message;
    }
}
#endif
