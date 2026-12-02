using System.Threading;
using SoulLink.Plugins;

namespace SoulLink.Services;

internal static class MiyousheModules
{
    internal const string DomesticId = "miyoushe";
    internal const string OverseasId = "hoyolab";

    internal static bool AnyEnabled => IsEnabled("cn") || IsEnabled("os");
    internal static bool IsEnabled(string region) => GetActive(region) != null;

    internal static IOfficialDataModule? GetActive(string region) => region switch
    {
        "cn" => DesktopPlugins.GetActive(DomesticId) as IOfficialDataModule,
        "os" => DesktopPlugins.GetActive(OverseasId) as IOfficialDataModule,
        _ => null
    };

    internal static CancellationToken ActivityToken(string region)
        => GetActive(region)?.ActivityToken ?? new CancellationToken(canceled: true);
}
