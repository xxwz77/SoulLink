namespace SoulLink.Relay;

internal static class SessionExplorer
{
    internal sealed record Binding(string OwnerSid);
    internal static Binding? InspectLoggedOn(int sessionId) => throw new NotSupportedException();
}
