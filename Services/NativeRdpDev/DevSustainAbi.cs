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

    // Only the already authenticated stream can report a recoverable 0x5.
    // This method adds no fields to the native wire layout.
    internal readonly bool UnsupportedOn(ulong transport, ulong generation, uint shareId) =>
        Stop == 5 && Notice == 1 && Reserved == 0 && FrameBytes == 0 &&
        Transport != 0 && ShareEpoch is > 0 and <= long.MaxValue && Share != 0 &&
        Transport == transport && ShareEpoch == generation && Share == shareId;
}
