using System;
using System.Windows;

namespace SoulLink.Services;

internal enum DesktopDisplay { Hidden, Inactive, Focused }

// UI-thread subscriptions for selected pages only. Business ticks, video and
// session lifetimes have their own demand and never pass through this gate.
internal sealed class DesktopPageRefresh(string name, int period = 1)
{
    private IDisposable? _tick;
    private volatile DesktopDisplay _display;
    private int _generation;
    internal bool Visible => _display != DesktopDisplay.Hidden;
    internal bool Focused => _display == DesktopDisplay.Focused;
    internal int Generation => System.Threading.Volatile.Read(ref _generation);

    internal static DesktopDisplay For(Window? window) => Resolve(
        window?.IsVisible == true, window?.WindowState == WindowState.Minimized, window?.IsActive == true);

    internal static DesktopDisplay Resolve(bool visible, bool minimized, bool active) =>
        !visible || minimized ? DesktopDisplay.Hidden : active ? DesktopDisplay.Focused : DesktopDisplay.Inactive;

    // Return true for a single catch-up on entering the page or regaining focus.
    // Losing focus only slows the clock. It must not start another query.
    internal bool Update(DesktopDisplay display, Action tick)
    {
        if (_display == display) return false;
        bool wasVisible = Visible;
        _display = display;
        _tick?.Dispose();
        _tick = null;
        if (!Visible)
        {
            System.Threading.Interlocked.Increment(ref _generation);
            return false;
        }
        _tick = TickHub.Register(name, Focused ? period : Math.Max(period * 3, 5), tick);
        return !wasVisible || Focused;
    }
}
