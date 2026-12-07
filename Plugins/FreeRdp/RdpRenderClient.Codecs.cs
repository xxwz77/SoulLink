using SoulLink.Models;

namespace SoulLink.Plugins.FreeRdp;

internal sealed partial class RdpRenderClient
{
    private static RdpGraphicsCodecMode NormalizeCodecMode(RdpGraphicsCodecMode mode) => mode switch
    {
        RdpGraphicsCodecMode.Avc420 or RdpGraphicsCodecMode.Avc444 or RdpGraphicsCodecMode.NonAvc => mode,
        _ => RdpGraphicsCodecMode.Automatic
    };

    private static bool UsesAvcRuntime(RdpGraphicsCodecMode mode, bool hardwareDecode, bool forceSoftwareAvcRuntime) =>
        mode != RdpGraphicsCodecMode.NonAvc &&
        (hardwareDecode || forceSoftwareAvcRuntime || mode is RdpGraphicsCodecMode.Avc420 or RdpGraphicsCodecMode.Avc444);

    private static string GetNativeCodecMode(RdpGraphicsCodecMode mode) => mode switch
    {
        RdpGraphicsCodecMode.Avc420 => "avc420",
        RdpGraphicsCodecMode.Avc444 => "avc444",
        RdpGraphicsCodecMode.NonAvc => "nonavc",
        _ => "auto"
    };

    private static string GetNativeAdapterPreference(RdpHardwareAdapterPreference preference) => preference switch
    {
        RdpHardwareAdapterPreference.Integrated => "integrated",
        RdpHardwareAdapterPreference.Discrete => "discrete",
        _ => "automatic"
    };

    private static string? BuildGraphicsOption(RdpGraphicsCodecMode mode, bool hardwareDecode, bool forceSoftwareAvcRuntime) => mode switch
    {
        RdpGraphicsCodecMode.Avc420 => "/gfx:AVC420,RFX,progressive",
        RdpGraphicsCodecMode.Avc444 => "/gfx:AVC420,AVC444,RFX,progressive",
        RdpGraphicsCodecMode.NonAvc => "/gfx:RFX,progressive",
        _ when hardwareDecode => "/gfx:AVC420",
        _ when forceSoftwareAvcRuntime => "/gfx:AVC420,AVC444,RFX,progressive",
        _ => null
    };
}
