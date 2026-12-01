namespace SoulLink.Relay;

// Queue metrics describe the agent's per-viewer buffers, not packet loss on the wire.
internal sealed record StreamHealthSnapshot(string? Encoder, long? FirstFrameMs, long CaptureMisses,
    long EncoderWaits, long QueueDrops, long? QueueAgeMs, long? QueuePeakMs);
