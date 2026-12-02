using System;
using SoulLink.Services;

namespace SoulLink.Plugins.Experimental;

public sealed partial class ExperimentalPlugin : IExperimentalRdpFeatures
{
    void IExperimentalRdpFeatures.EnableLocalPointerProtection(IMsRdpExtendedSettings control,
        ref string? propertyToReset)
    {
        const string property = "IgnoreServerGeneratedMouseMoves";
        object requested = true;
        control.SetProperty(property, ref requested);
        propertyToReset = property;
        if (control.GetProperty(property) is not bool applied)
            throw new InvalidOperationException("RDP 控件未返回光标保护状态。");
        if (applied) return;
        propertyToReset = null;
        throw new InvalidOperationException("RDP 控件读回的设置与请求不一致。");
    }
}
