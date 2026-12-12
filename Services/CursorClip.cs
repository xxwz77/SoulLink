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

        private static readonly Ownership Clip = new(ReadClip, WriteClip);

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

        internal sealed class Ownership(Func<Rectangle?> read, Func<Rectangle?, bool> write)
        {
            private readonly Lock _gate = new();
            private Rectangle? _owned;

            internal bool IsClipped
            {
                get { lock (_gate) return _owned.HasValue; }
            }

            internal bool Apply(Rectangle area)
            {
                if (area.Width <= 0 || area.Height <= 0) return false;
                lock (_gate)
                {
                    try
                    {
                        if (!write(area)) return false;
                        _owned = area;
                        return true;
                    }
                    catch (Exception) { return false; }
                }
            }

            internal void Release()
            {
                lock (_gate)
                {
                    if (_owned is not { } owned) return;
                    try
                    {
                        if (read() is not { } current) return;
                        if (current != owned || write(null)) _owned = null;
                    }
                    catch (Exception) { }
                }
            }
        }
    }
}
