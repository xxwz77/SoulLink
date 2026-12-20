using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace SoulLink.Relay
{
    /// <summary>
    /// BitBlt 主显示器抓屏后端。直播和 JPEG 共用相同的桌面合成与光标叠加逻辑。
    /// </summary>
    internal sealed class BitBltCapture : IScreenCapture
    {
        private readonly bool _reuseBgraBuffer;
        private byte[]? _bgraBuffer;

        internal BitBltCapture(bool reuseBgraBuffer = false) => _reuseBgraBuffer = reuseBgraBuffer;
        internal bool PublishesImmutablePixels => !_reuseBgraBuffer;

        // The encoder retains the latest pixels; the next capture may overwrite the older buffer.
        internal void ReturnPreviousBuffer(byte[]? previous) => _bgraBuffer = previous;

        internal byte[] GetWriteBuffer(int size)
        {
            if (!_reuseBgraBuffer) return new byte[size];
            if (_bgraBuffer?.Length != size) _bgraBuffer = new byte[size];
            return _bgraBuffer;
        }

        public string Name => "BitBlt";
        public long FrameSequence => 0;

        /// <summary>★ P1-A2：BitBlt 抓主屏，原点 = 主显示器 rcMonitor 在虚拟桌面的物理坐标。</summary>
        public int CaptureOriginX { get { TryGetPrimaryMonitorGeometry(out _, out _, out int x, out _); return x; } }

        /// <summary>★ P1-A2：同上 Y。</summary>
        public int CaptureOriginY { get { TryGetPrimaryMonitorGeometry(out _, out _, out _, out int y); return y; } }

        internal static bool TryGetPrimaryMonitorGeometry(out int width, out int height, out int x, out int y)
        {
            width = height = x = y = 0;
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(MonitorFromPoint(new POINT(), MONITOR_DEFAULTTOPRIMARY), ref info)) return false;
            x = info.rcMonitor.Left; y = info.rcMonitor.Top;
            width = info.rcMonitor.Right - x;
            height = info.rcMonitor.Bottom - y;
            return width > 0 && height > 0;
        }

        public void Dispose() => _bgraBuffer = null;

        // ── Win32 ────────────────────────────────────────────────────────────
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public int dwFlags; }

        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
        private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;

        [StructLayout(LayoutKind.Sequential)]
        internal struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public POINT ptScreenPos;
        }

        internal const int CURSOR_SHOWING = 0x00000001;
        private const int DI_NORMAL = 0x0003;

        [DllImport("user32.dll")] internal static extern bool GetCursorInfo(ref CURSORINFO pci);
        [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y,
            IntPtr hIcon, int cx, int cy, int istepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);
        [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);

        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO
        {
            public bool fIcon;
            public int xHotspot;
            public int yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(IntPtr hdc, int x, int y, int w, int h,
            IntPtr hdcSrc, int x1, int y1, uint rop);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);

        private const uint SRCCOPY = 0x00CC0020;
        private const uint CAPTUREBLT = 0x40000000;
        private const int SM_CXSCREEN = 0;
        private const int SM_CYSCREEN = 1;

        private ImageCodecInfo? _jpeg;

        internal delegate bool DesktopBlit(IntPtr destination, IntPtr source, int width, int height, uint operation);

        internal static bool CopyDesktop(IntPtr destination, IntPtr screen, int width, int height, DesktopBlit? blit = null)
        {
            if (destination == IntPtr.Zero || screen == IntPtr.Zero) return false;
            blit ??= static (dst, src, w, h, op) => BitBlt(dst, 0, 0, w, h, src, 0, 0, op);
            // SRCCOPY 单独使用时可能漏掉分层窗口。只在驱动明确不支持时兼容旧路径。
            if (blit(destination, screen, width, height, SRCCOPY | CAPTUREBLT)) return true;
            const int ERROR_NOT_SUPPORTED = 50, ERROR_INVALID_PARAMETER = 87;
            return Marshal.GetLastPInvokeError() is ERROR_NOT_SUPPORTED or ERROR_INVALID_PARAMETER
                && blit(destination, screen, width, height, SRCCOPY);
        }

        private ImageCodecInfo JpegCodec()
        {
            if (_jpeg != null) return _jpeg;
            foreach (var c in ImageCodecInfo.GetImageEncoders())
                if (c.FormatID == ImageFormat.Jpeg.Guid) { _jpeg = c; break; }
            return _jpeg ?? throw new InvalidOperationException("找不到 JPEG 编码器");
        }

        /// <summary>
        /// 把当前鼠标光标叠加到已抓取的屏幕位图上。
        /// （原样搬自 SessionRecorder.DrawCursorOn，注释保留以说明三个坑。）
        /// </summary>
        private static void DrawCursorOn(IntPtr hdc, int w, int h)
        {
            var ci = new CURSORINFO();
            ci.cbSize = Marshal.SizeOf<CURSORINFO>();
            if (!GetCursorInfo(ref ci)) return;
            if ((ci.flags & CURSOR_SHOWING) == 0) return;   // 光标隐藏时不画
            if (ci.hCursor == IntPtr.Zero) return;

            int x = ci.ptScreenPos.X;
            int y = ci.ptScreenPos.Y;

            // 用热点修正实际绘制的左上角
            if (GetIconInfo(ci.hCursor, out ICONINFO info))
            {
                try
                {
                    x -= info.xHotspot;
                    y -= info.yHotspot;
                }
                finally
                {
                    if (info.hbmMask != IntPtr.Zero) { try { DeleteObject(info.hbmMask); } catch { } }
                    if (info.hbmColor != IntPtr.Zero) { try { DeleteObject(info.hbmColor); } catch { } }
                }
            }

            // 完全在画面外就不画（省一次绘制）
            if (x < -64 || y < -64 || x > w + 64 || y > h + 64) return;

            // 0,0 表示用图标原始尺寸
            DrawIconEx(hdc, x, y, ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
        }

        public byte[]? CaptureBgra(out int width, out int height)
            => CaptureBgra(includeCursor: true, out width, out height);

        internal byte[]? CaptureBgra(bool includeCursor, out int width, out int height)
        {
            width = 0; height = 0;
            IntPtr hScreen = IntPtr.Zero, hMem = IntPtr.Zero, hBmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                int w = GetSystemMetrics(SM_CXSCREEN), h = GetSystemMetrics(SM_CYSCREEN);
                if (w <= 0 || h <= 0) return null;
                hScreen = GetDC(IntPtr.Zero);
                if (hScreen == IntPtr.Zero) return null;
                hMem = CreateCompatibleDC(hScreen);
                hBmp = CreateCompatibleBitmap(hScreen, w, h);
                if (hMem == IntPtr.Zero || hBmp == IntPtr.Zero) return null;
                old = SelectObject(hMem, hBmp);
                if (!CopyDesktop(hMem, hScreen, w, h)) return null;
                if (includeCursor) { try { DrawCursorOn(hMem, w, h); } catch { } }
                using var bmp = Image.FromHbitmap(hBmp);
                using var copy = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(copy)) g.DrawImage(bmp, 0, 0, w, h);
                var bd = copy.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int size = w * h * 4;
                    var pixels = GetWriteBuffer(size);
                    for (int y = 0; y < h; y++)
                        Marshal.Copy(IntPtr.Add(bd.Scan0, y * bd.Stride), pixels, y * w * 4, w * 4);
                    width = w; height = h;
                    return pixels;
                }
                finally { copy.UnlockBits(bd); }
            }
            catch { return null; }
            finally
            {
                if (hMem != IntPtr.Zero && old != IntPtr.Zero) SelectObject(hMem, old);
                if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
                if (hMem != IntPtr.Zero) DeleteDC(hMem);
                if (hScreen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hScreen);
            }
        }

        /// <summary>BitBlt 是 CPU 抓屏（无 GPU 纹理），零拷贝恒不可用。</summary>
        public bool TryCaptureBgraTexture(out IntPtr sharedHandle, out int width, out int height)
        {
            sharedHandle = IntPtr.Zero; width = 0; height = 0;
            return false;
        }

        public byte[]? CaptureJpeg(int quality, out int width, out int height)
        {
            width = 0;
            height = 0;
            IntPtr hScreen = IntPtr.Zero, hMem = IntPtr.Zero, hBmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                int w = GetSystemMetrics(SM_CXSCREEN);
                int h = GetSystemMetrics(SM_CYSCREEN);
                if (w <= 0 || h <= 0) return null;
                width = w; height = h;

                hScreen = GetDC(IntPtr.Zero);
                if (hScreen == IntPtr.Zero) return null;
                hMem = CreateCompatibleDC(hScreen);
                hBmp = CreateCompatibleBitmap(hScreen, w, h);
                if (hMem == IntPtr.Zero || hBmp == IntPtr.Zero) return null;
                old = SelectObject(hMem, hBmp);
                if (!CopyDesktop(hMem, hScreen, w, h)) return null;

                try { DrawCursorOn(hMem, w, h); } catch { }

                using var bmp = Image.FromHbitmap(hBmp);
                using var ms = new MemoryStream();
                using var ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                bmp.Save(ms, JpegCodec(), ep);
                return ms.ToArray();
            }
            catch { return null; }
            finally
            {
                if (hMem != IntPtr.Zero && old != IntPtr.Zero) { try { SelectObject(hMem, old); } catch { } }
                if (hBmp != IntPtr.Zero) { try { DeleteObject(hBmp); } catch { } }
                if (hMem != IntPtr.Zero) { try { DeleteDC(hMem); } catch { } }
                if (hScreen != IntPtr.Zero) { try { ReleaseDC(IntPtr.Zero, hScreen); } catch { } }
            }
        }
    }
}

