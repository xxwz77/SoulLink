using System.Numerics;

namespace SoulLink.CoopSeat;

// Explicitly diagnostic until calibrated for the actor and game version.
// These values describe test hypotheses, never a certificate of feasibility.
internal sealed record NavAirProfile(float Gravity = 20, float JumpSpeed = 6.6f,
    float HorizontalSpeed = 6, float GlideSpeed = 9, float GlideSink = 2,
    float OpeningClearance = 1.2f, float GlideSeconds = 20,
    float TurnRateDegrees = 120, float PlungeSpeed = 25, float MaxFallSpeed = 40)
{
    internal static readonly NavAirProfile Diagnostic = new();
    internal const string Uncalibrated = "空中运动参数及输入时机尚未按角色实测校准。";
}

internal sealed record NavAirState(Vector3 EntryVelocity, Vector3 ExitVelocity, double Seconds,
    double RemainingGlideSeconds, NavContact Entry, NavContact Exit, NavSpaceEffect Space, string Trigger)
{
    public NavFace? Wall { get; init; }
    public Vector3? SideContact { get; init; }
}

internal readonly record struct NavAirEntry(Vector3 Foot, Vector3 Velocity, double FallSeconds,
    double RemainingGlideSeconds);
