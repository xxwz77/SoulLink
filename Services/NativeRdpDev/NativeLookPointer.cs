using System;
using System.Windows;
using System.Windows.Input;

namespace SoulLink.Services;

// 相对位移由 Raw Input 传输。本地箭头只约束在可见画面内，不改变普通桌面模式的光标设置。
internal sealed class NativeLookPointer(FrameworkElement surface, Func<int, int, int, int, bool> clip, Action release) : IDisposable
{
    private Int32Rect _area;
    private bool _disposed;

    internal bool Update(Rect visible)
    {
        if (_disposed) return false;
        var area = NativeRdpPictureGeometry.ScreenPixels(surface, visible);
        if (area.Width <= 1 || area.Height <= 1) return false;
        if (area == _area) return true;
        if (!clip(area.X, area.Y, area.Width, area.Height)) return false;
        bool starting = _area.IsEmpty;
        _area = area;
        if (starting)
        {
            surface.AddHandler(Mouse.QueryCursorEvent, new QueryCursorEventHandler(ShowArrow), true);
            Mouse.UpdateCursor();
        }
        return true;
    }

    private static void ShowArrow(object sender, QueryCursorEventArgs e)
    {
        e.Cursor = Cursors.Arrow;
        e.Handled = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_area.IsEmpty) return;
        release();
        surface.RemoveHandler(Mouse.QueryCursorEvent, new QueryCursorEventHandler(ShowArrow));
        Mouse.UpdateCursor();
    }
}
