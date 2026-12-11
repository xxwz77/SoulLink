using System;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    // The current reviewed DLL supplies only these exact local acceptance scopes.
    // Account/backend selection itself is not limited to these profiles.
    private static (EnduranceSlot Slot,SoulLinkNativeTarget Target)? ExactNativeTabTarget(SoulLinkNativeTarget target)
    {
        if(!target.LocalDelivery)return null;
        foreach(var slot in new[]{EnduranceSlot.A2,EnduranceSlot.A3})
        {
            string label=slot.ToString();
            if(!string.Equals(target.Profile,label,StringComparison.OrdinalIgnoreCase) ||
                !(string.Equals(target.Login,label,StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(target.Login,@".\"+label,StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(target.Login,Environment.MachineName+@"\"+label,StringComparison.OrdinalIgnoreCase)))continue;
            var exact=target with{Profile=label,Login=label};
            if(slot==EnduranceSlot.A2?BoundDevA2.Exact(exact):PinnedA3CandidateRuntime.Exact(exact))return (slot,exact);
        }
        return null;
    }

    private static bool OpensAutomatically(string id)=>App.Config.Settings.AutoConnectAccountIds?.Contains(id)==true;

}
