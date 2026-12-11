using System;

namespace SoulLink.Services;

internal static class NativePictureOpenGuard
{
    // Caller has already found the exact current account's tab. A manual
    // request attaches/focuses; startup itself never selects the foreground.
    internal static bool Reuse(bool automatic,bool pendingOrActive,Action focus)
    {
        if(automatic)return true;
        if(!pendingOrActive)return false;
        focus();
        return true;
    }
}