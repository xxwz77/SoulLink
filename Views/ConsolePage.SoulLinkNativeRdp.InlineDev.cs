using System;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private (EnduranceSlot Slot,SoulLinkNativeTarget Target)? ExactNativeTabTarget(SoulLinkNativeTarget target)
    {
        foreach(var slot in target.LocalDelivery ? new[]{EnduranceSlot.A2,EnduranceSlot.A3} : Array.Empty<EnduranceSlot>())
        {
            string label=slot.ToString();
            if(!string.Equals(target.Profile,label,StringComparison.OrdinalIgnoreCase) ||
                !(string.Equals(target.Login,label,StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(target.Login,@".\"+label,StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(target.Login,Environment.MachineName+@"\"+label,StringComparison.OrdinalIgnoreCase)))continue;
            var exact=target with{Profile=label,Login=label,CertificateFingerprint=null};
            if(slot==EnduranceSlot.A2?BoundDevA2.Exact(exact):PinnedA3CandidateRuntime.Exact(exact))return (slot,exact);
        }
        return _supportsConfiguredRdpTargets && NativeRdpTargetConfiguration.Normalize(target) is { } local
            ? (EnduranceSlot.A2, local)
            : null;
    }

    private static bool OpensAutomatically(string id)=>App.Config.Settings.AutoConnectAccountIds?.Contains(id)==true;

}
