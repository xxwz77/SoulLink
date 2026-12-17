using System;
using System.Windows;
using System.Windows.Shell;

namespace SoulLink.Services;

internal static class WindowResizeHit
{
    // WM_NCHITTEST packs signed physical coordinates. Keep the whole captured
    // image clickable, including the part under the WPF resize border.
    internal static nint Test(Window window, nint packed, CursorClip.Ownership clip, ref bool handled)
    {
        int x = unchecked((short)packed);
        int y = unchecked((short)(packed >> 16));
        var point = window.PointFromScreen(new Point(x, y));
        double grip = WindowChrome.GetWindowChrome(window)?.ResizeBorderThickness.Left ?? 6;
        bool left = point.X <= grip, right = point.X >= window.ActualWidth - grip;
        bool top = point.Y <= grip, bottom = point.Y >= window.ActualHeight - grip;
        if (!(left || right || top || bottom)) return 0;
        handled = true;
        if (clip.Contains(x, y)) return 1; // HTCLIENT, including the four corners
        return top && left ? 13 : top && right ? 14
            : bottom && left ? 16 : bottom && right ? 17
            : left ? 10 : right ? 11 : top ? 12 : 15;
    }
}
