using SoulLink.Models;

namespace SoulLink.Services;

// The desktop shell reports these values without loading the FreeRDP module.
internal static class RdpRemoteMaskSession
{
    internal static bool SupportsManualSwitch(RdpClientBackend backend) => backend == RdpClientBackend.Windows;

    internal static bool UsesSessionHelper(RdpClientBackend backend) =>
        backend is RdpClientBackend.Windows or RdpClientBackend.SoulLink;

    internal enum Status { Off, Waiting, Visible, Unavailable, Removing }
    internal sealed record Marker(int X, int Y, byte Nonce);
}
