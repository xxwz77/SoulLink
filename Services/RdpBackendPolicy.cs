using SoulLink.Models;

namespace SoulLink.Services;

internal static class RdpBackendPolicy
{
    internal const string ManualRequired =
        "此入口不打开 SoulLink RDP。请使用账号页的「打开画面」；未切换其他客户端。";
    internal static bool UsesLegacy(Account account) =>
        account.RdpBackend is RdpClientBackend.Windows or RdpClientBackend.FreeRdp;
}
