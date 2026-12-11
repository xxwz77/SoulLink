using System;
using System.Windows;
using System.Windows.Input;

namespace SoulLink.Services;

internal struct NativeManualPointerGesture
{
    internal bool TakeoverPressHeld { get; private set; }
    internal bool EnteredPicture { get; private set; }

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

    internal bool ObservePicture(bool inside)
    {
        if (!inside) return EnteredPicture;
        EnteredPicture = true;
        return false;
    }

    internal void Relock()
    {
        TakeoverPressHeld = false;
        EnteredPicture = false;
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
