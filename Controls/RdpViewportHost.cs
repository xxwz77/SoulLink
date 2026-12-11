using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms.Integration;

namespace SoulLink.Controls;

internal sealed class RdpViewportHost : WindowsFormsHost
{
    private IntPtr _clippedHandle;
    private PixelRect? _clip;
    internal FrameworkElement? Viewport { get; set; }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        UpdateViewportClip();
    }

    internal void UpdateViewportClip()
    {
        // WPF clips visual content, but the child HWND needs its own visible region.
        IntPtr handle = Handle;
        if (handle == IntPtr.Zero) return;

        if (Viewport is not { IsVisible: true } viewport || !IsVisible ||
            PresentationSource.FromVisual(viewport) == null || !GetWindowRect(handle, out var native))
            return;
        var topLeft = viewport.PointToScreen(new Point(0, 0));
        var bottomRight = viewport.PointToScreen(new Point(viewport.ActualWidth, viewport.ActualHeight));
        var visible = new PixelRect(
            Math.Max(native.Left, (int)Math.Ceiling(topLeft.X)),
            Math.Max(native.Top, (int)Math.Ceiling(topLeft.Y)),
            Math.Min(native.Right, (int)Math.Floor(bottomRight.X)),
            Math.Min(native.Bottom, (int)Math.Floor(bottomRight.Y)));
        PixelRect? clip = visible == native ? null : visible.Right <= visible.Left || visible.Bottom <= visible.Top
            ? new PixelRect(0, 0, 0, 0)
            : new PixelRect(visible.Left - native.Left, visible.Top - native.Top,
                visible.Right - native.Left, visible.Bottom - native.Top);
        ApplyViewportClip(handle, clip);
    }

    private void ApplyViewportClip(IntPtr handle, PixelRect? clip)
    {
        if (_clippedHandle == handle && _clip == clip) return;
        var region = clip is { } rect ? CreateRectRgn(rect.Left, rect.Top, rect.Right, rect.Bottom) : IntPtr.Zero;
        if (clip.HasValue && region == IntPtr.Zero) return;
        var previous = (_clippedHandle, _clip);
        _clippedHandle = handle;
        _clip = clip;
        if (SetWindowRgn(handle, region, true) == 0)
        {
            (_clippedHandle, _clip) = previous;
            if (region != IntPtr.Zero) DeleteObject(region);
        }
        // Windows owns the region once SetWindowRgn succeeds.
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PixelRect(int Left, int Top, int Right, int Bottom);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out PixelRect rect);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr window, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr region);
}
