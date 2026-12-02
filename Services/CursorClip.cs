using System;
using System.Runtime.InteropServices;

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

        /// <summary>当前是否处于限制状态（用于幂等与兜底恢复）。</summary>
        public static bool IsClipped { get; private set; }

        /// <summary>
        /// 把光标限制在 (left,top)-(right,bottom) 屏幕矩形内。
        /// right/bottom 是开区间的右下边界，全部使用物理屏幕坐标。
        /// </summary>
        public static bool Apply(int left, int top, int width, int height)
        {
            try
            {
                if (width <= 0 || height <= 0) return false;
                var r = new RECT
                {
                    Left = left,
                    Top = top,
                    Right = left + width,
                    Bottom = top + height
                };
                if (ClipCursor(ref r))
                {
                    IsClipped = true;
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>解除限制。任何退出路径都必须调用，否则用户鼠标会被困住。</summary>
        public static void Release()
        {
            try { ClipCursor(IntPtr.Zero); } catch { }
            IsClipped = false;
        }

        /// <summary>兜底：进程退出/异常时强制松开。</summary>
        public static void ForceRelease() => Release();
    }
}
