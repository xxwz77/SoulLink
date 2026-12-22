using System;
using System.Windows;
using System.Windows.Input;

namespace SoulLink.Services;

// 相对位移由 Raw Input 传输。本地箭头只约束在可见画面内，不改变普通桌面模式的光标设置。
internal sealed class NativeLookPointer(FrameworkElement surface, CursorClip.Ownership clip, Func<Rect> visibleBounds) : IDisposable
{
    private System.Drawing.Rectangle? _area;
    private bool _disposed;

    // WPF 在贴边或重排时可能短暂报告 MouseLeave。只有物理坐标越界才立即重新计算并收回光标。
    internal bool KeepInside(System.Drawing.Point position) =>
        !_disposed && _area is { } area && (area.Contains(position) || Update(force: true));

    internal bool Update(bool force = false)
    {
        if (_disposed) return false;
        var pixels = NativeRdpPictureGeometry.ScreenPixels(surface, visibleBounds());
        if (pixels.IsEmpty || !clip.Ensure(_area, new(pixels.X, pixels.Y, pixels.Width, pixels.Height),
            force, out var area, this)) return false;
        bool starting = !_area.HasValue;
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
        if (_area is not { } area) return;
        clip.ReleaseOwned(this);
        surface.RemoveHandler(Mouse.QueryCursorEvent, new QueryCursorEventHandler(ShowArrow));
        Mouse.UpdateCursor();
    }
}
