using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace SoulLink.Services
{
    /// <summary>
    /// 把系统光标限制在一个屏幕矩形内（ClipCursor）。
    /// </summary>
    public static class CursorClip
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ClipCursor(ref RECT rect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ClipCursor(IntPtr rect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetClipCursor(out RECT rect);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        private static Rectangle VirtualScreen() => new(
            GetSystemMetrics(76), GetSystemMetrics(77),  // SM_XVIRTUALSCREEN, SM_YVIRTUALSCREEN
            GetSystemMetrics(78), GetSystemMetrics(79)); // SM_CXVIRTUALSCREEN, SM_CYVIRTUALSCREEN

        internal static readonly Ownership Clip = new(ReadClip, WriteClip);

        /// <summary>本实例是否拥有待解除的光标限制。</summary>
        public static bool IsClipped => Clip.IsClipped;

        /// <summary>
        /// 把光标限制在 (left,top)-(right,bottom) 屏幕矩形内。
        /// right/bottom 是开区间的右下边界，全部使用物理屏幕坐标。
        /// </summary>
        public static bool Apply(int left, int top, int width, int height) =>
            Clip.Apply(new Rectangle(left, top, width, height));

        private static Rectangle? ReadClip() => GetClipCursor(out var rect)
            ? Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) : null;

        private static bool WriteClip(Rectangle? rectangle)
        {
            if (rectangle is not { } area) return ClipCursor(IntPtr.Zero);
            var rect = new RECT
            {
                Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom
            };
            return ClipCursor(ref rect);
        }

        /// <summary>解除本实例当前的光标限制。</summary>
        public static void Release() => Clip.Release();

        /// <summary>兜底清理本实例仍持有的限制。</summary>
        public static void ForceRelease() => Clip.Release();

        internal sealed class Ownership(Func<Rectangle?> read, Func<Rectangle?, bool> write,
            Func<Rectangle>? virtualScreen = null)
        {
            private readonly Lock _gate = new();
            private Rectangle? _owned;
            private object? _owner;

            // A delayed release must not undo a newer capture, even at identical coordinates.
            internal void ReleaseOwned(object owner)
            {
                lock (_gate)
                    if (ReferenceEquals(_owner, owner)) Release();
            }

            // A locally remembered rectangle is not proof of the current OS clip. Never
            // overwrite another window's restriction, even when the viewport hasn't moved.
            internal bool StillOwns(object owner)
            {
                lock (_gate)
                {
                    if (_owned is not { } expected || !ReferenceEquals(owner, _owner)) return false;
                    try
                    {
                        if (read() is not { } actual) return false;
                        if (actual == expected) return true;
                        _owner = null;
                        _owned = null;
                    }
                    catch (Exception) { /* Let ReleaseOwned retry the read. */ }
                    return false;
                }
            }

            internal bool IsClipped
            {
                get { lock (_gate) return _owned.HasValue; }
            }

            internal bool Contains(int x, int y)
            {
                lock (_gate) return _owned is { } area && area.Contains(x, y);
            }

            internal bool Apply(Rectangle area, object? owner = null)
            {
                if (area.Width <= 0 || area.Height <= 0) return false;
                lock (_gate)
                {
                    try
                    {
                        if (!write(area)) return false;
                        _owned = area;
                        _owner = owner;
                        return true;
                    }
                    catch (Exception) { return false; }
                }
            }

            // Windows 可能在布局未变时解除 ClipCursor。只恢复本次持有的限制，不覆盖其他窗口。
            internal bool Ensure(Rectangle? previous, Rectangle requested, bool force, out Rectangle area, object? owner = null)
            {
                area = default;
                lock (_gate)
                {
                    if (_owned != previous || (previous.HasValue && !ReferenceEquals(owner, _owner))) return false;
                    try
                    {
                        var desktop = virtualScreen?.Invoke() ?? VirtualScreen();
                        area = Rectangle.Intersect(requested, desktop);
                        if (area.Width <= 1 || area.Height <= 1 || read() is not { } current) return false;
                        if (current != previous && current != desktop)
                        {
                            _owned = null;
                            _owner = null;
                            return false;
                        }
                        if (!force && previous == area && current == area) return true;
                        if (!write(area)) return false;
                        _owned = area;
                        _owner = owner;
                    }
                    catch (Exception) { return false; }
                    try { if (read() == area) return true; }
                    catch (Exception) { }
                    Release(area);
                    return false;
                }
            }

            internal void Release(Rectangle? expected = null)
            {
                lock (_gate)
                {
                    if (_owned is not { } owned || (expected.HasValue && expected != owned)) return;
                    try
                    {
                        if (read() is not { } current) return;
                        if (current != owned || write(null)) { _owned = null; _owner = null; }
                    }
                    catch (Exception) { }
                }
            }
        }
    }
}
