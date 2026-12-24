using System;
using System.Linq;
using SoulLink.Plugins;

namespace SoulLink.Services;

internal static partial class DesktopPlugins
{
    private static bool Trusted(ISoulLinkDesktopPlugin module) =>
        FindSlot(module.Id)?.CurrentPlugin?.Bundle is { Offer: { IsOfficial: true, AuthorIdentity: not null } } bundle &&
        ReferenceEquals(module, bundle.Instance);

    internal static ISoulLinkDesktopPlugin? Successor(string owner, string key)
    {
        ISoulLinkDesktopPlugin? found = null;
        foreach (var module in ActiveServiceModules())
        {
            if (module.Id == owner || module is not IDesktopLobbyTabs || !Trusted(module)) continue;
            try
            {
                if (((IServiceProvider)module).GetService(typeof(Func<string,string,bool>)) is not Func<string,string,bool> owns ||
                    !owns(owner,key)) continue;
                if (found != null) return null;
                found = module;
            }
            catch (Exception e) { ApplicationLog.Write("app", $"module={module.Id} event=compatibility error={e.GetType().Name}"); }
        }
        return found;
    }
}
