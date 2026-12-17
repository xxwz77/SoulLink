using System;

namespace SoulLink.Relay;

// Button coordinates refer to the displayed remote desktop, never the
// clipped rectangle on the host. Hidden game cursors keep relative control.
internal readonly record struct LookPointerTarget(int X, int Y, int Width, int Height)
{
    internal bool Align(bool visible, int screenWidth, int screenHeight, Func<int, int, bool> position)
    {
        if (!visible) return true;
        return Width == screenWidth && Height == screenHeight &&
            X >= 0 && X < Width && Y >= 0 && Y < Height && position(X, Y);
    }
}
