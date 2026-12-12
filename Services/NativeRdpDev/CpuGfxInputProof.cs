namespace SoulLink.Services;

// Read on the serialized poll lane. A generation change does not authorize
// input against the previous WPF front buffer, even on the same transport.
internal interface ICpuGfxInput
{
    bool RequiresGfxProof { get; }
    uint CodecMask => 0;
    CpuGfxInputProof InputProof { get; }
}

internal readonly record struct CpuGfxInputProof(ulong Transport, ulong ShareEpoch, uint Share,
    ulong Generation, ulong Floor, ulong Published)
{
    internal bool Matches(SameStreamSessionHint? session, ulong published) =>
        session is { Valid: true } hint && hint.TransportEpoch == Transport &&
        hint.ShareEpoch == ShareEpoch && hint.ShareId == Share &&
        Generation != 0 && Floor < Published && Published == published;
}
