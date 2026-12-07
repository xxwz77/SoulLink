using SoulLink.Models;

namespace SoulLink.Services;

internal readonly record struct RdpDecodeOptions(bool HardwareDecode,
    RdpHardwareAdapterPreference HardwareAdapterPreference, bool ForceSoftwareAvcRuntime)
{
    internal RdpHardwareDecodeAdapters RequiredAdapter => HardwareAdapterPreference switch
    {
        RdpHardwareAdapterPreference.Integrated => RdpHardwareDecodeAdapters.Integrated,
        RdpHardwareAdapterPreference.Discrete => RdpHardwareDecodeAdapters.Discrete,
        _ => RdpHardwareDecodeAdapters.None
    };

    internal static RdpDecodeOptions Resolve(Account account, bool canUseHardwareDecode,
        bool canChooseHardwareAdapter, RdpGraphicsCodecMode graphicsCodecMode)
    {
        if (graphicsCodecMode == RdpGraphicsCodecMode.NonAvc) return default;

        var preference = account.EffectiveRdpH264DecodePreference;
        if (preference == RdpH264DecodePreference.Software)
            return new(false, RdpHardwareAdapterPreference.Automatic,
                canUseHardwareDecode && canChooseHardwareAdapter && account.SavedRdpH264DecodePreference != null);

        var adapter = preference switch
        {
            RdpH264DecodePreference.HardwareIntegrated => RdpHardwareAdapterPreference.Integrated,
            RdpH264DecodePreference.HardwareDiscrete => RdpHardwareAdapterPreference.Discrete,
            _ => RdpHardwareAdapterPreference.Automatic
        };
        return new(canUseHardwareDecode, adapter, false);
    }
}
