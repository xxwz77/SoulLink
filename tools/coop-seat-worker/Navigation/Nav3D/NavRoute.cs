using System.Collections.Immutable;
using System.Numerics;

namespace SoulLink.CoopSeat;

// Coordinates are metres in the BGI horizontal frame. Points are foot positions.
// Incomplete sections carry a failure together with the checked prefix only.
internal enum NavMotion { Ground, Wait, Jump, Glide, Fall, Climb, Vault, Face, Step, Interact, Plunge }

internal sealed record NavLeg(int NodeId, NavMotion Motion, ImmutableArray<Vector3> Points)
{
    public int? DurationMs { get; init; }
    public SeatCommand? Command { get; init; }
    public int? ActionIndex { get; init; }
    public bool AvatarBranchOnly { get; init; }
    public string? Uncertainty { get; init; }
    public NavAirState? Air { get; init; }
    public NavClimbContact? Climb { get; init; }
    public NavCollision? Slide { get; init; }
}

internal sealed record NavSection(int TeleportNodeId, Vector3 Anchor, ImmutableArray<NavLeg> Legs)
{
    public float VerifiedLandingRadius { get; init; }
    public ImmutableArray<NavLandingDisk> LandingArea { get; init; } = [];

}

internal readonly record struct NavLandingDisk(Vector3 Foot, float Radius);

internal readonly record struct NavFace(Vector3 A, Vector3 B, Vector3 C);
internal sealed record NavCollision(Vector3 FootAtContact, NavFace Face);
internal sealed class NavCollisionException(NavCollision hit) :
    InvalidOperationException($"角色体积碰撞 {hit.FootAtContact}。")
{
    internal NavCollision Hit { get; } = hit;
}

internal sealed record NavBreak(int TeleportNodeId, int NodeId, string Stage,
    string Mode, string Action, Vector3? LastChecked, string Reason, NavCollision? Collision = null)
{
    // A sequence may fail on a later airborne leg. NodeId remains the first
    // uncommitted input and therefore still defines the prefix boundary.
    public int EncounteredAt { get; init; } = NodeId;
}

internal sealed record NavSectionResult(int TeleportNodeId, Vector3? Arrival, NavSection? Geometry, NavBreak? Failure)
{
    // Diagnostic hypotheses always start at the same anchor. Never hand these
    // legs to the XY tracker or count them towards a completed section.
    public NavSection? Diagnostic { get; init; }
    public NavBreak? DiagnosticBreak { get; init; }
}

internal sealed record NavRoute(ImmutableArray<NavSectionResult> Sections)
{
    public NavBreak? FirstBreak => Sections.FirstOrDefault(s => s.Failure != null)?.Failure;
    public bool GroundGeometryComplete => !Sections.IsDefaultOrEmpty &&
        Sections.All(s => s.Geometry != null && s.Failure == null && s.Diagnostic == null &&
            s.DiagnosticBreak == null && !s.Geometry.Legs.Any(l => l.Uncertainty != null));
}
