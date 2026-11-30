using SoulLink.Models;

namespace SoulLink.Views;

internal static class BgiQueueModePresentation
{
    public static string Label(BgiQueueMode mode) => mode == BgiQueueMode.Off ? "" : "打断立即执行";
}
