using System;
using System.Windows.Controls;
using System.Windows.Input;

namespace SoulLink.Services;

internal static class NativeManualToolbar
{
    internal static void Attach(Border existing,Func<(bool Native,INativeSelectedManualView? View)> selected,Action refresh)
    {
        existing.MouseLeftButtonUp+=(_,e)=>
        {
            var (native,view)=selected();
            if(!native)return; // leave Windows/FreeRDP exactly as they were
            e.Handled=true;
            if(view?.InspectManualInput() is NativeManualCondition.Locked or NativeManualCondition.Taken or NativeManualCondition.Unlocking)
                view.ClickTakeover();
            refresh();
        };
    }
}
