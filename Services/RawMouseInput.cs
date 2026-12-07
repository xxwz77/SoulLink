using System;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Interop;

namespace SoulLink.Services
{
    /// <summary>
    /// 按需共用一个 Raw Input 鼠标注册，采集自由视角相对位移和 KVM 侧键。
    ///
    /// ★ 与上一版事故版本的关键区别（务必保留）：
    ///   1. **只注册，不做任何拦截**：不设置 RIDEV_NOLEGACY，不吞消息，
    ///      因此不会切断旧式鼠标消息，退出链路永远可用。
    ///   2. **不移动/不隐藏/不裁剪光标**：读取相对位移与侧键标志。
    ///   3. 位移由系统累积，不再依赖光标在屏幕上的绝对坐标，
    ///      所以不会因为光标顶到屏幕边缘而失去位移。
    ///
    /// 注册标志只用 RIDEV_INPUTSINK（窗口不在前台也能收到），
    /// 不碰 NOLEGACY / CAPTUREMOUSE —— 这两个正是上次锁死的根因。
    /// </summary>
    public sealed class RawMouseInput : IDisposable
    {
        [DllImport("user32.dll")]
        private static extern int GetMessageTime();
        internal static uint MessageTime => unchecked((uint)GetMessageTime());

        private const int WM_INPUT = 0x00FF;
        private const uint RIDEV_REMOVE = 0x00000001;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RID_INPUT = 0x10000003;
        private const int RIM_TYPEMOUSE = 0;
        private const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;
        private static readonly object RegistrationSync = new();
        private static RawMouseInput? _movement;
        private static HwndSource? _receiver;
        private static readonly List<RawMouseInput> Listeners = new();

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
        public Action<int, int>? Moved { get; set; }
        public Action<string>? Diagnostic { get; set; }
        internal Func<string, bool>? SidePressed { get; set; }
        public bool IsActive { get; private set; }

        private RawMouseInput() { }

        public static RawMouseInput? TryCreate(Window window)
            => window.Dispatcher.CheckAccess() && PresentationSource.FromVisual(window) is HwndSource
                ? new RawMouseInput() : null;

        public bool Start()
        {
            lock (RegistrationSync)
            {
                if (IsActive) return true;
                if (Moved != null && _movement != null) return false;
                if (_receiver == null)
                {
                    var parameters = new HwndSourceParameters("SoulLink Raw Mouse Input")
                    {
                        ParentWindow = new IntPtr(-3), // HWND_MESSAGE
                        WindowStyle = 0
                    };
                    var source = new HwndSource(parameters);
                    source.AddHook(WndProc);
                    if (!RegisterMouse(RIDEV_INPUTSINK, source.Handle))
                    {
                        var error = Marshal.GetLastWin32Error();
                        source.Dispose();
                        Diagnostic?.Invoke("Raw Input 注册失败 error=" + error);
                        return false;
                    }
                    _receiver = source;
                }
                if (Moved != null) _movement = this;
                Listeners.Add(this);
                IsActive = true;
                return true;
            }
        }

        public void Stop()
        {
            lock (RegistrationSync)
            {
                if (!IsActive) return;
                IsActive = false;
                if (ReferenceEquals(_movement, this)) _movement = null;
                Listeners.Remove(this);
                if (Listeners.Count != 0) return;
                var source = _receiver;
                _receiver = null;
                RegisterMouse(RIDEV_REMOVE, IntPtr.Zero);
                source?.RemoveHook(WndProc);
                // A recorder may finish inside WM_INPUT. Destroy its message window after dispatch.
                if (source != null) source.Dispatcher.BeginInvoke(new Action(source.Dispose));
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

        private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_INPUT || _receiver?.Handle != hwnd) return IntPtr.Zero;
            try
            {
                uint size = RawInputSize;
                uint copied = GetRawInputData(lParam, RID_INPUT, out var input, ref size, RawInputHeaderSize);
                if (copied != RawInputSize || input.header.dwType != RIM_TYPEMOUSE) return IntPtr.Zero;
                DispatchMouse(input.header.hDevice, input.mouse.usFlags, input.mouse.ulButtons,
                    input.mouse.lLastX, input.mouse.lLastY);
            }
            catch (Exception ex) { _movement?.Diagnostic?.Invoke("Raw Input 处理异常：" + ex.Message); }
            // 不设置 handled：消息继续按原样流转，绝不干扰系统鼠标。
            return IntPtr.Zero;
        }

        internal static void DispatchMouse(IntPtr device, ushort motionFlags, uint buttons, int dx, int dy)
        {
            if (device != IntPtr.Zero)
            {
                if ((buttons & 0x0040) != 0) DispatchSide("X1"); // RI_MOUSE_BUTTON_4_DOWN
                if ((buttons & 0x0100) != 0) DispatchSide("X2"); // RI_MOUSE_BUTTON_5_DOWN
            }
            if ((motionFlags & MOUSE_MOVE_ABSOLUTE) == 0 && (dx != 0 || dy != 0))
                _movement?.Moved?.Invoke(dx, dy);
        }

        private static void DispatchSide(string button)
        {
            // A listener can finish recording or change modes inside its callback.
            var snapshot = Listeners.ToArray();
            for (int i = snapshot.Length - 1; i >= 0; i--)
                if (snapshot[i].IsActive && snapshot[i].SidePressed?.Invoke(button) == true) return;
        }

        public void Dispose() => Stop();
    }
}
