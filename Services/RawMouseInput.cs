using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SoulLink.Services
{
    /// <summary>
    /// 自由视角用的 Raw Input 相对位移采集器（无驱动）。
    ///
    /// ★ 与上一版事故版本的关键区别（务必保留）：
    ///   1. **只注册，不做任何拦截**：不设置 RIDEV_NOLEGACY，不吞消息，
    ///      因此不会切断旧式鼠标消息，退出链路永远可用。
    ///   2. **不移动/不隐藏/不裁剪光标**：只读取 lLastX/lLastY。
    ///   3. 位移由系统累积，不再依赖光标在屏幕上的绝对坐标，
    ///      所以不会因为光标顶到屏幕边缘而失去位移。
    ///
    /// 注册标志只用 RIDEV_INPUTSINK（窗口不在前台也能收到），
    /// 不碰 NOLEGACY / CAPTUREMOUSE —— 这两个正是上次锁死的根因。
    /// </summary>
    public sealed class RawMouseInput : IDisposable
    {
        private const int WM_INPUT = 0x00FF;
        private const uint RIDEV_REMOVE = 0x00000001;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RID_INPUT = 0x10000003;
        private const int RIM_TYPEMOUSE = 0;
        private const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;
        private static readonly object RegistrationSync = new();
        private static RawMouseInput? _active;

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWMOUSE
        {
            public ushort usFlags;
            public uint ulButtons;
            public uint ulRawButtons;
            public int lLastX;
            public int lLastY;
            public uint ulExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUT
        {
            public RAWINPUTHEADER header;
            public RAWMOUSE mouse;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(IntPtr rawInput, uint command, out RAWINPUT data,
            ref uint size, uint headerSize);

        private static readonly uint RawInputSize = (uint)Marshal.SizeOf<RAWINPUT>();
        private static readonly uint RawInputHeaderSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        private readonly HwndSource _source;

        /// <summary>相对位移回调。</summary>
        public Action<int, int>? Moved { get; set; }
        public Action<string>? Diagnostic { get; set; }
        public bool IsActive => ReferenceEquals(_active, this);

        private RawMouseInput(HwndSource source) => _source = source;

        public static RawMouseInput? TryCreate(Window window)
        {
            if (PresentationSource.FromVisual(window) is not HwndSource source) return null;
            return new RawMouseInput(source);
        }

        /// <summary>开始接收 Raw Input。失败返回 false。</summary>
        public bool Start()
        {
            lock (RegistrationSync)
            {
                if (IsActive) return true;
                // Windows 每个进程的鼠标 Raw Input 只能注册到一个目标窗口。
                if (_active != null) return false;

                _source.AddHook(WndProc);
                try
                {
                    if (!RegisterMouse(RIDEV_INPUTSINK, _source.Handle))
                    {
                        Diagnostic?.Invoke("Raw Input 注册失败 error=" + Marshal.GetLastWin32Error());
                        return false;
                    }
                    _active = this;
                    return true;
                }
                finally
                {
                    if (!IsActive) _source.RemoveHook(WndProc);
                }
            }
        }

        public void Stop()
        {
            lock (RegistrationSync)
            {
                if (!IsActive) return;
                _active = null;
                try { RegisterMouse(RIDEV_REMOVE, IntPtr.Zero); }
                finally { _source.RemoveHook(WndProc); }
            }
        }

        private static bool RegisterMouse(uint flags, IntPtr target)
        {
            var devices = new[]
            {
                new RAWINPUTDEVICE
                {
                    usUsagePage = 0x01, usUsage = 0x02, dwFlags = flags, hwndTarget = target
                }
            };
            return RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_INPUT || !IsActive) return IntPtr.Zero;
            try
            {
                uint size = RawInputSize;
                uint copied = GetRawInputData(lParam, RID_INPUT, out var input, ref size, RawInputHeaderSize);
                if (copied != RawInputSize || input.header.dwType != RIM_TYPEMOUSE ||
                    (input.mouse.usFlags & MOUSE_MOVE_ABSOLUTE) != 0) return IntPtr.Zero;
                int dx = input.mouse.lLastX;
                int dy = input.mouse.lLastY;
                if (dx != 0 || dy != 0) Moved?.Invoke(dx, dy);
            }
            catch (Exception ex) { Diagnostic?.Invoke("Raw Input 处理异常：" + ex.Message); }
            // 不设置 handled：消息继续按原样流转，绝不干扰系统鼠标。
            return IntPtr.Zero;
        }

        public void Dispose() => Stop();
    }
}
