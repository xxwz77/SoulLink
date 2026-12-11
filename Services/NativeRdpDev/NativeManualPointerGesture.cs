using System;
using System.Windows;
using System.Windows.Input;

namespace SoulLink.Services;

internal struct NativeManualPointerGesture
{
    internal bool TakeoverPressHeld { get; private set; }
    private bool _enteredPicture;
    private System.Drawing.Point? _lastPosition;

    internal void BeginTakeover(MouseButtonEventArgs click, Action requestControl)
    {
        click.Handled = true;
        requestControl();
        TakeoverPressHeld = true;
    }

    internal bool ConsumeTakeoverRelease(MouseButtonEventArgs click)
    {
        if (!TakeoverPressHeld || click.ChangedButton != MouseButton.Left) return false;
        TakeoverPressHeld = false;
        click.Handled = true;
        return true;
    }

    internal void BeginPointerTracking(System.Drawing.Point position, bool inside)
    {
        _lastPosition = position;
        _enteredPicture = inside;
    }

    internal bool ObserveMotion(System.Drawing.Point position, bool inside)
    {
        // WPF can raise pointer events when layout moves underneath a stationary cursor.
        if (_lastPosition == position) return false;
        _lastPosition = position;
        if (!inside) return _enteredPicture;
        _enteredPicture = true;
        return false;
    }

    internal void Relock()
    {
        TakeoverPressHeld = false;
        _enteredPicture = false;
        _lastPosition = null;
    }

    internal static void BindTileSelection(FrameworkElement tile, Func<bool> shouldSelect, Action select)
    {
        tile.PreviewMouseDown += (_, _) =>
        {
            if (shouldSelect()) select();
            // Let the same event reach the picture, where its input scope is checked.
        };
    }
}
