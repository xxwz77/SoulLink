using System;
using System.Windows.Media;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class RdpInputProtectionAppearance
{
    internal static (Color Color, double Thickness) Read(AppSettings settings) =>
        (ColorText.TryParse(settings.ShieldBorderColor) ?? Color.FromArgb(0xCC, 0xF0, 0xC0, 0x41),
            Math.Clamp(settings.ShieldBorderThickness, 0, 8));
}
