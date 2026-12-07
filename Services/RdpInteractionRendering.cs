using System;
using SoulLink.Models;

namespace SoulLink.Services;

internal sealed class RdpInteractionRendering(RdpRenderMode initialMode)
{
    internal RdpRenderMode SelectedMode { get; private set; } = initialMode;
    internal bool KeepsPicture { get; private set; }
    private bool _applying;

    internal static bool WantsProtection(bool keepInFullScreen, bool fullScreen, bool keepInFreeLook, bool freeLook)
        => keepInFullScreen && fullScreen || keepInFreeLook && freeLook;

    internal static bool CanObserveAutoWake(RdpRenderMode nativeMode, bool keepingPicture, bool liveOverride)
        => !liveOverride && (nativeMode == RdpRenderMode.Auto
            || nativeMode == RdpRenderMode.Normal && keepingPicture);

    internal bool SetMode(RdpRenderMode mode, bool interaction, Func<RdpRenderMode, bool> apply)
        => Apply(mode, interaction, apply);

    internal bool Refresh(bool interaction, Func<RdpRenderMode, bool> apply)
    {
        bool keepPicture = SelectedMode == RdpRenderMode.Auto && interaction;
        return keepPicture != KeepsPicture && Apply(SelectedMode, interaction, apply);
    }

    private bool Apply(RdpRenderMode mode, bool interaction, Func<RdpRenderMode, bool> apply)
    {
        if (_applying) return false;
        bool keepPicture = mode == RdpRenderMode.Auto && interaction;
        _applying = true;
        try
        {
            if (!apply(keepPicture ? RdpRenderMode.Normal : mode)) return false;
            SelectedMode = mode;
            KeepsPicture = keepPicture;
            return true;
        }
        finally { _applying = false; }
    }
}
