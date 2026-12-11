using System;
using System.Buffers.Binary;
using System.Windows.Controls;

namespace SoulLink.Rdp.ViewerProof;

internal readonly record struct NativeFrameRoute(
    ulong TransportEpoch, ulong ShareGeneration, uint ShareId, int Width, int Height);

// Data-only ABI. This parser can't mint an authenticated lease, prepare a
// transport, validate authorization, or report an active remote connection.
internal readonly ref struct NativeCompleteFrame
{
    private const int Header=48;
    internal NativeFrameRoute Route { get; }
    internal long Revision { get; }
    internal int Stride { get; }
    internal ReadOnlySpan<byte> Pixels { get; }

    private NativeCompleteFrame(NativeFrameRoute route,long revision,int stride,ReadOnlySpan<byte> pixels)
    {
        Route=route; Revision=revision; Stride=stride; Pixels=pixels;
    }

    internal static bool TryDecode(ReadOnlySpan<byte> bytes,out NativeCompleteFrame frame)
    {
        frame=default;
        if (bytes.Length<Header || !bytes[..4].SequenceEqual("SLF1"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..])!=1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..])!=Header) return false;
        int w=BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]), h=BinaryPrimitives.ReadUInt16LittleEndian(bytes[10..]);
        if (w is <200 or >4096 || h is <200 or >4096) return false;
        uint pitch=BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]),
            payload=BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]),
            id=BinaryPrimitives.ReadUInt32LittleEndian(bytes[20..]);
        ulong epoch=BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]),
            gen=BinaryPrimitives.ReadUInt64LittleEndian(bytes[32..]),
            rev=BinaryPrimitives.ReadUInt64LittleEndian(bytes[40..]);
        if (pitch!=w*4 || payload!=pitch*h || payload!=bytes.Length-Header ||
            id==0 || epoch==0 || gen is 0 or >long.MaxValue || rev is 0 or >long.MaxValue) return false;
        frame=new(new(epoch,gen,id,w,h),(long)rev,(int)pitch,bytes[Header..]);
        return true;
    }
}

// Stable typed Windows seam once a genuine native authorized application
// stream exists. No issuer currently present. A future issuer MUST check real
// same-stream TLS/SSPI owner transfer, licensing, actual Confirm send and
// server finalization under that physical Attempt, and map it exactly once.
// An Attempt label, draft Confirm bytes or a diagnostics "BoundOnly" result
// are never instances of this type. There is no fixture minting overload.
internal sealed class ActivatedNativeShare
{
    internal object NativeAttempt { get; }
    internal NativeFrameRoute Route { get; }
    private readonly Func<bool> _stillOwnsActivatedShare;
    private ActivatedNativeShare(object nativeAttempt,NativeFrameRoute route,Func<bool> stillOwnsActivatedShare) =>
        (NativeAttempt,Route,_stillOwnsActivatedShare)=(nativeAttempt,route,stillOwnsActivatedShare);
    internal bool IsCurrent() => _stillOwnsActivatedShare();
    internal static ActivatedNativeShare? FromVerifiedNativeRead(SoulLink.Rdp.NativeShell.A3FirstFrameCarrier carrier)
        => carrier.Current ? new(carrier,carrier.Route,()=>carrier.Current) : null;
}

internal sealed class WindowsRdpApplicationHost
{
    private readonly WpfFramePresenter _presenter;
    internal WindowsRdpApplicationHost(WpfFramePresenter presenter) => _presenter=presenter;

    internal ActiveFrames? TryBindLive(ActivatedNativeShare? approved)
    {
        if (approved==null || !approved.IsCurrent() || approved.Route.ShareGeneration is 0 or >long.MaxValue)
            return null;
        var scope=_presenter.BindPresentation(approved.NativeAttempt,(long)approved.Route.ShareGeneration);
        return new ActiveFrames(_presenter,scope,approved);
    }

    // These notifications are about already ordered native decode work. The
    // authenticated actor supplies continuous ordinals across commits and
    // coverage failures. A detached/revoked receipt cannot publish pixels.
    internal sealed class ActiveFrames
    {
        private readonly object _gate=new();
        private readonly GraphicsRecoveryBoundary _graphics;
        private readonly WpfFramePresenter _presenter;
        private readonly ViewScope _scope;
        private readonly ActivatedNativeShare _approved;
        private long _latestRevision;
        internal ActiveFrames(WpfFramePresenter presenter,ViewScope scope,ActivatedNativeShare approved) =>
            (_graphics,_presenter,_scope,_approved)=(new(presenter,scope),presenter,scope,approved);

        internal bool SetLocalPresentationVisible(ActivatedNativeShare same,bool visible) =>
            ReferenceEquals(_approved,same) && _approved.IsCurrent() && _presenter.SetPresentationVisible(_scope,visible);

        internal CommitResult OnComplete(ActivatedNativeShare same,long decoderOrdinal,ReadOnlySpan<byte> packet)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_approved,same) || !_approved.IsCurrent()) return CommitResult.Stale;
                if (!NativeCompleteFrame.TryDecode(packet,out var frame) || frame.Route!=_approved.Route)
                    return CommitResult.InvalidFrame;
                if (frame.Revision<=_latestRevision) return CommitResult.Stale;
                var result=_graphics.Observe(_scope,decoderOrdinal,DecodeOutcome.OutputBufferCommitted,
                    frame.Route.Width,frame.Route.Height,frame.Stride,frame.Pixels);
                if (result is CommitResult.Consumed or CommitResult.CommittedWithoutPaint)
                    _latestRevision=frame.Revision;
                return result;
            }
        }

        internal CommitResult OnProgress(ActivatedNativeShare same,long decoderOrdinal,DecodeOutcome progress)
        {
            if (!ReferenceEquals(_approved,same) || !_approved.IsCurrent()) return CommitResult.Stale;
            if (progress is not (DecodeOutcome.PartialCoverage or DecodeOutcome.RecoverableDecodeFailure))
                return CommitResult.InvalidFrame;
            return _graphics.Observe(_scope,decoderOrdinal,progress);
        }

        internal bool OnTransportLost(ActivatedNativeShare same) =>
            ReferenceEquals(_approved,same) && _graphics.MarkTransportLost(_scope);
        internal bool OnShareDeactivated(ActivatedNativeShare same)
        {
            // The owner may already have revoked its generation on the native
            // side. Match the exact sealed identity, not merely share metadata.
            lock (_gate)
                return ReferenceEquals(_approved,same) && _graphics.RetireGeneration(_scope);
        }
        internal GraphicsStatus Status() => _graphics.Status();
    }
}

// Dedicated disconnected review surface, separate from any live host and
// no input authority. Only the offline test program uses this entry point.
internal sealed class OfflineCapturedFramePreview : IDisposable
{
    private readonly WpfFramePresenter _presenter;
    private readonly ViewScope _scope;
    internal Image Image { get; }=new();
    internal OfflineCapturedFramePreview()
    {
        _presenter=new WpfFramePresenter(Image);
        _scope=_presenter.BindPresentation(new object(),1);
    }
    internal bool ShowCompleteCapture(ReadOnlySpan<byte> data) => NativeCompleteFrame.TryDecode(data,out var parsed) &&
        _presenter.PostCompleted(_scope,parsed.Revision,parsed.Route.Width,parsed.Route.Height,parsed.Stride,parsed.Pixels);
    internal long? DisplayedOfflineRevision => _presenter.VisibleRevision(_scope);
    public void Dispose() => _presenter.Dispose();
}
