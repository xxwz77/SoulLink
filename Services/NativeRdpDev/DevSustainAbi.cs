using System.Runtime.InteropServices;

namespace SoulLink.Services;

[StructLayout(LayoutKind.Sequential)]
internal struct DevSustainReply
{
    public uint Stop,Notice,FrameBytes,Share;
    public ulong Transport,ShareEpoch;
    public uint DiagnosticPath,DiagnosticClass,ProtocolKind,HeaderFlags,ProfileMode,Reserved;
    public uint BitmapReason,RectangleCount,BitmapBpp,BitmapFlags;
    public ulong SurfaceSequence,AcceptedPdus,LastAcceptedMs,ThisPollMs,NamedMs,FirstCompleteMs,PublishedSequence;
}
