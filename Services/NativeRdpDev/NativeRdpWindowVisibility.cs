using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SoulLink.Services;

internal static class NativeRdpWindowVisibility
{
    private sealed class Sample
    {
        internal long NextCheck;
        internal readonly List<ScreenRect> Covers = [];
    }

    private static readonly ConditionalWeakTable<Window, Sample> Samples = new();

    internal static bool CanPresent(FrameworkElement mount)
    {
        if (!mount.IsVisible || !mount.IsEnabled ||
            mount is System.Windows.Controls.ContentControl { Content: NativeRdpFrameViewport { IsFullyClipped: true } } ||
            Window.GetWindow(mount) is not { IsVisible: true, WindowState: not WindowState.Minimized } owner)
            return false;

        var sample = Samples.GetOrCreateValue(owner);
        long now = Environment.TickCount64;
        if (now >= sample.NextCheck)
        {
            sample.NextCheck = now + 180;
            ReadCovers(new WindowInteropHelper(owner).Handle, sample.Covers);
        }
        if (sample.Covers.Count == 0 || !mount.IsLoaded || PresentationSource.FromVisual(mount) == null ||
            mount.ActualWidth <= 0 || mount.ActualHeight <= 0) return true;
        Point topLeft = mount.PointToScreen(new(0, 0));
        Point bottomRight = mount.PointToScreen(new(mount.ActualWidth, mount.ActualHeight));
        var viewport = new ScreenRect((int)Math.Floor(Math.Min(topLeft.X, bottomRight.X)),
            (int)Math.Floor(Math.Min(topLeft.Y, bottomRight.Y)),
            (int)Math.Ceiling(Math.Max(topLeft.X, bottomRight.X)),
            (int)Math.Ceiling(Math.Max(topLeft.Y, bottomRight.Y)));
        return !IsCovered(viewport, sample.Covers);
    }

    internal static void Invalidate(Window owner)
    {
        if (Samples.TryGetValue(owner, out var sample)) sample.NextCheck = 0;
    }

    private static void ReadCovers(nint owner, List<ScreenRect> covers)
    {
        covers.Clear();
        if (owner == 0 || !TryBounds(owner, out var bounds)) return;
        nint rootOwner = GetAncestor(owner, 3);
        // Walk only windows above our top-level window. Unknown opacity or shape cannot prove coverage.
        nint window = owner;
        for (int i = 0; i < 128 && (window = GetWindow(window, 3)) != 0; i++)
        {
            if (!IsWindowVisible(window) || IsIconic(window) ||
                GetAncestor(window, 3) == rootOwner ||
                (GetWindowLong(window, -20) & (0x80000 | 0x20 | 0x200000)) != 0 ||
                ReadDwmInt(window, 14, out int cloaked, sizeof(int)) != 0 || cloaked != 0 ||
                !TryBounds(window, out var cover) ||
                !bounds.Intersects(cover) || GetWindowRgnBox(window, out _) != 0)
                continue;

            // Leave a margin around rounded corners and uncertain frame edges on Windows 11.
            cover = new(cover.Left + 8, cover.Top + 8, cover.Right - 8, cover.Bottom - 8);
            if (!cover.Empty) covers.Add(cover);
        }
    }

    private static bool IsCovered(ScreenRect bounds, List<ScreenRect> covers)
    {
        List<ScreenRect>? uncovered = null;
        foreach (var cover in covers)
        {
            if (!bounds.Intersects(cover)) continue;
            if (cover.Contains(bounds)) return true;
            uncovered ??= [bounds];
            for (int index = uncovered.Count - 1; index >= 0; index--)
            {
                var part = uncovered[index];
                if (!part.Intersects(cover)) continue;
                uncovered.RemoveAt(index);
                part.Subtract(cover, uncovered);
                if (uncovered.Count > 64) return false;
            }
            if (uncovered.Count == 0) return true;
        }
        return false;
    }

    private static bool TryBounds(nint window, out ScreenRect rect) =>
        ReadDwmRect(window, 9, out rect, 16) == 0 && !rect.Empty;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
    {
        internal bool Empty => Left >= Right || Top >= Bottom;
        internal bool Contains(ScreenRect other) =>
            Left <= other.Left && Top <= other.Top && Right >= other.Right && Bottom >= other.Bottom;
        internal bool Intersects(ScreenRect other) =>
            Right > other.Left && Left < other.Right && Bottom > other.Top && Top < other.Bottom;

        internal void Subtract(ScreenRect cover, List<ScreenRect> output)
        {
            int top = Math.Max(Top, cover.Top), bottom = Math.Min(Bottom, cover.Bottom);
            Add(new(Left, Top, Right, top));
            Add(new(Left, bottom, Right, Bottom));
            Add(new(Left, top, Math.Max(Left, cover.Left), bottom));
            Add(new(Math.Min(Right, cover.Right), top, Right, bottom));

            void Add(ScreenRect rect)
            {
                if (!rect.Empty) output.Add(rect);
            }
        }
    }

    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] private static extern int GetWindowRgnBox(nint window, out ScreenRect bounds);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int ReadDwmRect(nint window, int attribute, out ScreenRect bounds, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int ReadDwmInt(nint window, int attribute, out int value, int size);
}
