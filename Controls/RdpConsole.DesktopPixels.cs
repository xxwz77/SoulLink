using System;
using SoulLink.Services;

namespace SoulLink.Controls;

public sealed partial class RdpConsole
{
    internal (int Width, int Height) ReadRemoteDesktopPixels()
    {
        if (!IsConnected) return default;
        if (_freeRdp is { } freeRdp)
        {
            if (freeRdp.InputWindow is var hwnd && hwnd != 0)
            {
                var packed = (uint)GetFreeRdpProperty(hwnd, "SoulLink.Dev.Rdp.DesktopPixels.v1").ToInt64();
                if (packed != 0) return ((int)(packed >> 16), (int)(packed & 0xffff));
            }

            // Earlier FreeRDP builds do not expose the decoded desktop size.
            // Windows can provide it for a locally verified RDP session.
            if (Account is { } account && UsesLocalSession(account) && MatchesConnectedTarget(account) &&
                CurrentSessionId > 0 &&
                WtsSessionQuery.ReadIdentity(CurrentSessionId) is { Protocol: 2, State: "Active" })
            {
                var sessionAccount = WtsSessionQuery.AccountForSession(CurrentSessionId);
                if (MatchesFileDropWindowsAccount(account.EffectiveRdpUserName, sessionAccount))
                    return WtsSessionQuery.ReadClientDisplayPixels(CurrentSessionId);
            }
            return default;
        }

        try { return _ocx != null ? ((int)_ocx.DesktopWidth, (int)_ocx.DesktopHeight) : default; }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return default;
        }
    }
}
