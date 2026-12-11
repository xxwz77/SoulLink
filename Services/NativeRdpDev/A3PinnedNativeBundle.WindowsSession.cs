using System.Runtime.InteropServices;

namespace SoulLink.Services;

internal sealed partial class A3PinnedNativeBundle
{
    private const string NativeWindowsSessionSize="sl_native_local_session_evidence_size_v1";
    private const string NativeWindowsSessionExport="sl_native_local_session_evidence_v1";

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeWindowsSessionPacket
    {
        internal const uint Bytes=32;
        public uint Size,Status;
        public ulong TransportEpoch,ShareEpoch;
        public uint ShareId,SessionId;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint NativeWindowsSessionReader(nint nativeOwner,out NativeWindowsSessionPacket result);

    private NativeWindowsSessionReader? TryLoadWindowsSessionHint()
    {
        if(!_deferred || !_outputControl || !Has(NativeWindowsSessionSize) || !Has(NativeWindowsSessionExport) ||
            Marshal.SizeOf<NativeWindowsSessionPacket>()!=NativeWindowsSessionPacket.Bytes ||
            Call(NativeWindowsSessionSize)!=NativeWindowsSessionPacket.Bytes)return null;
        var read=Get<NativeWindowsSessionReader>(NativeWindowsSessionExport);
        return read(0,out var guard)==0x100 && guard.TransportEpoch==0 && guard.ShareEpoch==0 &&
            guard.ShareId==0 && guard.SessionId==0?read:null;
    }

    private static SameStreamSessionHint? ReadVerifiedWindowsHint(NativeWindowsSessionReader read,nint owner)
    {
        if(read(owner,out var packet)!=0 || packet.Size!=NativeWindowsSessionPacket.Bytes || packet.Status!=0)return null;
        var hint=new SameStreamSessionHint(packet.TransportEpoch,packet.ShareEpoch,packet.ShareId,packet.SessionId);
        return hint.Valid?hint:null;
    }

    internal bool VerifyNativeWindowsSessionAbiWithoutSocket()=>TryLoadWindowsSessionHint()!=null;
}