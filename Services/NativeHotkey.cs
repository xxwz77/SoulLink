using System;
using System.Windows;
using SoulLink.Controls;

namespace SoulLink.Services
{
    /// <summary>当前 RDP 控制台热键的注册和录制状态。</summary>
    public sealed class NativeHotkey : IDisposable
    {
        private LowLevelMouseHook? _mouseHook;
        private LowLevelKeyboardHook? _keyboard;
        private bool _disposed;

        public string Registered { get; private set; } = "";
        private NativeHotkey(string label) => Registered = label;

        public static bool HotkeysSuppressed => System.Threading.Volatile.Read(ref _recordingCount) > 0;
        private static int _recordingCount;

        public static int BeginRecording()
        {
            return System.Threading.Interlocked.Increment(ref _recordingCount);
        }

        public static void EndRecording()
        {
            if (System.Threading.Interlocked.Decrement(ref _recordingCount) <= 0)
            {
                System.Threading.Interlocked.Exchange(ref _recordingCount, 0);
            }
        }

        public static NativeHotkey? RegisterFromString(string? label, Action pressed)
        {
            var spec = HotkeySpec.Parse(label ?? "Ctrl+Alt+Q") ?? HotkeySpec.Parse("Ctrl+Alt+Q")!;
            return Register(spec, pressed);
        }

        public static NativeHotkey? Register(Action pressed) => RegisterFromString("Ctrl+Alt+Q", pressed);

        public static NativeHotkey? Register(HotkeySpec spec, Action pressed)
        {
            // 通用调用保留低级键盘钩子；RDP 控制台必须走 RegisterForConsole 的 Raw Input。
            var self = new NativeHotkey(spec.ToString());
            var ui = Application.Current?.Dispatcher;
            var hook = new LowLevelKeyboardHook
            {
                Spec = spec.Clone(),
                CanTrigger = () => !HotkeysSuppressed,
                Pressed = () =>
                {
                    try { ui?.BeginInvoke(pressed); } catch { }
                }
            };
            if (!hook.Install()) { hook.Dispose(); return null; }
            self._legacyKeyboard = hook;
            return self;
        }

        private LowLevelKeyboardHook? _legacyKeyboard;

        public static NativeHotkey? RegisterForConsole(HotkeySpec spec, Action pressed, RdpConsole console)
        {
            var self = new NativeHotkey(spec.ToString());
            try
            {
                // Some KVMs expose the side controls as browser keys. Keep that explicit binding in
                // the current viewport so an older Relay can still leave navigation keys untouched.
                if (!spec.IsMouse && spec.Key is HotkeySpec.BrowserBackKey or HotkeySpec.BrowserForwardKey)
                {
                    var hook = new LowLevelKeyboardHook
                    {
                        Spec = spec.Clone(),
                        CanTrigger = () => console.CanReceiveHook(),
                        Pressed = () =>
                        {
                            long posted = Environment.TickCount64;
                            int context = console.HotkeyContext;
                            int connection = console.ConnectionGeneration;
                            console.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
                                new Action(() =>
                                {
                                    if (Environment.TickCount64 - posted <= InputSnapshot<RdpConsole>.ExpiryMs &&
                                        context == console.HotkeyContext && connection == console.ConnectionGeneration
                                        && console.CanUseToggleHotkey) pressed();
                                }));
                        }
                    };
                    if (!hook.Install()) { hook.Dispose(); return null; }
                    self._keyboard = hook;
                }
                // 其余绑定沿用目标会话 RelayHotkeyReceiver 和宿主的既有侧键处理。
                return self;
            }
            catch (Exception ex)
            {
                RdpConsole.Debug("控制台热键安装异常：" + ex.Message);
                self.Dispose();
                return null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _mouseHook?.Dispose(); } catch { }
            try { _keyboard?.Dispose(); } catch { }
            try { _legacyKeyboard?.Dispose(); } catch { }
            _mouseHook = null;
            _keyboard = null;
            _legacyKeyboard = null;
        }
    }
}
