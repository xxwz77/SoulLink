namespace SoulLink.CoopSeat;

internal readonly record struct SceneHint(string Name, int X, double Range, bool Monster);

// A target chosen by the active route. Never counts as a visual detection.
internal enum SceneRole { Visible, Current, Next }
internal sealed partial record SceneEntity
{
    internal SceneRole Role { get; init; }
}
internal readonly record struct ScenePreview(string Name, int X, int Y, double Range, int Edge,
    SceneRole Role = SceneRole.Next);
