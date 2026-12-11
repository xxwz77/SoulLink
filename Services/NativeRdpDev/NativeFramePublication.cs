using System;
using System.IO; using System.Threading; using System.Threading.Tasks;
using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoulLink.Rdp.ViewerProof;

namespace SoulLink.Rdp.NativeShell;

internal enum LocalFrameReadStatus { Complete, EndOfInput, InvalidFraming }
internal readonly record struct LocalFrameRead(LocalFrameReadStatus Status, byte[]? Packet = null);

/// <summary>One bounded frame from the existing SLF1 native publication ABI, not an RDP transport or codec.</summary>
internal static class Slf1PublicationReader
{
    private const int HeaderBytes = 48;
    private const int MaximumDimension = 4096;
    private const int MinimumDimension = 200;

    internal static async ValueTask<LocalFrameRead> ReadAsync(Stream stream, int expectedWidth, int expectedHeight,
        CancellationToken ct)
    {
        if (!stream.CanRead || expectedWidth is < MinimumDimension or > MaximumDimension ||
            expectedHeight is < MinimumDimension or > MaximumDimension)
            return new(LocalFrameReadStatus.InvalidFraming);

        // Size is bounded by the existing per-share profile, never by an untrusted length.
        int payloadBytes = expectedWidth * expectedHeight * 4;
        byte[] header = new byte[HeaderBytes];
        int prefix = await stream.ReadAtLeastAsync(header, HeaderBytes, throwOnEndOfStream: false,
            cancellationToken: ct).ConfigureAwait(false);
        if (prefix == 0) return new(LocalFrameReadStatus.EndOfInput);
        if (prefix != HeaderBytes || !HeaderMatches(header, expectedWidth, expectedHeight, payloadBytes))
            return new(LocalFrameReadStatus.InvalidFraming);
        byte[] packet = GC.AllocateUninitializedArray<byte>(HeaderBytes + payloadBytes);
        header.CopyTo(packet, 0);
        int read = await stream.ReadAtLeastAsync(packet.AsMemory(HeaderBytes), payloadBytes,
            throwOnEndOfStream: false, cancellationToken: ct).ConfigureAwait(false);
        if (read != payloadBytes || !IsExistingAbiFrame(packet)) return new(LocalFrameReadStatus.InvalidFraming);
        return new(LocalFrameReadStatus.Complete, packet);
    }

    // Only framing/size needed for a bounded read; the existing bridge owns full SLF1 validation.
    private static bool HeaderMatches(ReadOnlySpan<byte> header, int w, int h, int bytes)
        => header[..4].SequenceEqual("SLF1"u8)
           && BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) == 1
           && BinaryPrimitives.ReadUInt16LittleEndian(header[6..]) == HeaderBytes
           && BinaryPrimitives.ReadUInt16LittleEndian(header[8..]) == w
           && BinaryPrimitives.ReadUInt16LittleEndian(header[10..]) == h
           && BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) == w * 4
           && BinaryPrimitives.ReadUInt32LittleEndian(header[16..]) == bytes;

    private static bool IsExistingAbiFrame(byte[] packet) => NativeCompleteFrame.TryDecode(packet, out _);
}

internal enum PublicationResult { Accepted, CommittedWithoutPaint, Stale, InvalidFrame, MissingOrder, LocalPublicationFault }
internal enum PublicationEnd { Running, Superseded, Reactivating, TransportLost }

/// <summary>Attach a display to an already-authorized native share. Does not create, authenticate or connect a session.</summary>
internal sealed class NativePublicationSurface : IDisposable
{
    private readonly WpfFramePresenter _presenter;
    private readonly WindowsRdpApplicationHost _host;
    private PublicationLease? _current;
    private bool _disposed;

    internal NativePublicationSurface(Image image)
    {
        _presenter = new(image);
        _host = new(_presenter);
        image.Focusable = false;
        image.IsHitTestVisible = false;
    }

    // UI-thread only, and only the existing ConfirmBridge sealed receipt can bind the host.
    // Nothing in this executable implements an issuer or converts an offline token into one.
    internal PublicationLease? TryBind(ActivatedNativeShare? share)
    {
        if (_disposed || share == null || _current is { } prior && ReferenceEquals(prior.Owner, share)) return null;
        if (_host.TryBindLive(share) is not { } active) return null;
        _current?.Retire();
        return _current = new(share, active);
    }

    public void Dispose()
    {
        _disposed = true;
        _current?.Retire();
        _presenter.Dispose();
    }
}

/// <summary>
/// Runtime offers already-decoded frames or progress in one continuously numbered order.
/// A completed offer means copied to the existing graphics/presentation boundary, not painted.
/// </summary>
internal sealed class PublicationLease(ActivatedNativeShare owner, WindowsRdpApplicationHost.ActiveFrames frames)
{
    private int _busy, _retired, _localFault;

    internal ActivatedNativeShare Owner { get; } = owner;
    internal PublicationEnd End => (PublicationEnd)Volatile.Read(ref _retired);

    internal (GraphicsStatus Graphics, bool PublicationFault) Inspect()
        => (frames.Status(), Volatile.Read(ref _localFault) != 0);

    internal bool SetLocalPresentationVisible(ActivatedNativeShare same, bool visible)
        => Current(same) && frames.SetLocalPresentationVisible(same, visible);

    internal async ValueTask<PublicationResult> OnCompleteAsync(ActivatedNativeShare same, long decoderOrdinal,
        Stream localPublishedFrame, CancellationToken ct)
    {
        if (!Current(same)) return PublicationResult.Stale;
        if (!TryEnter()) return Fault();
        try
        {
            if (!Current(same)) return PublicationResult.Stale;
            if (Volatile.Read(ref _localFault) != 0) return PublicationResult.LocalPublicationFault;
            if (decoderOrdinal <= 0) return PublicationResult.InvalidFrame;
            // The native producer calls this when a complete publication is available on its own
            // local stream; this read never waits for WPF paint, including while the view is hidden.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            var frame = await Slf1PublicationReader.ReadAsync(localPublishedFrame, Owner.Route.Width,
                Owner.Route.Height, budget.Token).ConfigureAwait(false);
            if (!Current(same)) return PublicationResult.Stale;
            if (frame.Status != LocalFrameReadStatus.Complete || frame.Packet == null) return Fault();
            if (Volatile.Read(ref _localFault) != 0) return PublicationResult.LocalPublicationFault;
            return Translate(frames.OnComplete(same, decoderOrdinal, frame.Packet));
        }
        catch (IOException) { return Current(same) ? Fault() : PublicationResult.Stale; }
        catch (OperationCanceledException) { return Current(same) ? Fault() : PublicationResult.Stale; }
        finally { Exit(); }
    }

    internal PublicationResult OnProgress(ActivatedNativeShare same, long decoderOrdinal, DecodeOutcome progress)
    {
        if (!Current(same)) return PublicationResult.Stale;
        if (!TryEnter()) return Fault();
        try
        {
            if (!Current(same)) return PublicationResult.Stale;
            if (Volatile.Read(ref _localFault) != 0) return PublicationResult.LocalPublicationFault;
            if (decoderOrdinal <= 0) return PublicationResult.InvalidFrame;
            return Translate(frames.OnProgress(same, decoderOrdinal, progress));
        }
        finally { Exit(); }
    }

    // Only the actual owning native actor can signal loss. EOF/truncated publication is a local
    // bridge fault, never a claim that the authenticated remote transport disconnected.
    internal bool OnOwnerTransportLost(ActivatedNativeShare same)
    {
        if (!ReferenceEquals(Owner, same) || !TryEnd(PublicationEnd.TransportLost)) return false;
        return frames.OnTransportLost(same);
    }

    internal bool OnOwnerShareDeactivated(ActivatedNativeShare same)
    {
        if (!ReferenceEquals(Owner, same) || !TryEnd(PublicationEnd.Reactivating)) return false;
        return frames.OnShareDeactivated(same);
    }

    internal void Retire() => TryEnd(PublicationEnd.Superseded);
    private bool TryEnd(PublicationEnd end) =>
        Interlocked.CompareExchange(ref _retired, (int)end, (int)PublicationEnd.Running)
            == (int)PublicationEnd.Running;

    private bool Current(ActivatedNativeShare same)
        => ReferenceEquals(Owner, same) && Volatile.Read(ref _retired) == 0
            && Owner.IsCurrent() && frames.Status().Presentation != PresentationHealth.Detached;

    // No unbounded queue. A producer using overlapping event calls violates ordered publication:
    // stop this share locally until a real fresh binding; do not skip or guess an event.
    private bool TryEnter() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;
    private void Exit() => Volatile.Write(ref _busy, 0);
    private PublicationResult Fault()
    {
        Volatile.Write(ref _localFault, 1);
        return PublicationResult.LocalPublicationFault;
    }

    private PublicationResult Translate(CommitResult result) => result switch
    {
        CommitResult.Consumed => PublicationResult.Accepted,
        CommitResult.CommittedWithoutPaint => PublicationResult.CommittedWithoutPaint,
        CommitResult.Stale => PublicationResult.Stale,
        CommitResult.MissingOrderedInput => PublicationResult.MissingOrder,
        _ => PublicationResult.InvalidFrame
    };
}
