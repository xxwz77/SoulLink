using System.Collections.Immutable;
using System.Numerics;

namespace SoulLink.CoopSeat;

internal enum NavGripKind { Continuous, Alternating, Parapet, RailTransfer }

// Continuous strokes move along the recorded faces. For alternating grips,
// Hands[i] remains planted for the entire i-th edge. The next hand must be
// in reach before the current one is released.
internal sealed record NavClimbContact(
    ImmutableArray<Vector3> Hands, ImmutableArray<NavFace> Walls,
    Vector3 Lip, float StaminaCost, string Profile)
{
    public NavGripKind Kind { get; init; }
}
