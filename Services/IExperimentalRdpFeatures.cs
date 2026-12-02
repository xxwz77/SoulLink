namespace SoulLink.Services;

internal interface IExperimentalRdpFeatures
{
    // Store the property name as soon as ActiveX accepts the change, even if readback fails.
    void EnableLocalPointerProtection(IMsRdpExtendedSettings control, ref string? propertyToReset);
}
