using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SoulLink.Services;

internal static class RdpFileDropViewport
{
    private const string MainClass = "UIMainClass";
    private const string InputClass = "UIContainerClass";
    private const string RendererClass = "OPWindowClass";
    private const uint Parent = 1;

    internal static IntPtr FindMainWindow(IntPtr hit)
    {
        for (IntPtr window = hit; window != IntPtr.Zero; window = GetAncestor(window, Parent))
        {
            if (HasClass(window, MainClass)) return window;
        }
        return IntPtr.Zero;
    }

    internal static bool OwnsWindow(IntPtr viewport, IntPtr main)
        => viewport != IntPtr.Zero && main != IntPtr.Zero && HasClass(main, MainClass)
            && (viewport == main || IsChild(viewport, main));

    internal static bool TryGetRemotePoint(IntPtr viewport, IntPtr main, Point point, int width, int height,
        bool smartSizing, out Point remote)
    {
        remote = default;
        if (width <= 0 || height <= 0 || !OwnsWindow(viewport, main)
            || !GetWindowRect(viewport, out var viewportBounds) || !viewportBounds.Contains(point))
            return false;

        IntPtr hit = WindowFromPoint(point);
        if (FindMainWindow(hit) != main) return false;
        for (IntPtr window = hit; window != main; window = GetAncestor(window, Parent))
        {
            if (window == IntPtr.Zero || HasClass(window, "ScrollBar")) return false;
        }

        Rectangle input = default, renderer = default;
        bool found = false;
        _ = EnumChildWindows(main, (window, _) =>
        {
            if (!IsWindowVisible(window) || !HasClass(window, RendererClass)
                || !GetWindowRect(window, out var bounds) || !bounds.Contains(point))
                return true;

            Rectangle inputBounds = default;
            for (IntPtr ancestor = GetAncestor(window, Parent);
                 ancestor != main && ancestor != IntPtr.Zero; ancestor = GetAncestor(ancestor, Parent))
            {
                if (!GetWindowRect(ancestor, out var clip) || !clip.Contains(point)) return true;
                if (HasClass(ancestor, InputClass)) inputBounds = clip;
            }
            if (!inputBounds.Contains(point)) return true;
            input = inputBounds;
            renderer = bounds;
            found = true;
            return false;
        }, IntPtr.Zero);
        if (!found) return false;

        // The input origin follows the native scroll position without SmartSizing.
        var mapped = smartSizing
            ? new Point((int)((point.X - (long)renderer.Left) * width / renderer.Width),
                        (int)((point.Y - (long)renderer.Top) * height / renderer.Height))
            : new Point(point.X - input.Left, point.Y - input.Top);
        if (mapped.X < 0 || mapped.X >= width || mapped.Y < 0 || mapped.Y >= height) return false;
        remote = mapped;
        return true;
    }

    private static bool HasClass(IntPtr window, string name)
    {
        var actual = new StringBuilder(64);
        return GetClassName(window, actual, actual.Capacity) == name.Length
            && string.Equals(name, actual.ToString(), StringComparison.Ordinal);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Point(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rectangle
    {
        public int Left, Top, Right, Bottom;
        internal readonly long Width => (long)Right - Left;
        internal readonly long Height => (long)Bottom - Top;
        internal readonly bool Contains(Point point)
            => point.X >= Left && point.X < Right && point.Y >= Top && point.Y < Bottom;
    }

    private delegate bool ChildWindowCallback(IntPtr window, IntPtr data);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out Rectangle rectangle);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr window, ChildWindowCallback callback, IntPtr data);
}
